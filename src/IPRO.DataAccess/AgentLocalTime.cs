using System;
using System.Collections.Generic;

namespace IPRO.DataAccess;

// The timezone conversion core shared by IPRO.Web (portal pages) and IPRO.Billing (invoice
// emails). Extracted from IPRO.Web's AgentTimeZoneHelper on 2026-08-11, when an invoice email
// stamped "August 12" for a payment the agent made on the evening of August 11 -- UTC dates on
// money documents read as errors to the person holding them. AgentTimeZoneHelper still exists
// and delegates here; IPRO.Billing cannot reference IPRO.Web, which is why the core lives in
// this project instead.
public static class AgentLocalTime
{
    public const string DefaultTimeZone = "(GMT-05:00) Eastern Time (US & Canada)";

    // 683 (audit 2026-11-26, D01-06): three places that do not change their clocks. The six zones iPro knew all
    // change twice a year, and sign-up filed Saskatchewan under Central, Yukon under Mountain and British Columbia
    // under Pacific: right for part of the year, an hour wrong for the rest (British Columbia stopped changing
    // clocks on 2026-03-08 and has been an hour off under "Pacific Time (US & Canada)" each winter since).
    // The owner's decision (2026-12-01, entry 22): add these three, move nobody. The six stay as they are, and no
    // account's stored zone is changed; sign-up picks these for the three provinces (Register.cshtml).
    //
    // Every place that knows a zone's label must know these too, or the label falls through to that place's
    // default without a word: ToSystemTimeZoneId and CandidateIds below, AgentTimeZoneHelper.Options (the Profile
    // list), AdminClock.Label, GetShortTimeZoneLabel in NewsletterController and in PollsController, and the
    // province map in Views/Account/Register.cshtml.
    public const string SaskatchewanTimeZone = "(GMT-06:00) Saskatchewan (no clock change)";
    public const string YukonTimeZone = "(GMT-07:00) Yukon (no clock change)";
    public const string BritishColumbiaTimeZone = "(GMT-07:00) British Columbia (no clock change)";

    // Saskatchewan: Regina, UTC-6 with no clock change since 1960, in every time zone database.
    private const string SaskatchewanZoneId = "America/Regina";

    // British Columbia and Yukon: UTC-7 all year. NOT "America/Vancouver" and NOT "America/Whitehorse": a
    // machine's time zone database knows Vancouver's new rule only if it is newer than March 2026, and
    // Whitehorse's only if it is from 2020 on; an older one still moves their clocks and nothing would say so.
    // Arizona's zone has been UTC-7 with no clock change since 1968 in every database, on Linux ("America/Phoenix")
    // and on Windows ("US Mountain Standard Time") alike, so it gives the right time whatever the machine has.
    // It is the same clock, not the same place: before 2026-03-08 (British Columbia) and before 2020-11-01
    // (Yukon) those places did change clocks, and a winter time from before then would read an hour ahead in
    // this zone. iPro holds no times that old (it opened in September 2026).
    private const string UtcMinus7AllYearZoneId = "America/Phoenix";

    public static string Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? DefaultTimeZone : value.Trim();

    public static DateTime ToUtc(DateTime localDateTime, string? agentTimeZone)
    {
        var zone = FindTimeZone(agentTimeZone);
        var unspecified = DateTime.SpecifyKind(localDateTime, DateTimeKind.Unspecified);
        // 683 (audit 2026-11-26, D01-15 and W03-16): a wall-clock time in the hour skipped when clocks go forward
        // (2:30 a.m. on the second Sunday of March) does not exist, and ConvertTimeToUtc threw on it, so scheduling
        // a newsletter, poll, e-card or e-letter for it showed an error page. Such a time is now read with the
        // offset in force just before the clocks moved: it moves forward by the length of the gap (2:30 a.m.
        // becomes 3:30 a.m. daylight time), the instant a clock that had not jumped would show.
        if (zone.IsInvalidTime(unspecified))
        {
            var offsetBeforeTheGap = zone.GetUtcOffset(unspecified.AddDays(-1));
            return DateTime.SpecifyKind(unspecified - offsetBeforeTheGap, DateTimeKind.Utc);
        }
        return TimeZoneInfo.ConvertTimeToUtc(unspecified, zone);
    }

    public static DateTime FromUtc(DateTime utcDateTime, string? agentTimeZone)
    {
        var zone = FindTimeZone(agentTimeZone);
        var utc = utcDateTime.Kind == DateTimeKind.Utc
            ? utcDateTime
            : DateTime.SpecifyKind(utcDateTime, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
    }

    public static DateTime? FromUtc(DateTime? utcDateTime, string? agentTimeZone) =>
        utcDateTime.HasValue ? FromUtc(utcDateTime.Value, agentTimeZone) : null;

    // 601 (2026-10-24): the zone itself, for the Google Calendar sync. Google wants the adviser's wall clock,
    // its offset on that date and the zone's IANA name, and reports moves as instants to be read back in the
    // same zone -- the one place a follow-up's DueAt meets a real instant (INVARIANTS rule 10).
    public static TimeZoneInfo Zone(string? agentTimeZone) => FindTimeZone(agentTimeZone);

    private static TimeZoneInfo FindTimeZone(string? agentTimeZone)
    {
        var id = ToSystemTimeZoneId(agentTimeZone);
        foreach (var candidate in CandidateIds(id))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(candidate);
            }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }

        return TimeZoneInfo.Utc;
    }

    private static IEnumerable<string> CandidateIds(string id)
    {
        yield return id;
        yield return id switch
        {
            "America/Toronto" => "Eastern Standard Time",
            "America/Chicago" => "Central Standard Time",
            "America/Denver" => "Mountain Standard Time",
            "America/Los_Angeles" => "Pacific Standard Time",
            "America/Halifax" => "Atlantic Standard Time",
            "America/St_Johns" => "Newfoundland Standard Time",
            // 683 (D01-06): the two zones with no clock change, by their Linux name and their Windows name.
            SaskatchewanZoneId => "Canada Central Standard Time",
            UtcMinus7AllYearZoneId => "US Mountain Standard Time",
            "Canada Central Standard Time" => SaskatchewanZoneId,
            "US Mountain Standard Time" => UtcMinus7AllYearZoneId,
            "Eastern Standard Time" => "America/Toronto",
            "Central Standard Time" => "America/Chicago",
            "Mountain Standard Time" => "America/Denver",
            "Pacific Standard Time" => "America/Los_Angeles",
            "Atlantic Standard Time" => "America/Halifax",
            "Newfoundland Standard Time" => "America/St_Johns",
            _ => "America/Toronto"
        };
    }

    private static string ToSystemTimeZoneId(string? agentTimeZone)
    {
        var value = Normalize(agentTimeZone);
        return value switch
        {
            "(GMT-05:00) Eastern Time (US & Canada)" => "America/Toronto",
            "(GMT-06:00) Central Time (US & Canada)" => "America/Chicago",
            "(GMT-07:00) Mountain Time (US & Canada)" => "America/Denver",
            "(GMT-08:00) Pacific Time (US & Canada)" => "America/Los_Angeles",
            "(GMT-04:00) Atlantic Time (Canada)" => "America/Halifax",
            "(GMT-03:30) Newfoundland" => "America/St_Johns",
            SaskatchewanTimeZone => SaskatchewanZoneId,
            YukonTimeZone => UtcMinus7AllYearZoneId,
            BritishColumbiaTimeZone => UtcMinus7AllYearZoneId,
            _ => value
        };
    }
}
