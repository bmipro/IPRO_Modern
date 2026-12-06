namespace IPRO.Entities;

// Decision 45 (2026-12-06): ONE rule for every "until <date>" iPro promises -- a package's setup-fee waiver, a promotion
// code and a trial invitation code. The date is the last day it works, and that day lasts until midnight in British
// Columbia (Pacific time, daylight saving included), the westernmost zone in Canada, so nobody in the country loses
// any part of the day they were promised. Before, a waiver ended at midnight Eastern (9 p.m. in Vancouver) and a code
// at the end of the day on the platform's clock (Admin:TimeZone, Eastern when unset).
//
// Nothing stored changes: SuperAdmin still picks a date, the screens still show that date, and only the hour the day
// ends moves later. The end is worked out here, in UTC, every time it is compared.
public static class UntilDate
{
    // America/Vancouver: Linux, and Windows with ICU (.NET 5 and later), know it by that name; "Pacific Standard Time"
    // is the Windows name of the same rules (DST included). Neither found: a fixed UTC-8, which never ends a day
    // earlier than Vancouver does (it is an hour later in summer).
    public static TimeZoneInfo Zone { get; } = FindZone();

    // The UTC instant `lastDay` ends in British Columbia: midnight at the start of the next day there. Midnight is never
    // skipped or repeated in that zone (the clocks change at 2 a.m.), so the conversion is always exact.
    public static DateTime EndsUtc(DateTime lastDay) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(lastDay.Date.AddDays(1), DateTimeKind.Unspecified), Zone);

    // True once the last day has ended; no date means it never ends.
    public static bool HasEnded(DateTime? lastDay, DateTime utcNow) =>
        lastDay.HasValue && DateTime.SpecifyKind(utcNow, DateTimeKind.Utc) >= EndsUtc(lastDay.Value);

    private static TimeZoneInfo FindZone()
    {
        foreach (var id in new[] { "America/Vancouver", "Pacific Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("UTC-08", TimeSpan.FromHours(-8), "UTC-08", "UTC-08");
    }
}
