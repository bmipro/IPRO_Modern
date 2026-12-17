using System.Globalization;
using System.Text;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Models;
using Microsoft.Extensions.Caching.Memory;

namespace IPRO.Web.Infrastructure;

// 658: the page where a time is picked, a week at a time, for the visitor, the client and a meeting being moved. Plain
// links and one form: it works with a keyboard, a screen reader and no script.
public static class BookingPicker
{
    // The page may show times up to a minute old; the press that books one always asks again (BookingDesk).
    private static readonly TimeSpan Remembered = TimeSpan.FromMinutes(1);

    private static string CacheKey(int agentId) => $"booking-times:{agentId}";

    public static void Forget(IMemoryCache cache, BookingDesk.Page page) => cache.Remove(CacheKey(page.Adviser.Id));

    public static async Task<BookingPickerModel> BuildAsync(BookingDesk desk, IMemoryCache cache, BookingDesk.Page page, string address, int? kindId, string? from, string? at, DateTime nowUtc)
    {
        var kind = page.Kinds.FirstOrDefault(k => k.Id == kindId) ?? (page.Kinds.Count == 1 ? page.Kinds[0] : null);
        var model = New(page, address);
        if (kind == null) return model;
        model.Kind = kind;
        var byLength = cache.GetOrCreate(CacheKey(page.Adviser.Id), e => { e.AbsoluteExpirationRelativeToNow = Remembered; return new System.Collections.Concurrent.ConcurrentDictionary<int, IReadOnlyList<DateTime>>(); })!;
        if (!byLength.TryGetValue(kind.Minutes, out var times))
        {
            times = await desk.TimesAsync(page, kind.Minutes, nowUtc);
            if (times != null) byLength[kind.Minutes] = times;
        }
        Fill(model, times, from, at);
        return model;
    }

    public static async Task<BookingPickerModel> BuildMoveAsync(BookingDesk desk, BookingDesk.Page page, Booking booking, string address, string? from, string? at, DateTime nowUtc)
    {
        var model = New(page, address);
        model.Moving = booking;
        model.Kind = new MeetingType { Name = booking.MeetingName, Minutes = booking.Minutes, Place = booking.Place };
        Fill(model, await desk.TimesAsync(page, booking.Minutes, nowUtc, booking), from, at);
        return model;
    }

    private static BookingPickerModel New(BookingDesk.Page page, string address) => new()
    {
        BusinessName = AdviserSender.BusinessName(page.Adviser), Phone = page.Adviser.Phone ?? string.Empty, Email = page.Adviser.Email ?? string.Empty,
        Kinds = page.Kinds, Address = address, ZoneName = BookingEmails.ZoneName(page.Adviser.TimeZone)
    };

    private static void Fill(BookingPickerModel model, IReadOnlyList<DateTime>? times, string? from, string? at)
    {
        if (times == null)
        {
            model.CannotCheck = true;
            return;
        }
        if (times.Count == 0) return;
        if (Time(at) is { } picked && times.Contains(picked)) model.Picked = picked;

        // The week asked for, or the first that has a free time; the links skip weeks that have none.
        var first = DateTime.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : model.Picked?.Date ?? times[0].Date;
        var start = Week(first);
        var inWeek = times.Where(t => Week(t) == start).ToList();
        if (inWeek.Count == 0)
        {
            start = Week(times.FirstOrDefault(t => t >= start, times[^1]));
            inWeek = times.Where(t => Week(t) == start).ToList();
        }
        model.Days = inWeek.GroupBy(t => t.Date).Select(g => (g.Key, (IReadOnlyList<DateTime>)g.ToList())).ToList();
        if (times.Any(t => t < start)) model.Earlier = Week(times.Last(t => t < start));
        if (times.Any(t => t >= start.AddDays(7))) model.Later = Week(times.First(t => t >= start.AddDays(7)));
    }

    private static DateTime Week(DateTime day) => day.Date.AddDays(-(((int)day.DayOfWeek + 6) % 7));   // from Monday

    public static DateTime? Time(string? text) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
}

public static class BookingCalendarFile
{
    public static string Text(Booking booking, AgentUser adviser, DateTime nowUtc)
    {
        static string Utc(DateTime t) => t.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var start = AgentLocalTime.ToUtc(booking.StartsAt, adviser.TimeZone);
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//iPro//Booking//EN", "METHOD:PUBLISH", "BEGIN:VEVENT",
            $"UID:ipro-booking-{booking.Id}@iproadvisers.com", $"DTSTAMP:{Utc(nowUtc)}",
            $"DTSTART:{Utc(start)}", $"DTEND:{Utc(start.AddMinutes(booking.Minutes))}",
            $"SUMMARY:{Escape($"{booking.MeetingName} with {AdviserSender.BusinessName(adviser)}")}"
        };
        if (booking.Place.Length > 0) lines.Add($"LOCATION:{Escape(booking.Place)}");
        lines.AddRange(new[] { "END:VEVENT", "END:VCALENDAR" });
        return string.Concat(lines.Select(l => Fold(l) + "\r\n"));
    }

    internal static string Escape(string text) =>
        text.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r", "").Replace("\n", "\\n");

    // A line holds 75 bytes at most; the next begins with a space (RFC 5545, 3.1).
    internal static string Fold(string line)
    {
        var folded = new StringBuilder();
        var bytes = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > 74)
            {
                folded.Append("\r\n ");
                bytes = 1;
            }
            folded.Append(rune);
            bytes += rune.Utf8SequenceLength;
        }
        return folded.ToString();
    }
}
