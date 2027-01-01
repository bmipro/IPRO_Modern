using System.Globalization;
using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

// 658: the adviser's side of online booking: when they take meetings, which kinds, and the address to share.
[Authorize]
public class BookingController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IConfiguration _configuration;
    private readonly BookingDesk _desk;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public BookingController(IPRODbContext db, IPackageEntitlementService entitlements, IConfiguration configuration, BookingDesk desk)
    {
        _db = db;
        _entitlements = entitlements;
        _configuration = configuration;
        _desk = desk;
    }

    // What the form posts. Two stretches a day, as "09:00"; an empty pair is no stretch.
    public sealed class SettingsForm
    {
        public bool IsOn { get; set; }
        public List<DayRow> Days { get; set; } = new();
        public string? DaysOff { get; set; }
        public int NoticeHours { get; set; } = 24;
        public int DaysAhead { get; set; } = 60;
        public int GapMinutes { get; set; } = 15;
        public int? MaxPerDay { get; set; }
    }

    public sealed class DayRow
    {
        public int Day { get; set; }
        public string? From1 { get; set; }
        public string? To1 { get; set; }
        public string? From2 { get; set; }
        public string? To2 { get; set; }
    }

    public sealed class KindForm
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public int Minutes { get; set; } = 30;
        public string? Place { get; set; }
    }

    public sealed record ScreenModel(SettingsForm Form, IReadOnlyList<MeetingType> Kinds, IReadOnlyList<Booking> Upcoming,
        string? Address, bool GoogleConnected, string TimeZone);

    private async Task<IActionResult?> GateAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }

    // 794 (audit 779-24). A plan that no longer has the client portal has no online booking either: nobody can book,
    // and the set-up is closed. But the meetings already booked are still meetings: their reminders go on
    // (BookingReminderJob), and the adviser could neither cancel nor move them here, because every action was sent to
    // Billing. Now the booked meetings are listed with Cancel and Move, and nothing else. With none booked the screen
    // goes to Billing as before.
    public sealed record BookedOnlyModel(IReadOnlyList<Booking> Upcoming, string WhyClosed);

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal);
        if (!access.IsIncluded)
        {
            var booked = await UpcomingAsync();
            if (booked.Count == 0)
            {
                TempData["Error"] = access.UpgradeMessage;
                return RedirectToAction("Index", "Billing");
            }
            return View("BookedOnly", new BookedOnlyModel(booked, access.UpgradeMessage));
        }
        var settings = await _db.BookingSettings.AsNoTracking().FirstOrDefaultAsync(s => s.AgentUserId == AgentId);
        return View(await ScreenAsync(FormOf(settings ?? new BookingSettings()), settings));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(SettingsForm form)
    {
        if (await GateAsync() is { } gate) return gate;
        var settings = await _db.BookingSettings.FirstOrDefaultAsync(s => s.AgentUserId == AgentId);
        var week = new Dictionary<DayOfWeek, IReadOnlyList<OpenStretch>>();
        foreach (var row in form.Days.Where(d => d.Day is >= 0 and <= 6))
        {
            var stretches = new List<OpenStretch>();
            foreach (var (from, to) in new[] { (row.From1, row.To1), (row.From2, row.To2) })
            {
                if (string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(to)) continue;
                if (BookingHours.Clock(from) is { } start && BookingHours.Clock(to) is { } end && start < end) stretches.Add(new OpenStretch(start, end));
                else ModelState.AddModelError("", $"{(DayOfWeek)row.Day}: give both a start and an end time, with the end after the start.");
            }
            if (stretches.Count > 0) week[(DayOfWeek)row.Day] = stretches;
        }
        var daysOff = new List<string>();
        // 779-02: the box is read only when it could hold a list this long, and the reading stops once the list is too
        // long. The 200 dates were counted after every line had been written out: a box of thousands of long stretches
        // built tens of millions of dates in memory before it was refused.
        var typed = form.DaysOff ?? string.Empty;
        if (typed.Length > MaxDaysOffText)
        {
            ModelState.AddModelError("", $"Days off: {BookingSettings.MaxDaysOff} dates at most.");
            typed = string.Empty;
        }
        foreach (var line in typed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (daysOff.Count > BookingSettings.MaxDaysOff) break;
            // 778: a stretch on one line ("2026-12-24 to 2027-01-02") is saved as its days, one a line as before.
            if (DaysOffOn(line) is { } days) daysOff.AddRange(days);
            else ModelState.AddModelError("", $"Days off: \"{(line.Length > 30 ? line[..30] : line)}\" is not a date. Write one like 2026-12-25, or a stretch like 2026-12-24 to 2027-01-02.");
        }
        if (daysOff.Count > BookingSettings.MaxDaysOff) ModelState.AddModelError("", $"Days off: {BookingSettings.MaxDaysOff} dates at most.");
        if (form.NoticeHours is < 0 or > 336) ModelState.AddModelError("", "Notice: between 0 and 336 hours (14 days).");
        if (form.DaysAhead is < 1 or > 180) ModelState.AddModelError("", "How far ahead: between 1 and 180 days.");
        if (form.GapMinutes is < 0 or > 120) ModelState.AddModelError("", "Time between meetings: between 0 and 120 minutes.");
        if (form.MaxPerDay is < 1 or > 50) ModelState.AddModelError("", "Most meetings a day: between 1 and 50, or empty for no limit.");
        if (form.IsOn && week.Count == 0) ModelState.AddModelError("", "Add your hours for at least one day before you turn booking on.");
        if (form.IsOn && !await _db.MeetingTypes.AnyAsync(t => t.AgentUserId == AgentId)) ModelState.AddModelError("", "Add at least one kind of meeting before you turn booking on.");
        if (!ModelState.IsValid) return View("Index", await ScreenAsync(form, settings));

        if (settings == null) _db.BookingSettings.Add(settings = new BookingSettings { AgentUserId = AgentId, PublicKey = BookingDesk.NewPublicKey() });
        settings.IsOn = form.IsOn;
        settings.WeeklyHours = BookingHours.Format(week);
        settings.DaysOff = string.Join("\n", daysOff.Distinct().Order());
        settings.NoticeHours = form.NoticeHours;
        settings.DaysAhead = form.DaysAhead;
        settings.GapMinutes = form.GapMinutes;
        settings.MaxPerDay = form.MaxPerDay;
        settings.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        TempData["Success"] = form.IsOn ? "Saved. People can book a time with you now." : "Saved. Online booking is off.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveKind(KindForm form)
    {
        if (await GateAsync() is { } gate) return gate;
        var name = form.Name?.Trim() ?? string.Empty;
        var place = form.Place?.Trim() ?? string.Empty;
        if (name.Length is 0 or > MeetingType.MaxName || place.Length > MeetingType.MaxPlace || !MeetingType.Lengths.Contains(form.Minutes))
        {
            TempData["Error"] = "Give the meeting a name and choose its length.";
            return RedirectToAction(nameof(Index));
        }
        MeetingType? kind;
        if (form.Id > 0)
        {
            kind = await _db.MeetingTypes.FirstOrDefaultAsync(t => t.Id == form.Id && t.AgentUserId == AgentId);
            if (kind == null) return NotFound();
        }
        else
        {
            var count = await _db.MeetingTypes.CountAsync(t => t.AgentUserId == AgentId);
            if (count >= MeetingType.MaxPerAdviser)
            {
                TempData["Error"] = $"You can have {MeetingType.MaxPerAdviser} kinds of meeting. Change or remove one first.";
                return RedirectToAction(nameof(Index));
            }
            _db.MeetingTypes.Add(kind = new MeetingType { AgentUserId = AgentId, SortOrder = count });
        }
        (kind.Name, kind.Minutes, kind.Place) = (name, form.Minutes, place);
        await _db.SaveChangesAsync();
        TempData["Success"] = "Meeting saved.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteKind(int id)
    {
        if (await GateAsync() is { } gate) return gate;
        var removed = await _db.MeetingTypes.Where(t => t.Id == id && t.AgentUserId == AgentId).ExecuteDeleteAsync();
        if (removed == 0) return NotFound();
        var left = await _db.MeetingTypes.AnyAsync(t => t.AgentUserId == AgentId);
        if (!left) await _db.BookingSettings.Where(s => s.AgentUserId == AgentId).ExecuteUpdateAsync(s => s.SetProperty(b => b.IsOn, false));
        TempData["Success"] = left ? "Removed. Meetings already booked are not changed." : "Removed. Online booking is off until you add a kind of meeting.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(int id)
    {
        // 794: not behind the plan. A meeting that is booked can always be cancelled by its adviser.
        var booking = await _db.Bookings.FirstOrDefaultAsync(b => b.Id == id && b.AgentUserId == AgentId);
        if (booking == null) return NotFound();
        var outcome = await _desk.CancelAsync(booking, byPerson: false, DateTime.UtcNow);
        if (outcome.Problem != null) TempData["Error"] = outcome.Problem;
        else if (outcome.EmailSent) TempData["Success"] = $"Meeting cancelled. {booking.FirstName} was emailed.";
        else TempData["Warning"] = $"Meeting cancelled, but {booking.FirstName} could not be emailed. Please let them know another way.";
        return RedirectToAction(nameof(Index));
    }

    // 773: the adviser moves a booked meeting to another of their free times, and the person is emailed.
    [HttpGet]
    public async Task<IActionResult> Move(int id, string? from, string? at)
    {
        // 794: not behind the plan, as Cancel.
        var booking = await _db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id && b.AgentUserId == AgentId && b.Status != BookingStatus.Held);
        if (booking == null || await _desk.ForAdviserAsync(AgentId) is not { } page) return NotFound();
        return await MoveViewAsync(page, booking, from, at, null);
    }

    [HttpPost, ActionName("Move"), ValidateAntiForgeryToken]
    public async Task<IActionResult> MoveTo(int id, string? at)
    {
        // 794: not behind the plan, as Cancel.
        var booking = await _db.Bookings.FirstOrDefaultAsync(b => b.Id == id && b.AgentUserId == AgentId && b.Status != BookingStatus.Held);
        if (booking == null || await _desk.ForAdviserAsync(AgentId) is not { } page) return NotFound();
        if (BookingPicker.Time(at) is not { } startsAt) return await MoveViewAsync(page, booking, null, null, "Please pick a time.");
        var same = booking.StartsAt == startsAt;
        var outcome = await _desk.MoveAsync(booking, startsAt, DateTime.UtcNow, byPerson: false);
        if (outcome.Problem != null) return await MoveViewAsync(page, booking, null, null, outcome.Problem);
        var when = BookingEmails.Day(startsAt);
        if (same) TempData["Success"] = $"The meeting is already on {when}, so nothing was changed.";
        else if (outcome.EmailSent) TempData["Success"] = $"Meeting moved to {when}. {booking.FirstName} was emailed.";
        else TempData["Warning"] = $"Meeting moved to {when}, but {booking.FirstName} could not be emailed. Please let them know another way.";
        return RedirectToAction(nameof(Index));
    }

    private async Task<IActionResult> MoveViewAsync(BookingDesk.Page page, Booking booking, string? from, string? at, string? problem)
    {
        if (BookingDesk.WhyNotMove(booking, page.Adviser, byPerson: false, DateTime.UtcNow) is { } refused)
        {
            TempData["Error"] = refused;
            return RedirectToAction(nameof(Index));
        }
        var picker = await BookingPicker.BuildMoveAsync(_desk, page, booking, $"/portal/Booking/Move/{booking.Id}", from, at, DateTime.UtcNow);
        picker.Phone = string.Empty;   // "or call": their own number
        if (problem != null) picker.Problems.Add(problem);
        return View("Move", picker);
    }

    private static SettingsForm FormOf(BookingSettings settings)
    {
        var week = BookingHours.Parse(settings.WeeklyHours);
        string? Part(int day, int index, bool from) => week.TryGetValue((DayOfWeek)day, out var s) && s.Count > index ? BookingHours.Text(from ? s[index].From : s[index].To) : null;
        return new SettingsForm
        {
            IsOn = settings.IsOn, DaysOff = settings.DaysOff, NoticeHours = settings.NoticeHours, DaysAhead = settings.DaysAhead,
            GapMinutes = settings.GapMinutes, MaxPerDay = settings.MaxPerDay,
            Days = new[] { 1, 2, 3, 4, 5, 6, 0 }.Select(d => new DayRow { Day = d, From1 = Part(d, 0, true), To1 = Part(d, 0, false), From2 = Part(d, 1, true), To2 = Part(d, 1, false) }).ToList()
        };
    }

    private async Task<List<Booking>> UpcomingAsync()
    {
        var zone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        var now = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, zone);
        return await _db.Bookings.AsNoTracking().Where(b => b.AgentUserId == AgentId && b.Status == BookingStatus.Booked && b.StartsAt >= now)
            .OrderBy(b => b.StartsAt).Take(50).ToListAsync();
    }

    private async Task<ScreenModel> ScreenAsync(SettingsForm form, BookingSettings? settings)
    {
        var zone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        var upcoming = await UpcomingAsync();
        var kinds = await _db.MeetingTypes.AsNoTracking().Where(t => t.AgentUserId == AgentId).OrderBy(t => t.SortOrder).ThenBy(t => t.Id).ToListAsync();
        var address = settings is { IsOn: true }
            ? $"{(await ClientPortalUrls.GetBaseUrlAsync(_db, AgentId, _configuration)).TrimEnd('/')}/PublicWebsite/Book/{settings.PublicKey}" : null;
        var google = await _db.GoogleCalendarConnections.AsNoTracking().AnyAsync(c => c.AgentUserId == AgentId && c.IsActive && c.StoppedSyncingAt == null);
        return new ScreenModel(form, kinds, upcoming, address, google, zone);
    }

    // One line of the Days off box: a date, or two dates with "to" between them (the last day is off too). Null when it
    // is neither, when the second date is before the first, or when the stretch is longer than the list may be.
    public const int MaxDaysOffText = 8000;   // 779-02: 200 lines of a stretch each, with room to spare
    public static IReadOnlyList<string>? DaysOffOn(string line)
    {
        var parts = line.Split(" to ", StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 2) return null;
        if (!DateTime.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first)) return null;
        var last = first;
        if (parts.Length == 2 && !DateTime.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out last)) return null;
        if (last < first || (last - first).TotalDays >= BookingSettings.MaxDaysOff) return null;
        if (first.Year < 2000 || last.Year > 2100) return null;   // 779-12: 9999-12-31 has no day after it
        var days = new List<string>();
        for (var day = first; day <= last; day = day.AddDays(1)) days.Add(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return days;
    }
}
