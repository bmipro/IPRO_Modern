using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 658 (decision 71): what happens to a booked meeting, on a real database, with a stand-in for Google.
public partial class SelfBooking658FlowTests
{
    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();
    private static readonly DateTime Now = new(2027, 2, 8, 12, 0, 0, DateTimeKind.Utc);   // a Monday, 7 a.m. in Toronto
    private static readonly DateTime Ten = new(2027, 2, 10, 10, 0, 0);                      // Wednesday, the adviser's clock

    [Fact]
    public async Task Two_people_who_press_the_same_time_at_once_get_one_meeting()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "a658");
        var email = new TestEmailRecorder();
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(async i =>
        {
            await using var db = testDb.CreateContext();
            var desk = Desk(db, email);
            var page = (await desk.OpenAsync(agentId))!;
            var person = i % 2 == 0 ? Client(clientId) : Visitor($"visitor{i}@example.test");
            return await desk.BookAsync(page, kindId, Ten, person, null, Now);
        }));
        var won = Assert.Single(outcomes, o => o.Booking != null);
        Assert.Null(won.Problem);
        Assert.All(outcomes.Where(o => o.Booking == null), o => Assert.Equal(BookingDesk.TimeTaken, o.Problem));
        await using var check = testDb.CreateContext();
        Assert.Equal(1, await check.Bookings.CountAsync());
    }

    [Fact]
    public async Task A_client_is_booked_at_once_with_one_calendar_entry_and_both_are_told()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "b658");
        var email = new TestEmailRecorder();
        var desk = Desk(db, email);
        var page = (await desk.OpenAsync(agentId))!;

        var booked = (await desk.BookAsync(page, kindId, Ten, Client(clientId), "My <b>taxes</b>", Now)).Booking!;
        db.ChangeTracker.Clear();
        var followUp = await db.ClientFollowUps.AsNoTracking().SingleAsync();
        Assert.Equal((clientId, Ten, "Review: Ann Client"), (followUp.ClientId, followUp.DueAt, followUp.Title));
        Assert.Equal(followUp.Id, (await db.Bookings.AsNoTracking().SingleAsync()).ClientFollowUpId);
        Assert.Equal(2, email.Sent.Count);
        Assert.Contains(email.Sent, m => m.Subject == "Ann Client booked a meeting: February 10 at 10:00 AM" && m.Html.Contains("My &lt;b&gt;taxes&lt;/b&gt;"));
        var letter = Assert.Single(email.Sent, m => m.Subject == "Lee Advisory: Your meeting is booked: February 10 at 10:00 AM");
        Assert.Contains("(Eastern Time)", letter.Html);

        // The hour and the gap around it are gone; a time in the past, off the grid or made up is refused.
        var times = (await desk.TimesAsync(page, 60, Now))!;
        Assert.DoesNotContain(times, t => t > Ten.AddMinutes(-75) && t < Ten.AddMinutes(75));
        foreach (var wrong in new[] { Ten, Ten.AddMinutes(7), Ten.AddDays(-7), Ten.AddDays(3).AddHours(12), Ten.AddDays(90) })
            Assert.Equal(BookingDesk.TimeTaken, (await desk.BookAsync(page, kindId, wrong, Client(clientId), null, Now)).Problem);
        Assert.Equal(BookingDesk.TimeTaken, (await desk.BookAsync(page, kindId + 999, Ten.AddDays(1), Client(clientId), null, Now)).Problem);
        Assert.Equal(1, await db.Bookings.CountAsync());
        Assert.NotEqual(0, booked.Id);
    }

    [Fact]
    public async Task A_visitor_holds_the_time_until_they_press_the_button_and_only_then_becomes_a_contact()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "c658");
        var email = new TestEmailRecorder();
        var desk = Desk(db, email);
        var page = (await desk.OpenAsync(agentId))!;

        var held = (await desk.BookAsync(page, kindId, Ten, Visitor("new@example.test"), null, Now)).Booking!;
        Assert.Equal((BookingStatus.Held, (int?)null), (held.Status, held.ClientFollowUpId));
        Assert.Equal((1, 0), (await db.Clients.CountAsync(), await db.ClientFollowUps.CountAsync()));
        Assert.Equal("Lee Advisory: Please confirm your meeting time", Assert.Single(email.Sent).Subject);
        Assert.Equal(BookingDesk.TimeTaken, (await desk.BookAsync(page, kindId, Ten, Client(clientId), null, Now)).Problem);
        Assert.Equal(BookingDesk.AlreadyHolding, (await desk.BookAsync(page, kindId, Ten.AddDays(1), Visitor("NEW@example.test"), null, Now)).Problem);

        // The link in the email opens this booking and nothing else does.
        var link = Uri.UnescapeDataString(Regex.Match(email.Sent[0].Html, "/PublicWebsite/Booking/([^\"]+)").Groups[1].Value);
        Assert.Equal(held.Id, (await desk.FromLinkAsync(link))!.Id);
        foreach (var bad in new[] { null, "", held.Id.ToString(), held.LinkKey, link + "x", "x" + link, new string('a', 700) }) Assert.Null(await desk.FromLinkAsync(bad));

        var confirmed = await desk.ConfirmAsync((await desk.FromLinkAsync(link))!, Now.AddMinutes(10));
        Assert.Null(confirmed.Problem);
        Assert.Null((await desk.ConfirmAsync((await desk.FromLinkAsync(link))!, Now.AddMinutes(11))).Problem);   // pressed twice
        db.ChangeTracker.Clear();
        var contact = await db.Clients.AsNoTracking().SingleAsync(c => c.Email == "new@example.test");
        Assert.False(contact.IsNewsletterSubscribed);
        Assert.Equal(contact.Id, (await db.ClientFollowUps.AsNoTracking().SingleAsync()).ClientId);
        Assert.Equal(3, email.Sent.Count);

        // A visitor with a client's address is that contact, and nothing on it changes.
        var known = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
        var second = (await desk.BookAsync(page, kindId, Ten.AddDays(1), Visitor(known.Email), null, Now)).Booking!;
        await desk.ConfirmAsync(second, Now);
        db.ChangeTracker.Clear();
        var after = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
        Assert.Equal((known.FirstName, known.Phone, clientId), (after.FirstName, after.Phone, (await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == second.Id)).ClientId));
        Assert.Equal(2, await db.Clients.CountAsync());
    }

    [Fact]
    public async Task A_time_confirmed_too_late_is_booked_only_if_nobody_took_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "d658");
        var desk = Desk(db, new TestEmailRecorder());
        var page = (await desk.OpenAsync(agentId))!;
        var late = (await desk.BookAsync(page, kindId, Ten, Visitor("late@example.test"), null, Now)).Booking!;
        var fine = (await desk.BookAsync(page, kindId, Ten.AddDays(1), Visitor("fine@example.test"), null, Now)).Booking!;
        var later = Now.AddMinutes(31);
        Assert.Null((await desk.BookAsync(page, kindId, Ten, Client(clientId), null, later)).Problem);
        Assert.Equal(BookingDesk.TimeTaken, (await desk.ConfirmAsync(late, later)).Problem);
        Assert.Null((await desk.ConfirmAsync(fine, later)).Problem);
        Assert.Equal(2, await db.ClientFollowUps.CountAsync());
    }

    [Fact]
    public async Task The_minutes_a_visitor_takes_to_confirm_do_not_break_the_notice()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _, kindId) = await SeedAsync(testDb, "j658");
        var desk = Desk(db, new TestEmailRecorder());
        var page = (await desk.OpenAsync(agentId))!;
        var picked = new DateTime(2027, 2, 9, 14, 55, 0, DateTimeKind.Utc);   // 24 hours and five minutes before
        var held = (await desk.BookAsync(page, kindId, Ten, Visitor("slow@example.test"), null, picked)).Booking!;
        Assert.Null((await desk.ConfirmAsync(held, picked.AddMinutes(20))).Problem);
    }

    [Fact]
    public async Task Google_is_asked_at_the_press_and_when_it_does_not_answer_nothing_is_booked()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "e658", google: true);
        var google = new StubGoogle();
        var desk = Desk(db, new TestEmailRecorder(), google);
        var page = (await desk.OpenAsync(agentId))!;
        Assert.Contains(Ten, (await desk.TimesAsync(page, 60, Now))!);

        // 10:30 to 11:00 a.m. in Toronto, added after the page was shown.
        google.Busy.Add(new GoogleBusyTime("dentist", new DateTime(2027, 2, 10, 15, 30, 0), new DateTime(2027, 2, 10, 16, 0, 0), false));
        Assert.Equal(BookingDesk.TimeTaken, (await desk.BookAsync(page, kindId, Ten, Client(clientId), null, Now)).Problem);
        google.Busy.Add(new GoogleBusyTime("holiday", new DateTime(2027, 2, 11), new DateTime(2027, 2, 13), true));
        var times = (await desk.TimesAsync(page, 60, Now))!;
        Assert.DoesNotContain(times, t => t.Date == new DateTime(2027, 2, 11) || t.Date == new DateTime(2027, 2, 12));
        Assert.Contains(times, t => t.Date == new DateTime(2027, 2, 15));

        google.Fails = true;
        Assert.Null(await desk.TimesAsync(page, 60, Now));
        Assert.Equal(BookingDesk.CannotCheck, (await desk.BookAsync(page, kindId, Ten.AddDays(5), Client(clientId), null, Now)).Problem);
        Assert.Equal(0, await db.Bookings.CountAsync());
    }

    [Fact]
    public async Task A_meeting_is_moved_and_cancelled_until_24_hours_before()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "f658", google: true);
        var (email, google) = (new TestEmailRecorder(), new StubGoogle());
        var desk = Desk(db, email, google);
        var page = (await desk.OpenAsync(agentId))!;
        var booking = (await desk.BookAsync(page, kindId, Ten, Client(clientId), null, Now)).Booking!;
        await db.ClientFollowUps.ExecuteUpdateAsync(s => s.SetProperty(f => f.GoogleEventId, "ev-1"));
        google.Busy.Add(new GoogleBusyTime("ev-1", new DateTime(2027, 2, 10, 15, 0, 0), new DateTime(2027, 2, 10, 16, 0, 0), false));
        db.ChangeTracker.Clear();
        booking = await db.Bookings.SingleAsync();
        email.Sent.Clear();

        // Half an hour later overlaps only itself, so it may.
        Assert.Null((await desk.MoveAsync(booking, Ten.AddMinutes(30), Now)).Problem);
        db.ChangeTracker.Clear();
        var followUp = await db.ClientFollowUps.AsNoTracking().SingleAsync();
        Assert.Equal((Ten.AddMinutes(30), (string?)null), (followUp.DueAt, followUp.GoogleEventId));
        Assert.Equal(new[] { "ev-1" }, google.Deleted);
        Assert.Equal(2, email.Sent.Count);
        Assert.Contains(email.Sent, m => m.Html.Contains("It was Wednesday, February 10 at 10:00 AM"));

        booking = await db.Bookings.SingleAsync();
        var tooLate = new DateTime(2027, 2, 9, 15, 31, 0, DateTimeKind.Utc);   // 23 hours 59 minutes before
        Assert.Equal(BookingDesk.TooLate, (await desk.MoveAsync(booking, Ten.AddDays(5), tooLate)).Problem);
        Assert.Equal(BookingDesk.TooLate, (await desk.CancelAsync(booking, byPerson: true, tooLate)).Problem);
        Assert.Null((await desk.CancelAsync(booking, byPerson: true, tooLate.AddMinutes(-1))).Problem);
        db.ChangeTracker.Clear();
        Assert.Equal(0, await db.ClientFollowUps.CountAsync());
        Assert.Equal(BookingStatus.Cancelled, (await db.Bookings.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(4, email.Sent.Count);
        google.Busy.Clear();
        Assert.Contains(Ten.AddMinutes(30), (await desk.TimesAsync(page, 60, Now))!);   // the time is free again
        await desk.CancelAsync(await db.Bookings.SingleAsync(), byPerson: true, Now);
        Assert.Equal(4, email.Sent.Count);                                           // pressed again: nobody is told twice
    }

    [Fact]
    public async Task What_the_adviser_does_in_Google_reaches_the_booking_and_the_person()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "g658", google: true);
        var (email, google) = (new TestEmailRecorder(), new StubGoogle());
        var desk = Desk(db, email, google);
        var far = new DateTime(DateTime.UtcNow.Year + 2, 3, 3, 10, 0, 0);
        db.Bookings.Add(new Booking { LinkKey = BookingDesk.NewPublicKey(), AgentUserId = agentId, ClientId = clientId, MeetingName = "Review", Minutes = 90, StartsAt = far, Status = BookingStatus.Booked, BookedAt = DateTime.UtcNow, FirstName = "Ann", Email = "ann@example.test" });
        var followUp = new ClientFollowUp { ClientId = clientId, Title = "Review: Ann Client", DueAt = far };
        db.ClientFollowUps.Add(followUp);
        await db.SaveChangesAsync();
        await db.Bookings.ExecuteUpdateAsync(s => s.SetProperty(b => b.ClientFollowUpId, (int?)followUp.Id));
        db.ChangeTracker.Clear();

        await Sync(db, email, google, desk).SyncNowAsync(agentId);
        Assert.Equal((far, (DateTime?)far.AddMinutes(90)), Assert.Single(google.Created));   // at its own length, not an hour
        Assert.Equal("new-1", await db.ClientFollowUps.AsNoTracking().Select(f => f.GoogleEventId).SingleAsync());

        // Moved by two hours in Google.
        var zone = AgentLocalTime.Zone(null);
        var moved = TimeZoneInfo.ConvertTimeToUtc(far.AddHours(2), zone);
        google.Listed.Add(new GoogleCalendarEventData("new-1", "Review: Ann Client", moved, moved.AddMinutes(90), false, TimeZone: "America/Toronto"));
        await Sync(db, email, google, desk).SyncNowAsync(agentId);
        db.ChangeTracker.Clear();
        Assert.Equal(far.AddHours(2), (await db.Bookings.AsNoTracking().SingleAsync()).StartsAt);
        Assert.StartsWith("Lee Advisory: Your meeting has moved", Assert.Single(email.Sent).Subject);

        // Deleted in Google.
        google.Listed.Clear();
        google.Listed.Add(new GoogleCalendarEventData("new-1", "", DateTime.MinValue, null, true));
        await Sync(db, email, google, desk).SyncNowAsync(agentId);
        db.ChangeTracker.Clear();
        Assert.Equal(BookingStatus.Cancelled, (await db.Bookings.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(0, await db.ClientFollowUps.CountAsync());
        Assert.StartsWith("Lee Advisory: Your meeting was cancelled", email.Sent[^1].Subject);
        Assert.Equal(2, email.Sent.Count);
    }

    [Fact]
    public async Task One_reminder_the_day_before_and_unconfirmed_times_are_forgotten()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "h658");
        var email = new TestEmailRecorder();
        var desk = Desk(db, email);
        var page = (await desk.OpenAsync(agentId))!;
        await desk.BookAsync(page, kindId, Ten, Client(clientId), null, Now);
        await desk.BookAsync(page, kindId, Ten.AddDays(5), Visitor("gone@example.test"), null, Now);
        email.Sent.Clear();

        var start = new DateTime(2027, 2, 10, 15, 0, 0, DateTimeKind.Utc);
        await Job(db, desk, email).RunAsync(start.AddHours(-24).AddMinutes(-1));
        Assert.Empty(email.Sent);
        await Job(db, desk, new TestEmailRecorder { Answer = IPRO.Email.EmailSendResult.FailedTransient("busy") }).RunAsync(start.AddHours(-24));
        await Job(db, desk, email).RunAsync(start.AddHours(-23));
        await Job(db, desk, email).RunAsync(start.AddHours(-22));
        Assert.Equal("Lee Advisory: Reminder: your meeting on February 10 at 10:00 AM", Assert.Single(email.Sent).Subject);
        await Job(db, desk, email).RunAsync(Now.AddDays(3));
        Assert.Equal(1, await db.Bookings.CountAsync());
    }

    [Fact]
    public async Task Nobody_is_booked_when_it_is_off_the_plan_lacks_it_or_the_account_is_closed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _, _) = await SeedAsync(testDb, "i658");
        var key = await db.BookingSettings.Select(s => s.PublicKey).SingleAsync();
        Assert.NotNull(await Desk(db, new TestEmailRecorder()).OpenAsync(key));
        foreach (var bad in new[] { null, "", "short", key + "0", new string('f', 24) }) Assert.Null(await Desk(db, new TestEmailRecorder()).OpenAsync(bad));
        Assert.Null(await Desk(db, new TestEmailRecorder(), portal: false).OpenAsync(agentId));
        await db.AgentUsers.ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, false));
        Assert.Null(await Desk(db, new TestEmailRecorder()).OpenAsync(agentId));
        await db.AgentUsers.ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, true));
        await db.BookingSettings.ExecuteUpdateAsync(s => s.SetProperty(b => b.IsOn, false));
        Assert.Null(await Desk(db, new TestEmailRecorder()).OpenAsync(agentId));
    }

    [Fact]
    public async Task A_birthday_takes_no_time_and_a_meeting_marked_done_early_still_does()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "k658", google: true);
        var google = new StubGoogle();
        var desk = Desk(db, new TestEmailRecorder(), google);
        var page = (await desk.OpenAsync(agentId))!;
        // iPro's own birthday reminder, as the sync writes it: an all-day event Google calls busy.
        db.ClientFollowUps.Add(new ClientFollowUp { ClientId = clientId, Title = "Birthday: Ann", DueAt = Ten.Date, GoogleEventId = "cake" });
        await db.SaveChangesAsync();
        google.Busy.Add(new GoogleBusyTime("cake", Ten.Date, Ten.Date.AddDays(1), true));
        Assert.Null((await desk.BookAsync(page, kindId, Ten, Client(clientId), null, Now)).Problem);

        await db.ClientFollowUps.Where(f => f.DueAt == Ten).ExecuteUpdateAsync(s => s.SetProperty(f => f.IsCompleted, true));
        Assert.Equal(BookingDesk.TimeTaken, (await desk.BookAsync(page, kindId, Ten, Visitor("second@example.test"), null, Now)).Problem);
    }

    [Fact]
    public async Task A_meeting_that_is_over_is_never_cancelled_and_nobody_is_told()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "l658");
        var email = new TestEmailRecorder();
        var desk = Desk(db, email);
        var booking = (await desk.BookAsync((await desk.OpenAsync(agentId))!, kindId, Ten, Client(clientId), null, Now)).Booking!;
        email.Sent.Clear();
        Assert.Equal(BookingDesk.AlreadyOver, (await desk.CancelAsync(booking, byPerson: false, Now.AddDays(30))).Problem);
        Assert.Empty(email.Sent);
        Assert.Equal(1, await db.ClientFollowUps.CountAsync());
    }

    // 773: the 24 hours, the notice and the most a day are for other people; the person is told, the adviser is not.
    [Fact]
    public async Task The_adviser_moves_a_meeting_until_it_starts_and_only_the_person_is_told()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "n773", google: true);
        var (email, google) = (new TestEmailRecorder(), new StubGoogle());
        var desk = Desk(db, email, google);
        var booking = (await desk.BookAsync((await desk.OpenAsync(agentId))!, kindId, Ten, Client(clientId), null, Now)).Booking!;
        var other = (await desk.BookAsync((await desk.OpenAsync(agentId))!, kindId, Ten.AddHours(6), Client(clientId), null, Now)).Booking!;
        var ownEntry = booking.ClientFollowUpId;
        // Marked done early, on Google, with booking switched off and one meeting a day at most, the other one.
        await db.ClientFollowUps.Where(f => f.Id == ownEntry).ExecuteUpdateAsync(s => s.SetProperty(f => f.GoogleEventId, "ev-1").SetProperty(f => f.IsCompleted, true).SetProperty(f => f.CompletedAt, (DateTime?)Now));
        await db.BookingSettings.ExecuteUpdateAsync(s => s.SetProperty(b => b.IsOn, false).SetProperty(b => b.MaxPerDay, (int?)1));
        await db.Bookings.ExecuteUpdateAsync(s => s.SetProperty(b => b.ReminderSentAt, (DateTime?)Now));
        db.ChangeTracker.Clear();
        booking = await db.Bookings.SingleAsync(b => b.Id != other.Id);
        email.Sent.Clear();

        var hourBefore = new DateTime(2027, 2, 10, 14, 0, 0, DateTimeKind.Utc);   // 9:00 a.m. in Toronto, the same day
        var afternoon = Ten.AddHours(4);
        Assert.Contains(afternoon, (await desk.TimesAsync((await desk.ForAdviserAsync(agentId))!, 60, hourBefore, booking))!);
        Assert.Equal(BookingDesk.TooLate, BookingDesk.WhyNotMove(booking, await db.AgentUsers.AsNoTracking().SingleAsync(), byPerson: true, hourBefore));   // the person may not
        var moved = await desk.MoveAsync(booking, afternoon, hourBefore, byPerson: false);
        Assert.Equal((null, true), (moved.Problem, moved.EmailSent));
        db.ChangeTracker.Clear();
        var followUp = await db.ClientFollowUps.AsNoTracking().SingleAsync(f => f.Id == ownEntry);
        Assert.Equal((afternoon, (string?)null, false, (DateTime?)null), (followUp.DueAt, followUp.GoogleEventId, followUp.IsCompleted, followUp.CompletedAt));
        Assert.Equal(afternoon, (await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking.Id)).StartsAt);
        Assert.Equal(new[] { "ev-1" }, google.Deleted);
        var letter = Assert.Single(email.Sent);
        Assert.StartsWith("Lee Advisory: Your meeting has moved", letter.Subject);
        Assert.Contains("It was Wednesday, February 10 at 10:00 AM", letter.Html);

        // That letter is the reminder: no second one minutes later. Moved well ahead, the day-before one comes again.
        await Job(db, desk, email).RunAsync(hourBefore.AddMinutes(10));
        Assert.Single(email.Sent);
        db.ChangeTracker.Clear();
        booking = await db.Bookings.SingleAsync(b => b.Id == booking.Id);
        Assert.Null((await desk.MoveAsync(booking, Ten.AddDays(5), hourBefore, byPerson: false)).Problem);
        await Job(db, desk, email).RunAsync(new DateTime(2027, 2, 14, 15, 30, 0, DateTimeKind.Utc));
        Assert.StartsWith("Lee Advisory: Reminder", email.Sent[^1].Subject);
        db.ChangeTracker.Clear();
        booking = await db.Bookings.SingleAsync(b => b.Id == booking.Id);
        Assert.Null((await desk.MoveAsync(booking, afternoon, hourBefore, byPerson: false)).Problem);
        email.Sent.RemoveRange(1, email.Sent.Count - 1);
        db.ChangeTracker.Clear();

        // What was set for other people is still set.
        var settings = await db.BookingSettings.AsNoTracking().SingleAsync();
        Assert.Equal((24, (int?)1, false), (settings.NoticeHours, settings.MaxPerDay, settings.IsOn));

        // Taken, outside the hours, in the past, over, or cancelled: nothing changes and nobody is told.
        booking = await db.Bookings.SingleAsync(b => b.Id == booking.Id);
        google.Busy.Add(new GoogleBusyTime("dentist", new DateTime(2027, 2, 11, 15, 0, 0), new DateTime(2027, 2, 11, 16, 0, 0), false));
        foreach (var wrong in new[] { Ten.AddDays(1), Ten.AddDays(1).AddHours(12), Ten.AddDays(-1) })
            Assert.Equal(BookingDesk.TimeTaken, (await desk.MoveAsync(booking, wrong, hourBefore, byPerson: false)).Problem);
        google.Fails = true;
        Assert.Equal(BookingDesk.NotMoved, (await desk.MoveAsync(booking, Ten.AddDays(5), hourBefore, byPerson: false)).Problem);
        google.Fails = false;
        Assert.Equal(BookingDesk.AlreadyOver, (await desk.MoveAsync(booking, Ten.AddDays(5), hourBefore.AddDays(1), byPerson: false)).Problem);
        await desk.CancelAsync(booking, byPerson: false, hourBefore);
        Assert.Equal(BookingDesk.AlreadyCancelled, (await desk.MoveAsync(booking, Ten.AddDays(5), hourBefore, byPerson: false)).Problem);
        Assert.Equal(2, email.Sent.Count);   // the move and the cancellation
        Assert.Equal(afternoon, (await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking.Id)).StartsAt);
    }

    [Fact]
    public async Task News_from_Google_that_is_older_than_a_move_made_here_changes_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "p773", google: true);
        var email = new TestEmailRecorder();
        var desk = Desk(db, email);
        var booking = (await desk.BookAsync((await desk.OpenAsync(agentId))!, kindId, Ten, Client(clientId), null, Now)).Booking!;
        Assert.Null((await desk.MoveAsync(booking, Ten.AddDays(5), Now, byPerson: false)).Problem);
        email.Sent.Clear();
        db.ChangeTracker.Clear();
        var notifier = new AppointmentMoveNotifier(db, email, Configuration(), NullLogger<AppointmentMoveNotifier>.Instance, desk);
        var entry = booking.ClientFollowUpId!.Value;
        await notifier.NotifyAsync(entry, Ten, Ten.AddHours(1));   // the sync's list said 11:00, and then said it was deleted
        await notifier.NotifyRemovedAsync(entry);
        var now = await db.Bookings.AsNoTracking().SingleAsync();
        Assert.Equal((BookingStatus.Booked, Ten.AddDays(5)), (now.Status, now.StartsAt));
        Assert.Empty(email.Sent);

        // Moved in Google to later the same day: told once, not reminded on top.
        var soon = DateTime.UtcNow;
        var later = AgentLocalTime.FromUtc(soon.AddHours(6), null);
        later = later.AddTicks(-(later.Ticks % TimeSpan.TicksPerSecond));
        if (later.TimeOfDay == TimeSpan.Zero) later = later.AddMinutes(1);
        await db.ClientFollowUps.ExecuteUpdateAsync(s => s.SetProperty(f => f.DueAt, later));
        await notifier.NotifyAsync(entry, Ten.AddDays(5), later);
        Assert.StartsWith("Lee Advisory: Your meeting has moved", Assert.Single(email.Sent).Subject);
        Assert.NotNull((await db.Bookings.AsNoTracking().SingleAsync()).ReminderSentAt);
    }

    [Theory]
    [InlineData(true, false, true)]     // the adviser cancels and can be booked: the person is shown where
    [InlineData(false, false, false)]   // booking is off: the page would lead nowhere
    [InlineData(true, true, false)]     // they cancelled it themselves
    public async Task A_meeting_the_adviser_cancels_comes_with_a_way_to_book_again(bool isOn, bool byPerson, bool link)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "o773");
        var email = new TestEmailRecorder();
        var desk = Desk(db, email);
        var page = (await desk.OpenAsync(agentId))!;
        var booking = (await desk.BookAsync(page, kindId, Ten, Client(clientId), null, Now)).Booking!;
        await db.BookingSettings.ExecuteUpdateAsync(s => s.SetProperty(b => b.IsOn, isOn));
        email.Sent.Clear();
        Assert.Null((await desk.CancelAsync(booking, byPerson, Now)).Problem);
        var letter = Assert.Single(email.Sent, m => m.Subject.StartsWith("Lee Advisory: Your meeting was cancelled", StringComparison.Ordinal));
        Assert.Equal(link, letter.Html.Contains($"/PublicWebsite/Book/{page.Settings.PublicKey}\"", StringComparison.Ordinal));
        Assert.Equal(link, letter.Html.Contains("Pick another time", StringComparison.Ordinal));
        Assert.Equal(!link && !byPerson, letter.Html.Contains("Please get in touch to find another time.", StringComparison.Ordinal));
        Assert.DoesNotContain("/PublicWebsite/Booking/", letter.Html);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Moved_or_cancelled_while_the_sync_writes_to_Google_leaves_no_stray_event(bool cancel)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "m658", google: true);
        var (email, google) = (new TestEmailRecorder(), new StubGoogle());
        var desk = Desk(db, email, google);
        var booking = (await desk.BookAsync((await desk.OpenAsync(agentId))!, kindId, Ten, Client(clientId), null, Now)).Booking!;
        db.ClientFollowUps.Add(new ClientFollowUp { ClientId = clientId, Title = "Other", DueAt = Ten.AddDays(20) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        google.WhileCreating = async () =>
        {
            await using var other = testDb.CreateContext();
            var theirs = Desk(other, email, google);
            var row = await other.Bookings.SingleAsync(b => b.Id == booking.Id);
            var outcome = cancel ? await theirs.CancelAsync(row, byPerson: true, Now) : await theirs.MoveAsync(row, Ten.AddDays(1), Now);
            Assert.Null(outcome.Problem);
        };
        await Sync(db, email, google, desk).SyncNowAsync(agentId);
        db.ChangeTracker.Clear();
        Assert.Equal(new[] { "new-1" }, google.Deleted);
        Assert.Equal("new-2", await db.ClientFollowUps.AsNoTracking().Where(f => f.Title == "Other").Select(f => f.GoogleEventId).SingleAsync());   // the others keep theirs
        await Sync(db, email, google, desk).SyncNowAsync(agentId);
        Assert.Equal(cancel ? 2 : 3, google.Created.Count);
        if (!cancel) Assert.Equal(Ten.AddDays(1), google.Created[2].Start);
    }

    [Fact]
    public async Task A_change_in_Google_that_a_stopped_run_saved_is_made_good_by_the_next()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, _) = await SeedAsync(testDb, "n658", google: true);
        var (email, google) = (new TestEmailRecorder(), new StubGoogle());
        var desk = Desk(db, email, google);
        var far = new DateTime(DateTime.UtcNow.Year + 2, 3, 3, 10, 0, 0);
        foreach (var name in new[] { "moved", "deleted" })
        {
            var followUp = new ClientFollowUp { ClientId = clientId, Title = name, DueAt = name == "moved" ? far.Date : far, GoogleEventId = name == "moved" ? name : null, GoogleUnlinkedAt = name == "moved" ? null : DateTime.UtcNow };
            db.Add(followUp);
            await db.SaveChangesAsync();
            db.Add(new Booking { LinkKey = BookingDesk.NewPublicKey(), AgentUserId = agentId, ClientId = clientId, ClientFollowUpId = followUp.Id, MeetingName = name, Minutes = 30, StartsAt = far, Status = BookingStatus.Booked, FirstName = "Ann", Email = "ann@example.test" });
            await db.SaveChangesAsync();
        }
        db.ChangeTracker.Clear();
        await Sync(db, email, google, desk).SyncNowAsync(agentId);
        await Sync(db, email, google, desk).SyncNowAsync(agentId);
        db.ChangeTracker.Clear();
        var rows = await db.Bookings.AsNoTracking().ToDictionaryAsync(b => b.MeetingName);
        Assert.Equal((far.Date, BookingStatus.Cancelled), (rows["moved"].StartsAt, rows["deleted"].Status));
        Assert.Equal(2, email.Sent.Count);
        Assert.All(email.Sent, m => Assert.DoesNotContain("12:00 AM", m.Subject + m.Html));   // made all-day: a date, no hour
    }

    [Fact]
    public async Task A_deleted_client_comes_back_with_their_meeting_and_the_link_they_were_sent()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId, kindId) = await SeedAsync(testDb, "o658");
        var desk = Desk(db, new TestEmailRecorder());
        var booking = (await desk.BookAsync((await desk.OpenAsync(agentId))!, kindId, Ten, Client(clientId), null, Now)).Booking!;
        var link = desk.Link(booking);
        db.ChangeTracker.Clear();
        var item = (await ClientRecycleBin.DeleteToBinAsync(db, clientId))!;
        db.ChangeTracker.Clear();
        Assert.Null(await desk.FromLinkAsync(link));
        var restored = await ClientRecycleBin.RestoreAsync(db, item.Id, agentId);
        db.ChangeTracker.Clear();
        var back = (await desk.FromLinkAsync(link))!;
        Assert.Equal((restored, BookingStatus.Booked), (back.ClientId, back.Status));
        Assert.Equal(back.ClientFollowUpId, await db.ClientFollowUps.AsNoTracking().Select(f => (int?)f.Id).SingleAsync());
    }

    [Theory]
    [InlineData("""{"id":"a","start":{"dateTime":"2027-02-10T10:00:00-05:00"},"end":{"dateTime":"2027-02-10T11:00:00-05:00"}}""", true)]
    [InlineData("""{"id":"a","start":{"date":"2027-02-10"},"end":{"date":"2027-02-11"}}""", true)]
    [InlineData("""{"id":"a","transparency":"transparent","start":{"date":"2027-02-10"},"end":{"date":"2027-02-11"}}""", false)]
    [InlineData("""{"id":"a","status":"cancelled"}""", false)]
    [InlineData("""{"id":"a","eventType":"birthday","start":{"date":"2027-02-10"},"end":{"date":"2027-02-11"}}""", false)]
    [InlineData("""{"id":"a","eventType":"outOfOffice","start":{"dateTime":"2027-02-10T10:00:00Z"},"end":{"dateTime":"2027-02-10T11:00:00Z"}}""", true)]
    [InlineData("""{"id":"a","attendees":[{"self":true,"responseStatus":"declined"}],"start":{"dateTime":"2027-02-10T10:00:00Z"},"end":{"dateTime":"2027-02-10T11:00:00Z"}}""", false)]
    [InlineData("""{"id":"a","attendees":[{"responseStatus":"declined"}],"start":{"dateTime":"2027-02-10T10:00:00Z"},"end":{"dateTime":"2027-02-10T11:00:00Z"}}""", true)]
    public void What_Google_calls_free_takes_no_time(string json, bool busy)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(busy, GoogleCalendarService.Busy(document.RootElement) != null);
    }

    [Fact]
    public void The_calendar_file_carries_the_instant_and_keeps_to_its_format()
    {
        var booking = new Booking { Id = 5, MeetingName = "Review; plans, and more " + new string('x', 70), Place = "Suite 4, 1 Main St", StartsAt = Ten, Minutes = 60 };
        var text = BookingCalendarFile.Text(booking, new AgentUser { FirstName = "Pat", LastName = "Lee" }, Now);
        Assert.Contains("DTSTART:20270210T150000Z\r\n", text);
        Assert.Contains("DTEND:20270210T160000Z\r\n", text);
        Assert.Contains("LOCATION:Suite 4\\, 1 Main St\r\n", text);
        Assert.Contains("SUMMARY:Review\\; plans\\, and more", text);
        Assert.All(text.Split("\r\n"), line => Assert.True(line.Length <= 75));
    }

    // ---- set-up ------------------------------------------------------------------------------------

    private static BookingDesk.Person Client(int id) => new(id, "Ann", "Client", "ann@example.test", "416-555-0100");
    private static BookingDesk.Person Visitor(string email) => new(null, "Vera", "Visitor", email, "");

    private static IConfiguration Configuration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "https://app.example.test" }).Build();

    private static BookingDesk Desk(IPRODbContext db, TestEmailRecorder email, StubGoogle? google = null, bool portal = true) =>
        new(db, new Plan(portal), email, Configuration(), google ?? new StubGoogle(), Protection, NullLogger<BookingDesk>.Instance);

    private static BookingReminderJob Job(IPRODbContext db, BookingDesk desk, TestEmailRecorder email) =>
        new(db, desk, email, Configuration(), NullLogger<BookingReminderJob>.Instance);

    private static GoogleCalendarSyncJob Sync(IPRODbContext db, TestEmailRecorder email, StubGoogle google, BookingDesk desk) =>
        new(db, google, Protection, new Plan(true), NullLogger<GoogleCalendarSyncJob>.Instance,
            new AppointmentMoveNotifier(db, email, Configuration(), NullLogger<AppointmentMoveNotifier>.Instance, desk));

    private static async Task<(int AgentId, int ClientId, int KindId)> SeedAsync(TestDatabase testDb, string name, bool google = false)
    {
        var agentId = await Lock583.SeedAgentAsync(testDb, name, $"{name}@example.test");
        await using var db = testDb.CreateContext();
        var client = new Client { AgentUserId = agentId, FirstName = "Ann", LastName = "Client", Email = $"{name}.client@example.test", Phone = "416-555-0100" };
        var kind = new MeetingType { AgentUserId = agentId, Name = "Review", Minutes = 60, Place = "By phone" };
        db.AddRange(client, kind, new BookingSettings { AgentUserId = agentId, IsOn = true, PublicKey = BookingDesk.NewPublicKey() });
        if (google)
        {
            var tokens = Protection.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1");
            db.Add(new GoogleCalendarConnection
            {
                AgentUserId = agentId, GoogleAccountEmail = $"{name}@example.test", EncryptedAccessToken = tokens.Protect("access"), EncryptedRefreshToken = tokens.Protect("refresh"),
                AccessTokenExpiresAt = DateTime.UtcNow.AddHours(1), SyncToken = "sync-0", LocalTimesResyncedAt = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync();
        return (agentId, client.Id, kind.Id);
    }

    private sealed class StubGoogle : IGoogleCalendarService
    {
        public List<GoogleBusyTime> Busy { get; } = new();
        public List<GoogleCalendarEventData> Listed { get; } = new();
        public List<(DateTime Start, DateTime? End)> Created { get; } = new();
        public List<string> Deleted { get; } = new();
        public bool Fails { get; set; }

        public Task<IReadOnlyList<GoogleBusyTime>> ListBusyAsync(string accessToken, string calendarId, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken) =>
            Fails ? throw new System.Net.Http.HttpRequestException("503") : Task.FromResult<IReadOnlyList<GoogleBusyTime>>(Busy.ToList());
        public Task<GoogleEventListResult> ListEventsAsync(string accessToken, string calendarId, string? syncToken) =>
            Task.FromResult(new GoogleEventListResult(Listed.ToList(), "next", false));
        public Task<string> CreateEventAsync(string accessToken, string calendarId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone)
        {
            Created.Add((localStart, localEnd));
            var id = $"new-{Created.Count}";
            return WhileCreating == null ? Task.FromResult(id) : After(id);
        }
        public Func<Task>? WhileCreating { get; set; }
        private async Task<string> After(string id)
        {
            var during = WhileCreating!;
            WhileCreating = null;
            await during();
            return id;
        }
        public Task DeleteEventAsync(string accessToken, string calendarId, string googleEventId)
        {
            Deleted.Add(googleEventId);
            return Task.CompletedTask;
        }
        public string BuildAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri) => throw new NotSupportedException();
        public Task<(string AccessToken, DateTime ExpiresAt)> RefreshAccessTokenAsync(string refreshToken) => Task.FromResult(("fresh", DateTime.UtcNow.AddHours(1)));
        public Task UpdateEventAsync(string accessToken, string calendarId, string googleEventId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => Task.CompletedTask;
        public Task RevokeTokenAsync(string token) => Task.CompletedTask;
    }

    private sealed class Plan : IPRO.Business.Interfaces.IPackageEntitlementService
    {
        private readonly bool _portal;
        public Plan(bool portal) => _portal = portal;
        private bool Has(string code) => _portal || code != PackageFeatureCodes.ClientPortal;
        public Task<IPRO.Business.Interfaces.PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new IPRO.Business.Interfaces.PackageFeatureAccess { FeatureCode = featureCode, IsIncluded = Has(featureCode) });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(Has(featureCode));
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) => Task.FromResult(agentIds.Distinct().ToDictionary(a => a, _ => Has(featureCode)));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }
}
