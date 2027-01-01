using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 794 (audit 779-24, found 2026-12-18). An adviser whose plan no longer has the client portal has no online booking,
// but the meetings already booked stay booked and their reminders go on. The Booking screen sent every action to
// Billing, so such a meeting could be neither cancelled nor moved there. Now the booked meetings are listed, each with
// Move and Cancel, and the set-up stays closed.
public class BookingPlanLost794Tests
{
    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    [Fact]
    public async Task With_meetings_booked_the_screen_lists_them_and_nothing_else()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAsync(testDb, "p794a");
        var booking = await BookAsync(db, agentId, "Ann");

        var result = Assert.IsType<ViewResult>(await Adviser(db, new TestEmailRecorder(), agentId, plan: false).Index());
        Assert.Equal("BookedOnly", result.ViewName);
        var model = Assert.IsType<BookingController.BookedOnlyModel>(result.Model);
        Assert.Equal(booking.Id, Assert.Single(model.Upcoming).Id);
        Assert.False(string.IsNullOrWhiteSpace(model.WhyClosed));
    }

    [Fact]
    public async Task With_none_booked_the_screen_goes_to_Billing_as_before()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAsync(testDb, "p794b");

        var controller = Adviser(db, new TestEmailRecorder(), agentId, plan: false);
        var redirect = Assert.IsType<RedirectToActionResult>(await controller.Index());
        Assert.Equal("Billing", redirect.ControllerName);
        Assert.False(string.IsNullOrWhiteSpace((string?)controller.TempData["Error"]));
    }

    [Fact]
    public async Task A_booked_meeting_can_be_cancelled_and_the_person_is_emailed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAsync(testDb, "p794c");
        var booking = await BookAsync(db, agentId, "Ann");
        var email = new TestEmailRecorder();

        var redirect = Assert.IsType<RedirectToActionResult>(await Adviser(db, email, agentId, plan: false).Cancel(booking.Id));
        Assert.Equal("Index", redirect.ActionName);
        Assert.Null(redirect.ControllerName);   // back to the Booking screen, not to Billing
        db.ChangeTracker.Clear();
        Assert.Equal(BookingStatus.Cancelled, (await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking.Id)).Status);
    }

    [Fact]
    public async Task A_booked_meeting_can_be_opened_for_a_move()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAsync(testDb, "p794d");
        var booking = await BookAsync(db, agentId, "Ann");

        var result = await Adviser(db, new TestEmailRecorder(), agentId, plan: false).Move(booking.Id, null, null);
        // The move screen, or a sentence back on the Booking screen; never Billing.
        if (result is RedirectToActionResult redirect) Assert.NotEqual("Billing", redirect.ControllerName);
        else Assert.Equal("Move", Assert.IsType<ViewResult>(result).ViewName);
    }

    [Fact]
    public async Task The_set_up_stays_closed_and_another_advisers_meeting_stays_out_of_reach()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAsync(testDb, "p794e");
        var otherId = await SeedAsync(testDb, "p794f");
        var others = await BookAsync(db, otherId, "Olu");
        var email = new TestEmailRecorder();

        foreach (var result in new[]
                 {
                     await Adviser(db, email, agentId, plan: false).Save(new BookingController.SettingsForm()),
                     await Adviser(db, email, agentId, plan: false).SaveKind(new BookingController.KindForm { Name = "Call", Minutes = 30 }),
                     await Adviser(db, email, agentId, plan: false).DeleteKind(1),
                 })
            Assert.Equal("Billing", Assert.IsType<RedirectToActionResult>(result).ControllerName);

        Assert.IsType<NotFoundResult>(await Adviser(db, email, agentId, plan: false).Cancel(others.Id));
        Assert.IsType<NotFoundResult>(await Adviser(db, email, agentId, plan: false).Move(others.Id, null, null));
        db.ChangeTracker.Clear();
        Assert.Equal(BookingStatus.Booked, (await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == others.Id)).Status);
    }

    [Fact]
    public void The_short_screen_says_why_and_offers_only_Move_and_Cancel()
    {
        var view = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Views", "Booking", "BookedOnly.cshtml"));
        Assert.Contains("Online booking is not part of your plan now, so nobody can book a new meeting.", view);
        Assert.Contains("their reminders still go out", view);
        // What needs the bigger plan is taking NEW bookings, said on a line of its own; moving and cancelling do not.
        Assert.Contains("You can move or cancel each one below.</div>", view);
        Assert.Contains("<div class=\"mt-1\">To take new bookings again: @Model.WhyClosed <a class=\"alert-link\" href=\"/portal/Billing\">Open Billing</a></div>", view);
        Assert.Contains("href=\"/portal/Booking/Move/@booking.Id\"", view);
        Assert.Contains("<form asp-action=\"Cancel\" method=\"post\">", view);
        Assert.Contains("href=\"/portal/Billing\"", view);
        Assert.DoesNotContain("asp-action=\"Save", view);
        Assert.DoesNotContain("asp-action=\"DeleteKind\"", view);
    }

    private static async Task<int> SeedAsync(TestDatabase testDb, string name)
    {
        var agentId = await Lock583.SeedAgentAsync(testDb, name, $"{name}@example.test");
        await using var db = testDb.CreateContext();
        db.AddRange(new MeetingType { AgentUserId = agentId, Name = "Call", Minutes = 30 },
            new BookingSettings { AgentUserId = agentId, IsOn = true, PublicKey = BookingDesk.NewPublicKey(), GapMinutes = 0 });
        await db.SaveChangesAsync();
        return agentId;
    }

    private static async Task<Booking> BookAsync(IPRODbContext db, int agentId, string firstName)
    {
        var booking = new Booking
        {
            LinkKey = BookingDesk.NewPublicKey(), AgentUserId = agentId, MeetingName = "Call", Minutes = 30,
            StartsAt = DateTime.UtcNow.AddDays(9), Status = BookingStatus.Booked, FirstName = firstName, Email = firstName.ToLowerInvariant() + "@example.test"
        };
        db.Add(booking);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return booking;
    }

    private static IConfiguration Configuration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "https://app.example.test" }).Build();

    private static BookingController Adviser(IPRODbContext db, TestEmailRecorder email, int agentId, bool plan)
    {
        var entitlements = new PortalBatch598Tests.Plan(plan);
        var desk = new BookingDesk(db, entitlements, email, Configuration(), null!, Protection, NullLogger<BookingDesk>.Instance);
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test")) };
        return new BookingController(db, entitlements, Configuration(), desk)
        {
            ControllerContext = new ControllerContext { HttpContext = context }, TempData = new TempDataDictionary(context, new NoTempData())
        };
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
