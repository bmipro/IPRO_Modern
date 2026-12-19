using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// The focused audit of 2026-12-18 (TODO 779), first fix batch. The tests that book, move and cancel live in the
// booking flow's class, for its desk, its job and its seeded adviser.
public partial class SelfBooking658FlowTests
{
    // 779-01: the hour's 30 confirmations were taken before the time was checked, so 30 posts for a time nobody
    // offers closed the page to everyone for an hour without one email.
    [Fact]
    public async Task Posts_for_a_time_that_is_not_offered_use_none_of_the_advisers_confirmations()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _, kindId) = await SeedAsync(testDb, "a779");
        var email = new TestEmailRecorder();
        var desk = Desk(db, email);
        var page = (await desk.OpenAsync(agentId))!;

        var threeAtNight = Ten.Date.AddHours(3);
        for (var i = 0; i < AdviserSendAllowances.BookingConfirmationsAnHour + 5; i++)
            Assert.Equal(BookingDesk.TimeTaken, (await desk.BookAsync(page, kindId, threeAtNight, Visitor($"nobody{i}@example.test"), null, Now)).Problem);
        Assert.Empty(email.Sent);
        Assert.Equal(0, await AdviserSendAllowances.SentInWindowAsync(db, agentId, AdviserSendAllowances.BookingConfirmation));

        var held = await desk.BookAsync(page, kindId, Ten, Visitor("real@example.test"), null, Now);
        Assert.Null(held.Problem);
        Assert.Equal(BookingStatus.Held, held.Booking!.Status);
        Assert.Equal(1, await AdviserSendAllowances.SentInWindowAsync(db, agentId, AdviserSendAllowances.BookingConfirmation));
    }

    // 779-05: the person's own moves of one meeting are three a day. The adviser's moves are not counted.
    [Fact]
    public async Task A_person_moves_one_meeting_three_times_a_day_and_the_adviser_still_can()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "b779");
        var email = new TestEmailRecorder();
        var desk = Desk(db, email);
        var booking = (await desk.BookAsync((await desk.OpenAsync(agentId))!, kindId, Ten, Client(clientId), null, Now)).Booking!;

        foreach (var to in new[] { Ten.AddDays(1), Ten.AddDays(2), Ten.AddDays(1) })
            Assert.Null((await desk.MoveAsync(booking, to, Now)).Problem);
        Assert.Equal(3, BookingDesk.MovesByPersonADay);
        Assert.Equal(BookingDesk.MovedTooOften, (await desk.MoveAsync(booking, Ten.AddDays(2), Now)).Problem);
        Assert.Equal(Ten.AddDays(1), (await db.Bookings.AsNoTracking().SingleAsync()).StartsAt);

        Assert.Null((await desk.MoveAsync(booking, Ten.AddDays(2), Now, byPerson: false)).Problem);
        Assert.Equal(Ten.AddDays(2), (await db.Bookings.AsNoTracking().SingleAsync()).StartsAt);
        // the day after, the person can move it again
        Assert.Null((await desk.MoveAsync(booking, Ten.AddDays(1), Now.AddDays(1).AddMinutes(1))).Problem);
    }

    // 779-07: a time cancelled by its link before it was confirmed turned Cancelled and was kept for good.
    [Fact]
    public async Task A_time_cancelled_before_it_was_confirmed_is_forgotten_and_a_clients_cancelled_meeting_is_kept()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "c779");
        var email = new TestEmailRecorder();
        var desk = Desk(db, email);
        var page = (await desk.OpenAsync(agentId))!;
        var held = (await desk.BookAsync(page, kindId, Ten, Visitor("changed-mind@example.test"), null, Now)).Booking!;
        var booked = (await desk.BookAsync(page, kindId, Ten.AddDays(1), Client(clientId), null, Now)).Booking!;
        Assert.Null((await desk.CancelAsync(held, byPerson: true, Now)).Problem);
        Assert.Null((await desk.CancelAsync(booked, byPerson: true, Now)).Problem);
        Assert.Equal(2, await db.Bookings.CountAsync(b => b.Status == BookingStatus.Cancelled));

        await Job(db, desk, email).RunAsync(Now.AddHours(1));
        Assert.Equal(2, await db.Bookings.CountAsync());
        await Job(db, desk, email).RunAsync(Now.AddDays(3));
        var kept = await db.Bookings.AsNoTracking().SingleAsync();
        Assert.Equal((booked.Id, (int?)clientId), (kept.Id, kept.ClientId));
    }

    // 779-03: the files of a client in Recently Deleted are named by the bin's list only.
    [Fact]
    public async Task The_files_of_a_client_in_Recently_Deleted_are_not_reported_as_used_by_nothing()
    {
        Assert.Contains(("ClientRecycleBinItems", "BlobUrlsJson"), BlobReferences.ContentColumns);

        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, _) = await SeedAsync(testDb, "d779");
        const string binned = "https://iprotest.blob.core.windows.net/portal-documents/0f8fad5bd9cb469fa16570867728950e_t4-slip.pdf";
        const string orphan = "https://iprotest.blob.core.windows.net/portal-documents/7c9e6679742540de944be07fc1f90ae7_old.pdf";
        db.ClientRecycleBinItems.Add(new ClientRecycleBinItem
        {
            AgentUserId = agentId, OriginalClientId = clientId, DisplayName = "Ann Client", Email = "ann@example.test",
            DeletedAt = Now, PurgeAfter = Now.AddDays(30), PayloadJson = "{}", BlobUrlsJson = JsonSerializer.Serialize(new[] { binned })
        });
        await db.SaveChangesAsync();

        Assert.Equal(new[] { orphan }, (await BlobReferences.UnreferencedAsync(db, new[] { binned, orphan })).ToArray());
    }

    // 779-02 and 779-12: the Days off box is read only when it could hold a list this long, and no date is so late
    // that it has no day after it.
    [Fact]
    public void The_days_off_box_is_not_written_out_past_its_limit_and_takes_no_impossible_date()
    {
        Assert.Null(BookingController.DaysOffOn("9999-12-31"));
        Assert.Null(BookingController.DaysOffOn("9999-12-01 to 9999-12-31"));
        Assert.Null(BookingController.DaysOffOn("1999-12-31"));
        Assert.NotNull(BookingController.DaysOffOn("2100-12-31"));
        // 200 lines of a stretch each fit the box's limit
        Assert.True(string.Join("\n", Enumerable.Repeat("2026-12-24 to 2027-01-02", BookingSettings.MaxDaysOff)).Length <= BookingController.MaxDaysOffText);

        var source = Lock583.Read(@"src\IPRO.Web\Controllers\BookingController.cs");
        Assert.Contains("if (typed.Length > MaxDaysOffText)", source);
        Assert.Contains("if (daysOff.Count > BookingSettings.MaxDaysOff) break;", source);
        Assert.True(source.IndexOf("if (typed.Length > MaxDaysOffText)", StringComparison.Ordinal) < source.IndexOf("if (DaysOffOn(line) is { } days) daysOff.AddRange(days);", StringComparison.Ordinal));
    }

    // 779-15: a saved website address with a name in front of the host reads as that name on hover.
    [Fact]
    public void A_saved_website_address_carries_no_user_name_in_front_of_its_host()
    {
        Assert.Null(AgentOwnWebsite.NormalizeUrl("https://www.iproadvisers.com@other-site.example/"));
        Assert.Null(AgentOwnWebsite.NormalizeUrl("https://user:secret@www.example.com/"));
        Assert.Equal("https://www.example.com/", AgentOwnWebsite.NormalizeUrl("www.example.com"));
        Assert.Equal("https://www.example.com/about", AgentOwnWebsite.NormalizeUrl("https://www.example.com/about?x=1"));
    }

    // The fixes that are one line each, kept by their source: the day's caps are claimed before the booking (779-04),
    // a client's day counts cancelled bookings too (779-06), the sync keeps nothing without the lock (779-08), the
    // client hears of an infected file whatever the adviser's hour of notices (779-09), a file on a closed request
    // stays (779-10), a reminder does not invite a client again in silence (779-11), and an address with a space, a
    // comma or a bracket is refused before any allowance is used (779-26).
    [Fact]
    public void The_one_line_fixes_of_the_audit_are_in_place()
    {
        var form = Lock583.Read(@"src\IPRO.Web\Controllers\PublicBookingController.cs");
        Assert.Contains("var claimed = Interlocked.Increment(ref counter[0]) <= HoldsPerVisitorADay & Interlocked.Increment(ref mailbox[0]) <= EmailsPerMailboxADay;", form);
        Assert.Contains("if (outcome.Booking == null && outcome.Problem != BookingDesk.NotSent)", form);
        Assert.DoesNotContain("Volatile.Read(ref counter[0]) >= HoldsPerVisitorADay", form);
        Assert.Contains("email.IndexOfAny(NotInAnAddress) >= 0", form);

        var desk = Lock583.Read(@"src\IPRO.Web\Infrastructure\BookingDesk.cs");
        Assert.True(desk.IndexOf("Contains(startsAt)) return new(null, TimeTaken);", StringComparison.Ordinal)
            < desk.IndexOf("AdviserSendAllowances.BookingConfirmation, AdviserSendAllowances.BookingConfirmationsAnHour", StringComparison.Ordinal));

        var portal = Lock583.Read(@"src\IPRO.Web\Controllers\ClientPortalAppointmentsController.cs");
        Assert.Contains("CountAsync(b => b.ClientId == ClientId && b.CreatedAt >= now.AddDays(-1));", portal);

        Assert.Contains("if (calendar.Held && current.TryGetValue(followUp.Id, out var now) && now == dueAt) continue;", Lock583.Read(@"src\IPRO.Scheduler\GoogleCalendarSyncJob.cs"));

        var scan = Lock583.Read(@"src\IPRO.Web\Infrastructure\FileScanJob.cs");
        Assert.DoesNotContain("TryTakeHourlyAsync(_db, client.AgentUserId, Notice, NoticesAnHour, nowUtc)) return;", scan);
        Assert.Contains("if (await AdviserSendAllowances.TryTakeHourlyAsync(_db, client.AgentUserId, Notice, NoticesAnHour, nowUtc))", scan);

        Assert.Contains("where i.Id == onRequest && r.Status == DocumentRequestStatus.Closed select i.Id).AnyAsync())", Lock583.Read(@"src\IPRO.Web\Controllers\ClientPortalDocumentsController.cs"));
        Assert.Contains("if (request.Client.PortalActivatedAt == null && string.IsNullOrWhiteSpace(request.Client.PortalInviteToken))", Lock583.Read(@"src\IPRO.Web\Controllers\DocumentRequestsController.cs"));
        Assert.Contains("the hour's {Most} are used up", Lock583.Read(@"src\IPRO.Web\Infrastructure\BookingNotices.cs"));
    }
}
