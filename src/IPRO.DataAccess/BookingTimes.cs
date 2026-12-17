using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using IPRO.Entities;

namespace IPRO.DataAccess;

// A stretch of the adviser's own clock that is taken (End is not part of it).
public readonly record struct BusyTime(DateTime Start, DateTime End);

public readonly record struct OpenStretch(TimeSpan From, TimeSpan To);

// 658: the adviser's week, kept as one line: "1=09:00-12:00,13:00-17:00;2=..." (0 is Sunday, as DayOfWeek). What cannot
// be read is left out, never guessed: a damaged line offers fewer times, not wrong ones.
public static class BookingHours
{
    public const int MaxStretchesADay = 4;

    public static IReadOnlyDictionary<DayOfWeek, IReadOnlyList<OpenStretch>> Parse(string? text)
    {
        var week = new Dictionary<DayOfWeek, IReadOnlyList<OpenStretch>>();
        foreach (var part in (text ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cut = part.IndexOf('=');
            if (cut < 1 || !int.TryParse(part[..cut], NumberStyles.None, CultureInfo.InvariantCulture, out var day) || day > 6) continue;
            var stretches = new List<OpenStretch>();
            foreach (var piece in part[(cut + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var ends = piece.Split('-');
                if (ends.Length == 2 && Clock(ends[0]) is { } from && Clock(ends[1]) is { } to && from < to) stretches.Add(new OpenStretch(from, to));
            }
            if (stretches.Count > 0) week[(DayOfWeek)day] = Join(stretches);
        }
        return week;
    }

    public static string Format(IReadOnlyDictionary<DayOfWeek, IReadOnlyList<OpenStretch>> week) =>
        string.Join(";", week.Where(d => d.Value.Count > 0).OrderBy(d => d.Key)
            .Select(d => $"{(int)d.Key}=" + string.Join(",", Join(d.Value).Select(s => $"{Text(s.From)}-{Text(s.To)}"))));

    // A time of day as a form posts it, "09:00"; "24:00" is the end of the day.
    public static TimeSpan? Clock(string? text)
    {
        var value = text?.Trim();
        if (value == "24:00") return TimeSpan.FromDays(1);
        return TimeSpan.TryParseExact(value, @"hh\:mm", CultureInfo.InvariantCulture, out var time) ? time : null;
    }

    public static string Text(TimeSpan time) =>
        time == TimeSpan.FromDays(1) ? "24:00" : time.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    // In order, with stretches that touch or overlap made one.
    private static IReadOnlyList<OpenStretch> Join(IEnumerable<OpenStretch> stretches)
    {
        var joined = new List<OpenStretch>();
        foreach (var next in stretches.OrderBy(s => s.From))
        {
            if (joined.Count > 0 && next.From <= joined[^1].To)
                joined[^1] = new OpenStretch(joined[^1].From, next.To > joined[^1].To ? next.To : joined[^1].To);
            else joined.Add(next);
        }
        return joined;
    }
}

// 658: which times can be offered. Pure: everything it needs is handed in, so the page that shows the times and the
// press that books one ask the same question. Times are the adviser's wall clock, as everywhere a follow-up is due.
public static class BookingTimes
{
    public static IReadOnlySet<DateTime> ParseDaysOff(string? text) =>
        (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => DateTime.TryParseExact(line, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : (DateTime?)null)
            .Where(day => day.HasValue).Select(day => day!.Value).ToHashSet();

    // `busy`: everything taken, whatever it is. `meetings`: the starts of meetings already booked or held, for the most
    // an adviser takes in a day.
    public static IReadOnlyList<DateTime> Free(BookingSettings settings, int minutes, DateTime firstDay, DateTime lastDay,
        IReadOnlyCollection<BusyTime> busy, IReadOnlyCollection<DateTime> meetings, string? timeZone, DateTime nowUtc)
    {
        var free = new List<DateTime>();
        if (minutes <= 0) return free;
        var week = BookingHours.Parse(settings.WeeklyHours);
        var daysOff = ParseDaysOff(settings.DaysOff);
        var zone = AgentLocalTime.Zone(timeZone);
        var earliestUtc = nowUtc.AddHours(Math.Max(0, settings.NoticeHours));
        var today = AgentLocalTime.FromUtc(nowUtc, timeZone).Date;
        var last = Min(lastDay.Date, today.AddDays(Math.Max(0, settings.DaysAhead)));
        var length = TimeSpan.FromMinutes(minutes);
        var gap = TimeSpan.FromMinutes(Math.Max(0, settings.GapMinutes));
        var step = TimeSpan.FromMinutes(minutes < 30 ? 15 : 30);

        for (var day = Max(firstDay.Date, today); day <= last; day = day.AddDays(1))
        {
            if (daysOff.Contains(day) || !week.TryGetValue(day.DayOfWeek, out var stretches)) continue;
            if (settings.MaxPerDay is { } most && meetings.Count(m => m.Date == day) >= most) continue;
            foreach (var stretch in stretches)
            {
                for (var at = stretch.From; at + length <= stretch.To; at += step)
                {
                    if (at == TimeSpan.Zero) continue;   // midnight is how iPro writes "a date with no time"
                    var start = day + at;
                    var end = start + length;
                    // The hour the clocks skip does not exist, and the one they repeat would be two times with one
                    // name: neither is offered.
                    if (Unclear(zone, start) || Unclear(zone, end)) continue;
                    if (AgentLocalTime.ToUtc(start, timeZone) < earliestUtc) continue;
                    if (busy.Any(b => start < b.End + gap && b.Start < end + gap)) continue;
                    free.Add(start);
                }
            }
        }
        return free;
    }

    private static bool Unclear(TimeZoneInfo zone, DateTime local) => zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local);
    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
