using IPRO.DataAccess;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// Thin facade over AgentLocalTime (IPRO.DataAccess), which holds the actual conversion logic so
// IPRO.Billing can use it too (invoice emails). This class keeps the portal-facing extras: the
// options list for the Profile dropdown and the EF-based per-agent lookup.
public static class AgentTimeZoneHelper
{
    public const string DefaultTimeZone = AgentLocalTime.DefaultTimeZone;

    public static IReadOnlyList<string> Options { get; } =
    [
        DefaultTimeZone,
        "(GMT-06:00) Central Time (US & Canada)",
        "(GMT-07:00) Mountain Time (US & Canada)",
        "(GMT-08:00) Pacific Time (US & Canada)",
        "(GMT-04:00) Atlantic Time (Canada)",
        "(GMT-03:30) Newfoundland",
        // 683 (audit 2026-11-26, D01-06): three places that do not change their clocks (AgentLocalTime says why).
        // Added after the six that were here; nobody's stored zone is changed.
        AgentLocalTime.SaskatchewanTimeZone,
        AgentLocalTime.YukonTimeZone,
        AgentLocalTime.BritishColumbiaTimeZone
    ];

    public static DateTime ToUtc(DateTime localDateTime, string? agentTimeZone) =>
        AgentLocalTime.ToUtc(localDateTime, agentTimeZone);

    public static DateTime FromUtc(DateTime utcDateTime, string? agentTimeZone) =>
        AgentLocalTime.FromUtc(utcDateTime, agentTimeZone);

    public static DateTime? FromUtc(DateTime? utcDateTime, string? agentTimeZone) =>
        AgentLocalTime.FromUtc(utcDateTime, agentTimeZone);

    public static string Normalize(string? value) => AgentLocalTime.Normalize(value);

    public static async Task<string> ResolveForAgentAsync(IPRODbContext db, int agentId)
    {
        var timeZone = await db.AgentUsers
            .AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => a.TimeZone)
            .FirstOrDefaultAsync();
        return Normalize(timeZone);
    }

    // 639: the client portal shows its dates in the adviser's zone, as it does its appointments. Azure's clock is
    // UTC, so ToLocalTime() there printed UTC.
    public static async Task<string> ResolveForClientAsync(IPRODbContext db, int clientId)
    {
        var timeZone = await db.Clients
            .AsNoTracking()
            .Where(c => c.Id == clientId)
            .Select(c => c.AgentUser.TimeZone)
            .FirstOrDefaultAsync();
        return Normalize(timeZone);
    }
}
