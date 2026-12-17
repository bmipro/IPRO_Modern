using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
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
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 774: the calendar link. What it shows, and who can read it.
public class CalendarLink774Tests
{
    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();
    private static readonly DateTime Now = new(2027, 2, 8, 12, 0, 0, DateTimeKind.Utc);   // a Monday, 7 a.m. in Toronto
    private static readonly string Long = "R\u00e9vision de fin d'ann\u00e9e avec \ud83c\udf82 g\u00e2teau, les relev\u00e9s d'imp\u00f4t et la planification de la retraite pour toute la famille";
    private static readonly DateTime Ten = new(2027, 2, 10, 10, 0, 0);                    // Wednesday, the adviser's clock

    [Fact]
    public async Task It_shows_the_advisers_own_entries_at_the_right_instant_and_no_private_details()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(testDb, "a774", "Ann");
        var (_, otherClient) = await SeedAsync(testDb, "b774", "Zed");
        var booked = new ClientFollowUp { ClientId = clientId, Title = "Review: Ann Client", Notes = "SECRET-NOTE", DueAt = Ten, IsCompleted = true };
        db.AddRange(booked,
            new ClientFollowUp { ClientId = clientId, Title = "Call back, soon; please", DueAt = Ten.AddDays(1).AddHours(4), Notes = "SECRET-NOTE" },
            new ClientFollowUp { ClientId = clientId, Title = "Birthday", DueAt = new DateTime(2027, 2, 12) },
            new ClientFollowUp { ClientId = clientId, Title = "Summer", DueAt = new DateTime(2027, 7, 5, 9, 0, 0) },
            new ClientFollowUp { ClientId = clientId, Title = "Long ago", DueAt = Ten.AddDays(-90) },
            new ClientFollowUp { ClientId = clientId, Title = "Done early", DueAt = Ten.AddDays(2), IsCompleted = true },
            new ClientFollowUp { ClientId = clientId, Title = "Done last week", DueAt = Ten.AddDays(-7), IsCompleted = true },
            new ClientFollowUp { ClientId = clientId, Title = Long, DueAt = Ten.AddDays(3) },
            new ClientFollowUp { ClientId = clientId, Title = "Far ahead", DueAt = Ten.AddDays(500) },
            new ClientFollowUp { ClientId = otherClient, Title = "Not yours", DueAt = Ten });
        await db.SaveChangesAsync();
        db.Bookings.Add(new Booking { LinkKey = BookingDesk.NewPublicKey(), AgentUserId = agentId, ClientId = clientId, ClientFollowUpId = booked.Id, MeetingName = "Review", Minutes = 90, Place = "12 Main St, Toronto", StartsAt = Ten, Status = BookingStatus.Booked, FirstName = "Ann", Email = "ann-secret@example.test", Phone = "416-555-0177", Note = "SECRET-NOTE" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var links = Links(db);
        await links.CreateAsync(agentId, replace: false, Now);
        var text = (await links.ReadAsync(Sealed((await links.ScreenAsync(agentId)).Address!), Now))!;
        var events = text.Split("BEGIN:VEVENT").Skip(1).ToList();
        Assert.Equal(6, events.Count);
        Assert.DoesNotContain("Done early", text);          // done and still to come: gone, as from Google
        Assert.Contains("SUMMARY:Done last week", text);
        Assert.True(text.IndexOf("Done last week", StringComparison.Ordinal) < text.IndexOf("SUMMARY:Review", StringComparison.Ordinal), "oldest first");
        // A long title with accents and a picture is folded: no line over 75 bytes, and unfolded it is whole.
        Assert.All(text.Split("\r\n"), line => Assert.True(Encoding.UTF8.GetByteCount(line) <= 75, line));
        Assert.Contains("SUMMARY:" + Long.Replace(",", "\\,") + " (Ann Client)\r\n", text.Replace("\r\n ", ""));
        var review = Assert.Single(events, e => e.Contains("SUMMARY:Review: Ann Client\r\n"));
        Assert.Contains("DTSTART:20270210T150000Z\r\nDTEND:20270210T163000Z\r\n", review);       // 10:00 in Toronto, winter, 90 minutes
        Assert.Contains("LOCATION:12 Main St\\, Toronto\r\n", review);
        Assert.Contains($"UID:ipro-followup-{booked.Id}@iproadvisers.com\r\n", review);
        var call = Assert.Single(events, e => e.Contains("SUMMARY:Call back\\, soon\\; please (Ann Client)\r\n"));
        Assert.Contains("DTSTART:20270211T190000Z\r\nDTEND:20270211T200000Z\r\n", call);
        var birthday = Assert.Single(events, e => e.Contains("SUMMARY:Birthday (Ann Client)"));
        Assert.Contains("DTSTART;VALUE=DATE:20270212\r\nDTEND;VALUE=DATE:20270213\r\nTRANSP:TRANSPARENT\r\n", birthday);
        Assert.Contains("DTSTART:20270705T130000Z", Assert.Single(events, e => e.Contains("Summer")));   // summer time
        foreach (var secret in new[] { "SECRET-NOTE", "ann-secret", "416-555", "Not yours", "Zed", "example.test", "905-555" }) Assert.DoesNotContain(secret, text);
        Assert.StartsWith("BEGIN:VCALENDAR\r\n", text);
        Assert.EndsWith("END:VCALENDAR\r\n", text);
        Assert.Equal(events.Count, text.Split("END:VEVENT").Length - 1);
    }

    [Fact]
    public async Task Only_the_link_in_use_opens_it_and_a_new_one_ends_the_old()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await SeedAsync(testDb, "c774", "Ann");
        var links = Links(db);
        Assert.Null((await links.ScreenAsync(agentId)).Address);
        await links.CreateAsync(agentId, replace: true, Now);    // "a new link" with none yet: makes one
        var first = (await links.ScreenAsync(agentId)).Address!;
        Assert.StartsWith("https://app.example.test/PublicWebsite/CalendarLink/", first);
        var key = await db.CalendarLinks.AsNoTracking().Select(l => l.LinkKey).SingleAsync();
        Assert.DoesNotContain(key, first);
        await links.CreateAsync(agentId, replace: false, Now);   // pressed twice: the one they have stays
        Assert.Equal(key, await db.CalendarLinks.AsNoTracking().Select(l => l.LinkKey).SingleAsync());

        var link = Sealed(first);
        Assert.NotNull(await links.ReadAsync(link, Now));
        foreach (var bad in new[] { null, "", key, agentId.ToString(), link + "x", "x" + link, new string('a', 700) }) Assert.Null(await links.ReadAsync(bad, Now));

        // When a calendar last looked, on the adviser's clock, written down at most every ten minutes.
        Assert.Equal(new DateTime(2027, 2, 8, 7, 0, 0), (await links.ScreenAsync(agentId)).LastRead);
        await links.ReadAsync(link, Now.AddMinutes(5));
        Assert.Equal(Now, await db.CalendarLinks.AsNoTracking().Select(l => l.LastReadAt).SingleAsync());
        await links.ReadAsync(link, Now.AddMinutes(11));
        Assert.Equal(Now.AddMinutes(11), await db.CalendarLinks.AsNoTracking().Select(l => l.LastReadAt).SingleAsync());

        await links.CreateAsync(agentId, replace: true, Now);
        Assert.Null(await links.ReadAsync(link, Now));
        var second = Sealed((await links.ScreenAsync(agentId)).Address!);
        Assert.NotNull(await links.ReadAsync(second, Now));
        Assert.Null(await Links(db, included: false).ReadAsync(second, Now));          // a plan without the Calendar
        await db.AgentUsers.ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, false));
        Assert.Null(await links.ReadAsync(second, Now));
        await db.AgentUsers.ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, true));
        await links.RemoveAsync(agentId);
        Assert.Null(await links.ReadAsync(second, Now));
        Assert.Equal(0, await db.CalendarLinks.CountAsync());
    }

    [Fact]
    public async Task Only_the_owner_makes_or_ends_it_and_a_phone_gets_a_calendar()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await SeedAsync(testDb, "d774", "Ann");
        Assert.True(OwnerOnlyAreas.IsOwnerOnly("/CalendarLink/Create"));
        await Controller(db, agentId, teamMember: true).Create();
        Assert.Equal(0, await db.CalendarLinks.CountAsync());
        var refused = Controller(db, agentId, included: false);
        await refused.Create();
        Assert.Equal((0, true), (await db.CalendarLinks.CountAsync(), refused.TempData.ContainsKey("Error")));

        Assert.Equal("/portal/Account/Profile#calendar-link", Assert.IsType<RedirectResult>(await Controller(db, agentId).Create()).Url);
        var link = Sealed((await Links(db).ScreenAsync(agentId)).Address!);
        await Controller(db, agentId, teamMember: true).Replace();
        await Controller(db, agentId, teamMember: true).Remove();
        var phone = Controller(db, agentId);
        var file = Assert.IsType<FileContentResult>(await phone.Feed(link));
        Assert.Equal("text/calendar; charset=utf-8", file.ContentType);
        Assert.StartsWith("BEGIN:VCALENDAR", Encoding.UTF8.GetString(file.FileContents));
        Assert.Contains("no-store", phone.Response.Headers["Cache-Control"].ToString());
        Assert.IsType<NotFoundResult>(await phone.Feed("nothing"));
        await Controller(db, agentId, included: false).Remove();   // can be turned off on any plan
        Assert.IsType<NotFoundResult>(await phone.Feed(link));
    }

    [Fact]
    public void The_Apple_button_asks_for_the_link_securely()
    {
        Assert.Equal("webcals://app.iproadvisers.com/PublicWebsite/CalendarLink/abc/ipro.ics", CalendarLinks.AppleAddress("https://app.iproadvisers.com/PublicWebsite/CalendarLink/abc/ipro.ics"));
        Assert.Equal("webcal://localhost:5100/x/ipro.ics", CalendarLinks.AppleAddress("http://localhost:5100/x/ipro.ics"));
    }

    // The card's text is read, not rendered: what each state of the plan and of Google shows.
    [Fact]
    public void The_card_recommends_Google_Calendar_and_a_paused_link_offers_only_Turn_it_off()
    {
        var card = System.IO.File.ReadAllText(System.IO.Path.Combine(Root(), "src", "IPRO.Web", "Views", "Account", "_CalendarLink.cshtml")).Replace("\r\n", "\n");
        Assert.Contains("else if (googleIncluded)\n      {\n        <div class=\"alert alert-info small\"><strong>For the full version, use Google Calendar.</strong>", card);
        Assert.Contains("get the free Google Calendar app", card);
        Assert.Contains("href=\"@CalendarLinks.AppleAddress(Model.Address)\"", card);
        Assert.DoesNotContain("\"webcal://\"", card);
        var paused = card.IndexOf("@if (Model.Access.IsIncluded)\n          {", StringComparison.Ordinal);
        var replace = card.IndexOf("/portal/CalendarLink/Replace", StringComparison.Ordinal);
        var remove = card.IndexOf("/portal/CalendarLink/Remove", StringComparison.Ordinal);
        var close = card.IndexOf("          }\n", replace, StringComparison.Ordinal);
        Assert.True(paused > 0 && paused < replace && replace < close && close < remove, "Make a new link is inside the plan check, Turn it off outside it");
    }

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "IPRO.sln"))) dir = System.IO.Path.GetDirectoryName(dir);
        return dir!;
    }

    // ---- set-up ------------------------------------------------------------------------------------

    private static string Sealed(string address) => Uri.UnescapeDataString(address.Split('/')[^2]);

    private static CalendarLinks Links(IPRODbContext db, bool included = true) =>
        new(db, new Plan(included),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "https://app.example.test" }).Build(), Protection);

    private static CalendarLinkController Controller(IPRODbContext db, int agentId, bool included = true, bool teamMember = false)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, agentId.ToString()) };
        if (teamMember) claims.Add(new Claim("TeamMemberId", "5"));
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
        return new CalendarLinkController(Links(db, included), new Plan(included))
        {
            ControllerContext = new ControllerContext { HttpContext = context }, TempData = new TempDataDictionary(context, new NoTempData())
        };
    }

    private static async Task<(int AgentId, int ClientId)> SeedAsync(TestDatabase testDb, string name, string first)
    {
        var agentId = await Lock583.SeedAgentAsync(testDb, name, $"{name}@example.test");
        await using var db = testDb.CreateContext();
        var client = new Client { AgentUserId = agentId, FirstName = first, LastName = "Client", Email = $"{name}.client@example.test", Phone = "905-555-0144" };
        db.Add(client);
        await db.SaveChangesAsync();
        return (agentId, client.Id);
    }

    // Every feature, with or without the Calendar.
    private sealed class Plan : IPackageEntitlementService
    {
        private readonly bool _calendar;
        public Plan(bool calendar) => _calendar = calendar;

        public Task<PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) => Task.FromResult(new PackageFeatureAccess
        {
            FeatureCode = featureCode,
            IsIncluded = featureCode != PackageFeatureCodes.CalendarScheduler || _calendar
        });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(featureCode != PackageFeatureCodes.CalendarScheduler || _calendar);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) => Task.FromResult(agentIds.ToDictionary(a => a, _ => _calendar));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
