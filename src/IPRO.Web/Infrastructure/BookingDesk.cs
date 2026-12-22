using System.Globalization;
using System.Security.Cryptography;
using Hangfire;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Utility;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 658 (decision 71): everything that happens to a booked meeting, in one place for the website visitor, the client in
// the portal, the adviser, and the Google sync.
//
// Two people must never get the same time. The free times are worked out twice: for the page, and again for the press,
// with Google asked at that moment (never a remembered answer) and iPro's own bookings read behind a lock on the
// adviser's calendar. When Google cannot be asked, or the lock does not come, nothing is booked.
public sealed class BookingDesk
{
    public const string TimeTaken = "That time has just been taken. Please pick another one.";
    // 779-13: with "notice: 0 hours" a time picked minutes ahead could be confirmed after it had begun.
    public const string Started = "This time has already started. Please pick another one.";
    public const string CannotCheck = "We can't check the calendar right now, so nothing was booked. Please try again in a few minutes.";
    public const string TooLate = "This meeting is less than 24 hours away, so it can't be changed here. Please call or email instead.";
    public const string AlreadyHolding = "You already have a time waiting for you to confirm. Please check your email for the link.";
    public const string NotNow = "Booking is not available right now. Please call or email instead.";
    // 779-01: named, so the public form can count this attempt against the visitor (it used one of the adviser's emails).
    public const string NotSent = "We could not send an email to that address, so nothing was booked. Please check the address and try again.";
    // 779-05: the person's own moves of one meeting in a day. Each one emails the adviser and the person.
    public const int MovesByPersonADay = 3;
    public const string MovedTooOften = "This meeting has been moved several times today, so it can't be moved here again. Please call or email instead.";
    public static string MovePurpose(int bookingId) => "booking-move-b" + bookingId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static readonly TimeSpan ChangeUntil = TimeSpan.FromHours(24);
    public static readonly TimeSpan GoogleLimit = TimeSpan.FromSeconds(10);
    public const string AlreadyOver = "This meeting has already taken place.";
    public const string NotMoved = "We can't check the calendar right now, so nothing was changed. Please try again in a few minutes.";
    public const string AlreadyCancelled = "This meeting is cancelled.";
    public const string NoEntry = "This meeting is no longer on your calendar, so it can't be moved. Please cancel it and book a new time.";
    public const int HeldAtOnce = 20;              // visitors' unconfirmed times, for one adviser
    private const int DefaultFollowUpMinutes = 60;  // a timed follow-up that is not a booking, as Google shows it
    private const string CalendarLock = PublicContactLock.BookingCalendar;

    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly IGoogleCalendarService _google;
    private readonly IDataProtector _googleTokens;
    private readonly IDataProtector _links;
    private readonly ILogger<BookingDesk> _logger;
    private readonly IBackgroundJobClient? _jobs;

    public BookingDesk(IPRODbContext db, IPackageEntitlementService entitlements, IEmailService email, IConfiguration configuration,
        IGoogleCalendarService google, IDataProtectionProvider protection, ILogger<BookingDesk> logger, IBackgroundJobClient? jobs = null)
    {
        _db = db;
        _entitlements = entitlements;
        _email = email;
        _configuration = configuration;
        _google = google;
        _googleTokens = protection.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1");
        _links = protection.CreateProtector("IPRO.Web.Booking.Link.v1");
        _logger = logger;
        _jobs = jobs;
    }

    public sealed record Page(AgentUser Adviser, BookingSettings Settings, IReadOnlyList<MeetingType> Kinds);

    public sealed record Person(int? ClientId, string FirstName, string LastName, string Email, string Phone);

    // Problem is for the person's screen; null when it worked.
    public sealed record Outcome(Booking? Booking, string? Problem, bool EmailSent = false);

    // ---- who can be booked -------------------------------------------------------------------------------

    public async Task<Page?> OpenAsync(string? publicKey)
    {
        var key = publicKey?.Trim() ?? string.Empty;
        if (key.Length is < 16 or > 40) return null;
        var agentId = await _db.BookingSettings.AsNoTracking().Where(s => s.PublicKey == key).Select(s => (int?)s.AgentUserId).FirstOrDefaultAsync();
        return agentId is { } id ? await OpenAsync(id) : null;
    }

    // Null when nobody can book this adviser now: switched off, no kind of meeting, a closed account, or a plan
    // without the client portal (Platinum and Broker have it).
    public async Task<Page?> OpenAsync(int agentId)
    {
        var settings = await _db.BookingSettings.AsNoTracking().FirstOrDefaultAsync(s => s.AgentUserId == agentId);
        if (settings is not { IsOn: true }) return null;
        var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId && a.IsActive);
        if (adviser == null || !await _entitlements.HasAccessAsync(agentId, PackageFeatureCodes.ClientPortal)) return null;
        var kinds = await _db.MeetingTypes.AsNoTracking().Where(t => t.AgentUserId == agentId).OrderBy(t => t.SortOrder).ThenBy(t => t.Id).ToListAsync();
        return kinds.Count == 0 ? null : new Page(adviser, settings, kinds);
    }

    // 773: the adviser's own page, to move a meeting already booked. It opens when booking is switched off too, and their
    // own hours, days off and gaps count, but not the notice and the most a day they ask of other people. Null when they
    // never set booking up.
    public async Task<Page?> ForAdviserAsync(int agentId)
    {
        var settings = await _db.BookingSettings.AsNoTracking().FirstOrDefaultAsync(s => s.AgentUserId == agentId);
        var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId);
        if (settings == null || adviser == null) return null;
        settings.NoticeHours = 0;      // not tracked, so never saved
        settings.MaxPerDay = null;
        return new Page(adviser, settings, Array.Empty<MeetingType>());
    }

    // ---- what is free ------------------------------------------------------------------------------------

    // Every free start from today to the last day offered; null when Google could not be asked.
    public async Task<IReadOnlyList<DateTime>?> TimesAsync(Page page, int minutes, DateTime nowUtc, Booking? moving = null)
    {
        var (first, last) = Range(page, nowUtc);
        if (await GoogleBusyAsync(page, first, last, moving) is not { } google) return null;
        return await FreeAsync(page, minutes, first, last, google, nowUtc, moving);
    }

    private static (DateTime First, DateTime Last) Range(Page page, DateTime nowUtc)
    {
        var today = AgentLocalTime.FromUtc(nowUtc, page.Adviser.TimeZone).Date;
        return (today, today.AddDays(Math.Max(0, page.Settings.DaysAhead)));
    }

    private async Task<IReadOnlyList<DateTime>> FreeAsync(Page page, int minutes, DateTime first, DateTime last, IReadOnlyList<BusyTime> google, DateTime nowUtc, Booking? moving, DateTime? pickedAt = null)
    {
        var busy = new List<BusyTime>(google);
        var meetings = new List<DateTime>();
        var agentId = page.Adviser.Id;
        var from = first.AddDays(-1);
        var to = last.AddDays(2);

        var followUps = await _db.ClientFollowUps.AsNoTracking()
            .Where(f => f.Client.AgentUserId == agentId && !f.IsCompleted && f.DueAt >= from && f.DueAt < to)
            .Select(f => new { f.Id, f.DueAt }).ToListAsync();
        var bookings = await _db.Bookings.AsNoTracking()
            .Where(b => b.AgentUserId == agentId && (b.Status == BookingStatus.Booked || (b.Status == BookingStatus.Held && b.HeldUntil > nowUtc))
                && b.StartsAt >= from && b.StartsAt < to)
            .Select(b => new { b.Id, b.ClientFollowUpId, b.StartsAt, b.Minutes }).ToListAsync();
        var lengths = bookings.Where(b => b.ClientFollowUpId != null).GroupBy(b => b.ClientFollowUpId!.Value).ToDictionary(g => g.Key, g => g.First().Minutes);

        foreach (var followUp in followUps)
        {
            if (followUp.Id == moving?.ClientFollowUpId) continue;
            var booked = lengths.TryGetValue(followUp.Id, out var length);
            if (GoogleCalendarService.IsDateOnly(followUp.DueAt))
            {
                // A date with no time is a task for the day, not an hour of it. A booked meeting the adviser made
                // all-day in Google is the whole day.
                if (booked) busy.Add(new BusyTime(followUp.DueAt, followUp.DueAt.AddDays(1)));
                continue;
            }
            busy.Add(new BusyTime(followUp.DueAt, followUp.DueAt.AddMinutes(booked ? length : DefaultFollowUpMinutes)));
            if (booked) meetings.Add(followUp.DueAt);
        }
        // Held times, and meetings whose calendar entry is marked done or gone: still taken.
        var open = followUps.Select(f => f.Id).ToHashSet();
        foreach (var booking in bookings.Where(b => b.Id != moving?.Id && (b.ClientFollowUpId == null || !open.Contains(b.ClientFollowUpId.Value))))
        {
            busy.Add(new BusyTime(booking.StartsAt, booking.StartsAt.AddMinutes(booking.Minutes)));
            meetings.Add(booking.StartsAt);
        }
        // `pickedAt`: a visitor's time was picked with enough notice; the minutes they take to confirm do not count against it.
        return BookingTimes.Free(page.Settings, minutes, first, last, busy, meetings, page.Adviser.TimeZone, pickedAt ?? nowUtc);
    }

    // The adviser's Google calendar, asked now. Empty when none is connected; null when one is and it did not answer.
    private async Task<IReadOnlyList<BusyTime>?> GoogleBusyAsync(Page page, DateTime first, DateTime last, Booking? moving)
    {
        var connection = await _db.GoogleCalendarConnections.AsNoTracking().FirstOrDefaultAsync(c => c.AgentUserId == page.Adviser.Id && c.IsActive);
        if (connection == null) return Array.Empty<BusyTime>();
        try
        {
            using var limit = new CancellationTokenSource(GoogleLimit);
            string token;
            if (connection.AccessTokenExpiresAt > DateTime.UtcNow.AddMinutes(5)) token = _googleTokens.Unprotect(connection.EncryptedAccessToken);
            else
            {
                (token, var expires) = await _google.RefreshAccessTokenAsync(_googleTokens.Unprotect(connection.EncryptedRefreshToken)).WaitAsync(limit.Token);
                var kept = _googleTokens.Protect(token);
                // Only over the connection it was made for: the adviser may have connected another account meanwhile.
                await _db.GoogleCalendarConnections.Where(c => c.Id == connection.Id && c.EncryptedRefreshToken == connection.EncryptedRefreshToken)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.EncryptedAccessToken, kept).SetProperty(c => c.AccessTokenExpiresAt, expires));
            }
            string? own = moving?.ClientFollowUpId is { } id
                ? await _db.ClientFollowUps.AsNoTracking().Where(f => f.Id == id).Select(f => f.GoogleEventId).FirstOrDefaultAsync() : null;
            var zone = page.Adviser.TimeZone;
            var events = await _google.ListBusyAsync(token, connection.GoogleCalendarId, AgentLocalTime.ToUtc(first, zone).AddDays(-1), AgentLocalTime.ToUtc(last.AddDays(1), zone).AddDays(1), limit.Token);
            var (dayFrom, dayTo) = (first.AddDays(-1), last.AddDays(2));
            var tasks = (await _db.ClientFollowUps.AsNoTracking()
                .Where(f => f.Client.AgentUserId == page.Adviser.Id && f.GoogleEventId != null && f.DueAt >= dayFrom && f.DueAt < dayTo)
                .Select(f => new { f.GoogleEventId, f.DueAt, Booked = _db.Bookings.Any(b => b.ClientFollowUpId == f.Id && b.Status == BookingStatus.Booked) }).ToListAsync())
                .Where(f => !f.Booked && GoogleCalendarService.IsDateOnly(f.DueAt)).Select(f => f.GoogleEventId).ToHashSet();
            return events.Where(e => (own == null || e.GoogleEventId != own) && !(e.IsAllDay && tasks.Contains(e.GoogleEventId)))
                .Select(e => e.IsAllDay ? new BusyTime(e.Start.Date, e.End.Date) : new BusyTime(AgentLocalTime.FromUtc(e.Start, zone), AgentLocalTime.FromUtc(e.End, zone)))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("The Google calendar of adviser {AgentId} could not be asked for booking times: {Reason}", page.Adviser.Id, GoogleCalendarSyncJob.ShortError(ex));
            return null;
        }
    }

    // ---- booking -----------------------------------------------------------------------------------------

    // A client is booked at once. A visitor's time is held while they confirm their address from the email.
    public async Task<Outcome> BookAsync(Page page, int kindId, DateTime startsAt, Person person, string? note, DateTime nowUtc)
    {
        if (page.Kinds.FirstOrDefault(k => k.Id == kindId) is not { } kind) return new(null, TimeTaken);
        var (first, last) = Range(page, nowUtc);
        if (await GoogleBusyAsync(page, first, last, null) is not { } google) return new(null, CannotCheck);

        var words = note?.Trim() ?? string.Empty;
        var booking = new Booking
        {
            AgentUserId = page.Adviser.Id, ClientId = person.ClientId, MeetingName = kind.Name, Place = kind.Place, Minutes = kind.Minutes,
            StartsAt = startsAt, FirstName = Fit(person.FirstName, 80), LastName = Fit(person.LastName, 80), Email = Fit(person.Email, 200), Phone = Fit(person.Phone, 40),
            Note = Fit(words, Booking.MaxNote), CreatedAt = nowUtc,
            Status = BookingStatus.Held, HeldUntil = nowUtc + Booking.HeldFor, LinkKey = NewPublicKey()
        };
        await using (var calendar = await PublicContactLock.AcquireAsync(_db, page.Adviser.Id, CalendarLock, _logger, waitSeconds: 10))
        {
            if (!calendar.Held) return new(null, CannotCheck);
            if (person.ClientId == null)
            {
                var held = await _db.Bookings.AsNoTracking().Where(b => b.AgentUserId == page.Adviser.Id && b.Status == BookingStatus.Held && b.HeldUntil > nowUtc)
                    .Select(b => b.Email).ToListAsync();
                var mailbox = CanonicalEmail.Canonical(person.Email);
                if (held.Any(h => CanonicalEmail.Canonical(h) == mailbox)) return new(null, AlreadyHolding);
                if (held.Count >= HeldAtOnce) return new(null, NotNow);
            }
            if (!(await FreeAsync(page, kind.Minutes, first, last, google, nowUtc, null)).Contains(startsAt)) return new(null, TimeTaken);
            // 779-01: the hour's allowance is taken only now, for a time that is free. Taken before this check, 30 posts
            // naming a time nobody offers used it up without one email, and the page was closed to everyone for an hour.
            if (person.ClientId == null && !await AdviserSendAllowances.TryTakeHourlyAsync(_db, page.Adviser.Id, AdviserSendAllowances.BookingConfirmation, AdviserSendAllowances.BookingConfirmationsAnHour, nowUtc))
                return new(null, NotNow);
            _db.Bookings.Add(booking);
            if (person.ClientId is { } clientId) await PutOnCalendarAsync(booking, clientId, nowUtc);
            else await _db.SaveChangesAsync();
        }
        if (booking.Status == BookingStatus.Held)
        {
            var sent = await BookingEmails.ConfirmAsync(_db, _email, _configuration, page.Adviser, booking, Link(booking));
            if (!sent.Success)
            {
                await _db.Bookings.Where(b => b.Id == booking.Id).ExecuteDeleteAsync();
                _logger.LogWarning("The confirmation email for held booking {BookingId} was not sent: {Message}", booking.Id, sent.DetailOrMessage);
                return new(null, NotSent);
            }
            return new(booking, null, true);
        }
        return new(booking, null, await AfterBookedAsync(page.Adviser, booking));
    }

    // The visitor pressed the button their email led to. Late, the time may have gone to somebody else.
    public async Task<Outcome> ConfirmAsync(Booking booking, DateTime nowUtc)
    {
        if (booking.Status == BookingStatus.Booked) return new(booking, null, true);
        if (booking.Status != BookingStatus.Held) return new(null, "This booking was cancelled. Please pick a time again.");
        if (await OpenAsync(booking.AgentUserId) is not { } page) return new(null, NotNow);
        var (first, last) = Range(page, nowUtc);
        if (await GoogleBusyAsync(page, first, last, booking) is not { } google) return new(null, CannotCheck);

        await using (var calendar = await PublicContactLock.AcquireAsync(_db, page.Adviser.Id, CalendarLock, _logger, waitSeconds: 10))
        {
            if (!calendar.Held) return new(null, CannotCheck);
            await _db.Entry(booking).ReloadAsync();   // two presses of the button: the second finds it booked
            if (booking.Status == BookingStatus.Booked) return new(booking, null, true);
            if (booking.Status != BookingStatus.Held) return new(null, TimeTaken);
            if (IsOver(booking, page.Adviser.TimeZone, nowUtc)) return new(null, Started);   // 779-13
            DateTime? pickedAt = booking.HeldUntil > nowUtc ? booking.CreatedAt : null;
            if (!(await FreeAsync(page, booking.Minutes, first, last, google, nowUtc, booking, pickedAt)).Contains(booking.StartsAt)) return new(null, TimeTaken);
            if (await ContactAsync(booking, nowUtc) is not { } clientId) return new(null, NotNow);
            await PutOnCalendarAsync(booking, clientId, nowUtc);
        }
        return new(booking, null, await AfterBookedAsync(page.Adviser, booking));
    }

    // Why this meeting cannot be moved now; null when it can. The 24 hours are for the person, not for the adviser (773).
    public static string? WhyNotMove(Booking booking, AgentUser adviser, bool byPerson, DateTime nowUtc)
    {
        if (byPerson) return CanChange(booking, adviser, nowUtc) ? null : TooLate;
        if (booking.Status != BookingStatus.Booked) return AlreadyCancelled;
        return IsOver(booking, adviser.TimeZone, nowUtc) ? AlreadyOver : null;
    }

    // `byPerson`: as in CancelAsync. The one who did not move it is told; the person always gets the new time in writing.
    public async Task<Outcome> MoveAsync(Booking booking, DateTime startsAt, DateTime nowUtc, bool byPerson = true)
    {
        if (await (byPerson ? OpenAsync(booking.AgentUserId) : ForAdviserAsync(booking.AgentUserId)) is not { } page) return new(null, NotNow);
        if (WhyNotMove(booking, page.Adviser, byPerson, nowUtc) is { } refused) return new(null, refused);
        var (first, last) = Range(page, nowUtc);
        if (await GoogleBusyAsync(page, first, last, booking) is not { } google) return new(null, NotMoved);

        DateTime from;
        string? oldEvent;
        await using (var calendar = await PublicContactLock.AcquireAsync(_db, page.Adviser.Id, CalendarLock, _logger, waitSeconds: 10))
        {
            if (!calendar.Held) return new(null, NotMoved);
            await _db.Entry(booking).ReloadAsync();
            if (booking.Status == BookingStatus.Booked && booking.StartsAt == startsAt) return new(booking, null, true);   // pressed twice
            if (WhyNotMove(booking, page.Adviser, byPerson, nowUtc) is { } refusedNow) return new(null, refusedNow);
            if (!(await FreeAsync(page, booking.Minutes, first, last, google, nowUtc, booking)).Contains(startsAt)) return new(null, TimeTaken);
            var followUp = await _db.ClientFollowUps.FirstOrDefaultAsync(f => f.Id == booking.ClientFollowUpId);
            if (followUp == null) return new(null, byPerson ? NotNow : NoEntry);
            // 779-05: one link holder moving a meeting back and forth used up the adviser's hour of booking notices.
            if (byPerson && !await AdviserSendAllowances.TryTakeAsync(_db, page.Adviser.Id, MovePurpose(booking.Id), TimeSpan.Zero, MovesByPersonADay, TimeSpan.FromDays(1), nowUtc))
                return new(null, MovedTooOften);
            (from, oldEvent) = (booking.StartsAt, followUp.GoogleEventId);
            booking.StartsAt = startsAt;
            booking.ReminderSentAt = RemindedByMove(startsAt, page.Adviser, nowUtc);
            followUp.DueAt = startsAt;
            followUp.IsCompleted = false;       // marked done early: it is still to come, and only an open one goes to Google
            followUp.CompletedAt = null;
            followUp.GoogleEventId = null;      // the sync writes a new event at the new time; the old one goes below
            followUp.GoogleUnlinkedAt = null;
            await _db.SaveChangesAsync();
        }
        await RemoveFromGoogleAsync(booking.AgentUserId, oldEvent);
        SyncSoon(booking.AgentUserId);
        if (byPerson) await BookingNotices.TellAdviserAsync(_db, _email, _configuration, page.Adviser, booking, BookingNotices.News.Moved, from, _logger);
        var result = await BookingEmails.MovedAsync(_db, _email, _configuration, page.Adviser, booking, from, Link(booking));
        return new(booking, null, result.Success);
    }

    // `byPerson`: the client or visitor cancelled, so the adviser is told; otherwise the adviser did, so they are.
    public async Task<Outcome> CancelAsync(Booking booking, bool byPerson, DateTime nowUtc)
    {
        var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == booking.AgentUserId);
        if (adviser == null) return new(null, NotNow);
        bool wasBooked;
        string? oldEvent = null;
        await using (var calendar = await PublicContactLock.AcquireAsync(_db, booking.AgentUserId, CalendarLock, _logger, waitSeconds: 10))
        {
            if (!calendar.Held) return new(null, "That did not work just now, so nothing was changed. Please try again.");
            await _db.Entry(booking).ReloadAsync();
            if (booking.Status == BookingStatus.Cancelled) return new(booking, null, true);
            wasBooked = booking.Status == BookingStatus.Booked;
            if (wasBooked && IsOver(booking, adviser.TimeZone, nowUtc)) return new(null, AlreadyOver);
            if (wasBooked && byPerson && !CanChange(booking, adviser, nowUtc)) return new(null, TooLate);
            // The booking and its calendar entry go together. By statements, not tracked rows: the Google sync shares
            // this context, and what it has tracked is not to be saved here.
            await using var transaction = await _db.Database.BeginTransactionAsync();
            if (booking.ClientFollowUpId is { } id)
            {
                oldEvent = await _db.ClientFollowUps.AsNoTracking().Where(f => f.Id == id).Select(f => f.GoogleEventId).FirstOrDefaultAsync();
                await _db.ClientFollowUps.Where(f => f.Id == id).ExecuteDeleteAsync();
            }
            await _db.Bookings.Where(b => b.Id == booking.Id).ExecuteUpdateAsync(s => s
                .SetProperty(b => b.Status, BookingStatus.Cancelled).SetProperty(b => b.CancelledAt, (DateTime?)nowUtc).SetProperty(b => b.ClientFollowUpId, (int?)null));
            await transaction.CommitAsync();
            await _db.Entry(booking).ReloadAsync();
        }
        await RemoveFromGoogleAsync(booking.AgentUserId, oldEvent);
        if (!wasBooked) return new(booking, null);
        if (byPerson) await BookingNotices.TellAdviserAsync(_db, _email, _configuration, adviser, booking, BookingNotices.News.Cancelled, null, _logger);
        // 773: the adviser cancelled, so the person is shown where to pick another time, if they can book now.
        var bookAgain = byPerson ? null : (await OpenAsync(booking.AgentUserId))?.Settings.PublicKey;
        var result = await BookingEmails.CancelledAsync(_db, _email, _configuration, adviser, booking, byPerson, bookAgain);
        return new(booking, null, result.Success);
    }

    // A move is told by email at once. When the day-before reminder would follow within hours, that email is the reminder,
    // as a booking's is (BookingReminderJob.JustBooked): the reminder counts as sent.
    private static DateTime? RemindedByMove(DateTime startsAt, AgentUser? adviser, DateTime nowUtc) =>
        AgentLocalTime.ToUtc(startsAt, adviser?.TimeZone) - nowUtc < BookingReminderJob.Before + BookingReminderJob.JustBooked ? nowUtc : null;

    // The adviser moved the meeting in Google; the sync has saved the new time on the follow-up. Nothing when it has been
    // moved again since (here, by either of them): the sync works from a list it read a little earlier.
    public async Task<bool> MovedInGoogleAsync(int followUpId, DateTime movedFrom, DateTime movedTo, DateTime nowUtc)
    {
        var booking = await _db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.ClientFollowUpId == followUpId && b.Status == BookingStatus.Booked);
        if (booking == null) return false;
        var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == booking.AgentUserId);
        var reminded = RemindedByMove(movedTo, adviser, nowUtc);
        var claimed = await _db.Bookings.Where(b => b.Id == booking.Id && b.Status == BookingStatus.Booked && b.StartsAt != movedTo
                && _db.ClientFollowUps.Any(f => f.Id == followUpId && f.DueAt == movedTo))
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.StartsAt, movedTo).SetProperty(b => b.ReminderSentAt, reminded));
        if (claimed != 1) return true;
        booking.StartsAt = movedTo;
        if (adviser != null && movedTo >= AgentLocalTime.FromUtc(nowUtc, adviser.TimeZone))
            await BookingEmails.MovedAsync(_db, _email, _configuration, adviser, booking, movedFrom, Link(booking));
        return true;
    }

    public static bool IsOver(Booking booking, string? timeZone, DateTime nowUtc) => AgentLocalTime.ToUtc(booking.StartsAt, timeZone) <= nowUtc;

    public static bool CanChange(Booking booking, AgentUser adviser, DateTime nowUtc) =>
        booking.Status == BookingStatus.Booked && AgentLocalTime.ToUtc(booking.StartsAt, adviser.TimeZone) - nowUtc >= ChangeUntil;

    // ---- the link in the emails --------------------------------------------------------------------------

    // Sealed, not stored: it names the booking and only iPro can make or read one.
    public string Link(Booking booking) => _links.Protect(booking.LinkKey);

    public async Task<Booking?> FromLinkAsync(string? link)
    {
        if (string.IsNullOrWhiteSpace(link) || link.Length > 600) return null;
        string key;
        try
        {
            key = _links.Unprotect(link);
        }
        catch (CryptographicException)
        {
            return null;
        }
        return key.Length == 0 ? null : await _db.Bookings.FirstOrDefaultAsync(b => b.LinkKey == key);
    }

    public static string NewPublicKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

    // ---- the pieces --------------------------------------------------------------------------------------

    private static string Fit(string? text, int most) => text == null ? string.Empty : text.Length <= most ? text : text[..most];

    // Booked, with its calendar entry: both or neither.
    private async Task PutOnCalendarAsync(Booking booking, int clientId, DateTime nowUtc)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        booking.ClientId = clientId;
        booking.Status = BookingStatus.Booked;
        booking.HeldUntil = null;
        booking.BookedAt = nowUtc;
        var followUp = new ClientFollowUp
        {
            ClientId = clientId,
            Title = ClientLifeEventReminderJob.FollowUpTitle($"{booking.MeetingName}: {booking.FirstName} {booking.LastName}".Trim()),
            Notes = booking.Note,
            DueAt = booking.StartsAt,
            CreatedAt = nowUtc
        };
        _db.ClientFollowUps.Add(followUp);
        await _db.SaveChangesAsync();
        booking.ClientFollowUpId = followUp.Id;
        await _db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private async Task<bool> AfterBookedAsync(AgentUser adviser, Booking booking)
    {
        SyncSoon(booking.AgentUserId);
        await BookingNotices.TellAdviserAsync(_db, _email, _configuration, adviser, booking, BookingNotices.News.Booked, null, _logger);
        var result = await BookingEmails.BookedAsync(_db, _email, _configuration, adviser, booking, Link(booking));
        if (!result.Success) _logger.LogWarning("The email about booking {BookingId} was not sent: {Message}", booking.Id, result.DetailOrMessage);
        return result.Success;
    }

    // The contact a visitor's booking belongs to: the one with their address, or a new one. What they typed changes
    // nothing on a contact that is already there (683, W07-29). Null when the plan has no room for another contact.
    private async Task<int?> ContactAsync(Booking booking, DateTime nowUtc)
    {
        await using var contactLock = await PublicContactLock.AcquireAsync(_db, booking.AgentUserId, CanonicalEmail.Canonical(booking.Email), _logger);
        var client = await _db.Clients.AsNoTracking().FirstOrDefaultAsync(c => c.AgentUserId == booking.AgentUserId && c.Email == booking.Email);
        if (client != null) return client.Id;
        var mailbox = CanonicalEmail.Canonical(booking.Email);
        if (mailbox.EndsWith("@gmail.com", StringComparison.Ordinal))
        {
            var known = await _db.Clients.AsNoTracking()
                .Where(c => c.AgentUserId == booking.AgentUserId && (c.Email.EndsWith("@gmail.com") || c.Email.EndsWith("@googlemail.com")))
                .Select(c => new { c.Id, c.Email }).ToListAsync();
            if (known.FirstOrDefault(c => CanonicalEmail.Canonical(c.Email) == mailbox) is { } same) return same.Id;
        }
        var access = await _entitlements.GetAccessAsync(booking.AgentUserId, PackageFeatureCodes.Contacts);
        var count = await _db.Clients.CountAsync(c => c.AgentUserId == booking.AgentUserId);
        if (!access.IsIncluded || (access.LimitValue is { } most && most >= 0 && count >= most)) return null;

        client = new Client
        {
            AgentUserId = booking.AgentUserId, FirstName = booking.FirstName, LastName = booking.LastName, Email = booking.Email, Phone = booking.Phone,
            IsNewsletterSubscribed = false, Notes = "Created from a meeting booked online.", CreatedAt = nowUtc, UpdatedAt = nowUtc
        };
        await ContactOptOuts.ApplyKeptAsync(_db, client);   // an earlier opt-out outlives the contact (624)
        _db.Clients.Add(client);
        await _db.SaveChangesAsync();
        return client.Id;
    }

    private async Task RemoveFromGoogleAsync(int agentId, string? googleEventId)
    {
        if (string.IsNullOrWhiteSpace(googleEventId)) return;
        var failure = await GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync(_db, _google, _googleTokens, agentId, googleEventId);
        if (failure != null)
            _logger.LogWarning("The Google event of a moved or cancelled booking (adviser {AgentId}) could not be deleted now; it will be tried again: {Reason}", agentId, GoogleCalendarSyncJob.ShortError(failure));
    }

    // The quarter-hour run would do it too; this only makes it sooner.
    private void SyncSoon(int agentId)
    {
        try { _jobs?.Enqueue<GoogleCalendarSyncJob>(job => job.SyncNowAsync(agentId)); }
        catch (Exception ex) { _logger.LogWarning(ex, "The Google sync after a booking (adviser {AgentId}) could not be queued; the next run does it", agentId); }
    }
}
