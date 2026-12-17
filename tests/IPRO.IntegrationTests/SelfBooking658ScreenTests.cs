using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 658: the screens of online booking: whose they are, and what a stranger can make them do.
public class SelfBooking658ScreenTests
{
    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    [Fact]
    public async Task One_adviser_cannot_touch_anothers_meetings_or_kinds()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (_, kindId, _) = await SeedAsync(testDb, "s658");
        var (otherId, _, _) = await SeedAsync(testDb, "t658");
        var owner = await db.MeetingTypes.Where(t => t.Id == kindId).Select(t => t.AgentUserId).SingleAsync();
        var booking = new Booking { LinkKey = BookingDesk.NewPublicKey(), AgentUserId = owner, MeetingName = "Private", Minutes = 30, StartsAt = DateTime.UtcNow.AddDays(9), Status = BookingStatus.Booked, FirstName = "Ann", Email = "ann@example.test" };
        db.Add(booking);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var email = new TestEmailRecorder();
        Assert.IsType<NotFoundResult>(await Adviser(db, email, otherId).Cancel(booking.Id));
        Assert.IsType<NotFoundResult>(await Adviser(db, email, otherId).DeleteKind(kindId));
        Assert.IsType<NotFoundResult>(await Adviser(db, email, otherId).SaveKind(new BookingController.KindForm { Id = kindId, Name = "Mine", Minutes = 30 }));
        var screen = Assert.IsType<BookingController.ScreenModel>(Assert.IsType<ViewResult>(await Adviser(db, email, otherId).Index()).Model);
        Assert.Empty(screen.Upcoming);
        db.ChangeTracker.Clear();
        Assert.Equal(BookingStatus.Booked, (await db.Bookings.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("Call", await db.MeetingTypes.Where(t => t.Id == kindId).Select(t => t.Name).SingleAsync());
        Assert.Empty(email.Sent);
    }

    [Fact]
    public async Task The_adviser_moves_their_own_meeting_and_nobody_elses()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (ownerId, kindId, _) = await SeedAsync(testDb, "v773");
        var (otherId, _, _) = await SeedAsync(testDb, "w773");
        db.Clients.Add(new Client { AgentUserId = ownerId, FirstName = "Ann", LastName = "Client", Email = "ann@example.test" });
        await db.SaveChangesAsync();
        var clientId = await db.Clients.Select(c => c.Id).SingleAsync();
        var email = new TestEmailRecorder();
        var desk = Desk(db, email);
        var page = (await desk.OpenAsync(ownerId))!;
        var times = (await desk.TimesAsync(page, 30, DateTime.UtcNow))!;
        var (first, last) = (times[0], times[^1]);
        var booking = (await desk.BookAsync(page, kindId, first, new BookingDesk.Person(clientId, "Ann", "Client", "ann@example.test", ""), null, DateTime.UtcNow)).Booking!;
        db.ChangeTracker.Clear();
        email.Sent.Clear();
        static string At(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm");

        Assert.IsType<NotFoundResult>(await Adviser(db, email, otherId).Move(booking.Id, null, null));
        Assert.IsType<NotFoundResult>(await Adviser(db, email, otherId).MoveTo(booking.Id, At(last)));
        Assert.IsType<NotFoundResult>(await Adviser(db, email, ownerId).Move(booking.Id + 999, null, null));
        db.ChangeTracker.Clear();
        Assert.Equal(first, (await db.Bookings.AsNoTracking().SingleAsync()).StartsAt);

        var picker = Assert.IsType<BookingPickerModel>(Assert.IsType<ViewResult>(await Adviser(db, email, ownerId).Move(booking.Id, null, At(last))).Model);
        Assert.Equal(($"/portal/Booking/Move/{booking.Id}", (DateTime?)last, ""), (picker.Address, picker.Picked, picker.Phone));
        foreach (var wrong in new[] { null, "soon", At(last.AddDays(400)) })
            Assert.Single(Assert.IsType<BookingPickerModel>(Assert.IsType<ViewResult>(await Adviser(db, email, ownerId).MoveTo(booking.Id, wrong)).Model).Problems);
        Assert.Empty(email.Sent);

        var adviser = Adviser(db, email, ownerId);
        Assert.IsType<RedirectToActionResult>(await adviser.MoveTo(booking.Id, At(last)));
        Assert.Contains("Ann was emailed", (string)adviser.TempData["Success"]!);
        Assert.Single(email.Sent);
        adviser = Adviser(db, email, ownerId);
        Assert.IsType<RedirectToActionResult>(await adviser.MoveTo(booking.Id, At(last)));                // pressed twice
        Assert.Contains("already on", (string)adviser.TempData["Success"]!);
        Assert.Single(email.Sent);
        db.ChangeTracker.Clear();
        Assert.Equal(last, (await db.Bookings.AsNoTracking().SingleAsync()).StartsAt);

        // Over: back to the list, with the reason.
        await db.Bookings.ExecuteUpdateAsync(s => s.SetProperty(b => b.StartsAt, DateTime.UtcNow.AddDays(-3)));
        db.ChangeTracker.Clear();
        adviser = Adviser(db, email, ownerId);
        Assert.IsType<RedirectToActionResult>(await adviser.Move(booking.Id, null, null));
        Assert.Equal(BookingDesk.AlreadyOver, adviser.TempData["Error"]);
    }

    [Fact]
    public async Task Hours_that_make_no_sense_are_refused_and_nothing_is_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _, _) = await SeedAsync(testDb, "u658");
        var before = await db.BookingSettings.AsNoTracking().SingleAsync();
        foreach (var form in new[]
        {
            Form(d => d.Days[0].To1 = null), Form(d => d.Days[0].To1 = "08:00"), Form(d => d.DaysOff = "Christmas"),
            Form(d => d.NoticeHours = -1), Form(d => d.DaysAhead = 999), Form(d => d.Days.Clear()), Form(d => d.MaxPerDay = 0)
        })
            Assert.IsType<ViewResult>(await Adviser(db, new TestEmailRecorder(), agentId).Save(form));
        db.ChangeTracker.Clear();
        Assert.Equal(before.UpdatedAt, (await db.BookingSettings.AsNoTracking().SingleAsync()).UpdatedAt);
        Assert.IsType<RedirectToActionResult>(await Adviser(db, new TestEmailRecorder(), agentId).Save(Form(_ => { })));
        db.ChangeTracker.Clear();
        var after = await db.BookingSettings.AsNoTracking().SingleAsync();
        Assert.Equal(("1=09:00-12:00", before.PublicKey), (after.WeeklyHours, after.PublicKey));   // the shared address stays the same
    }

    [Fact]
    public async Task A_stranger_cannot_use_the_page_to_mail_links_or_the_same_person_over_and_over()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, kindId, key) = await SeedAsync(testDb, "v658");
        var email = new TestEmailRecorder();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var desk = Desk(db, email);
        var times = (await desk.TimesAsync((await desk.OpenAsync(agentId))!, 30, DateTime.UtcNow))!;
        BookingPersonForm Person(int i, string name = "Vera", string mail = "vera@example.test") => new()
        {
            Kind = kindId, At = times[i * 4].ToString("yyyy-MM-dd'T'HH:mm"), FirstName = name, Email = mail, ConsentGiven = true
        };
        foreach (var name in new[] { "https://bad.example", "www.bad.example", "a@b.example", " " })
            Assert.NotEmpty(((BookingPickerModel)Assert.IsType<ViewResult>(await Public(db, desk, cache).Book(key, Person(0, name))).Model!).Problems);
        var trap = Person(0);
        trap.Website = "filled by a script";
        await Public(db, desk, cache).Book(key, trap);
        Assert.Equal((0, 0), (await db.Bookings.CountAsync(), email.Sent.Count));

        for (var i = 0; i < 6; i++)
        {
            await Public(db, desk, cache, visitor: $"203.0.113.{i + 1}").Book(key, Person(i));
            await db.Bookings.ExecuteUpdateAsync(s => s.SetProperty(b => b.HeldUntil, (DateTime?)DateTime.UtcNow.AddMinutes(-1)));   // half an hour goes by
        }
        Assert.Equal(PublicBookingController.EmailsPerMailboxADay, email.Sent.Count);

        var anotherVisitor = 0;
        for (var i = 0; i < 8; i++)
        {
            await Public(db, desk, cache, visitor: "203.0.113.99").Book(key, Person(i + 8, mail: $"person{i}@example.test"));
            anotherVisitor = email.Sent.Count - PublicBookingController.EmailsPerMailboxADay;
        }
        Assert.Equal(PublicBookingController.HoldsPerVisitorADay, anotherVisitor);
    }

    [Fact]
    public async Task A_dead_or_made_up_address_says_so_and_names_nobody()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var desk = Desk(db, new TestEmailRecorder());
        var page = Public(db, desk, new MemoryCache(new MemoryCacheOptions()));
        Assert.Equal("~/Views/PublicBooking/Message.cshtml", Assert.IsType<ViewResult>(await page.Book(new string('a', 24), null, null, null)).ViewName);
        Assert.Equal("~/Views/PublicBooking/Message.cshtml", Assert.IsType<ViewResult>(await page.Manage("made-up")).ViewName);
        Assert.Equal(404, page.Response.StatusCode);
    }

    // ---- set-up ------------------------------------------------------------------------------------

    private static BookingController.SettingsForm Form(Action<BookingController.SettingsForm> change)
    {
        var form = new BookingController.SettingsForm { IsOn = true, Days = { new BookingController.DayRow { Day = 1, From1 = "09:00", To1 = "12:00" } } };
        change(form);
        return form;
    }

    private static async Task<(int AgentId, int KindId, string Key)> SeedAsync(TestDatabase testDb, string name)
    {
        var agentId = await Lock583.SeedAgentAsync(testDb, name, $"{name}@example.test");
        await using var db = testDb.CreateContext();
        var kind = new MeetingType { AgentUserId = agentId, Name = "Call", Minutes = 30 };
        var settings = new BookingSettings { AgentUserId = agentId, IsOn = true, PublicKey = BookingDesk.NewPublicKey(), GapMinutes = 0 };
        db.AddRange(kind, settings);
        await db.SaveChangesAsync();
        return (agentId, kind.Id, settings.PublicKey);
    }

    // The owner's first try on staging (2026-12-17): under "no-referrer" the browser sends "Origin: null" with the form, and
    // the Microsoft sign-in in front of staging refused "Book this time" with a 403. The address itself still never leaves.
    [Fact]
    public async Task The_pages_send_the_sites_name_with_a_form_and_never_the_private_link()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var page = Public(db, Desk(db, new TestEmailRecorder()), cache);
        await page.Manage("nothing");
        Assert.Equal("strict-origin", page.Response.Headers["Referrer-Policy"].ToString());
        var shell = Lock583.Read(@"src\IPRO.Web\Views\PublicBooking\_PublicShell.cshtml");
        Assert.Contains("<meta name=\"referrer\" content=\"strict-origin\" />", shell);
    }

    private static IConfiguration Configuration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "https://app.example.test" }).Build();

    private static BookingDesk Desk(IPRODbContext db, TestEmailRecorder email) =>
        new(db, new PortalBatch598Tests.Plan(true), email, Configuration(), null!, Protection, NullLogger<BookingDesk>.Instance);

    private static BookingController Adviser(IPRODbContext db, TestEmailRecorder email, int agentId)
    {
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test")) };
        return new BookingController(db, new PortalBatch598Tests.Plan(true), Configuration(), Desk(db, email))
        {
            ControllerContext = new ControllerContext { HttpContext = context }, TempData = new TempDataDictionary(context, new NoTempData())
        };
    }

    private static PublicBookingController Public(IPRODbContext db, BookingDesk desk, IMemoryCache cache, string visitor = "203.0.113.200")
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(visitor);
        return new PublicBookingController(db, desk, cache) { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
