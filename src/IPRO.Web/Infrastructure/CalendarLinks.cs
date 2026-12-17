using System.Globalization;
using System.Security.Cryptography;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 774 (decision 72): an adviser's follow-ups, appointments and booked meetings as a calendar their iPhone, Mac or Outlook
// subscribes to. One way: nothing comes back, and it blocks no time for online booking (Google Calendar does both).
// Whoever holds the address can read it, so it carries no notes, emails or phone numbers of clients.
public sealed class CalendarLinks
{
    public const string Path = "/PublicWebsite/CalendarLink";
    public const int DaysBack = 60;
    public const int DaysAhead = 400;
    private const int Most = 3000;
    private const int DefaultMinutes = 60;   // a timed follow-up that is not a booking, as Google shows it
    private static readonly TimeSpan NoteReadEvery = TimeSpan.FromMinutes(10);

    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IConfiguration _configuration;
    private readonly IDataProtector _links;

    public CalendarLinks(IPRODbContext db, IPackageEntitlementService entitlements, IConfiguration configuration, IDataProtectionProvider protection)
    {
        _db = db;
        _entitlements = entitlements;
        _configuration = configuration;
        _links = protection.CreateProtector("IPRO.Web.CalendarLink.v1");
    }

    // LastRead: the adviser's own clock.
    public sealed record Screen(PackageFeatureAccess Access, string? Address, DateTime? LastRead);

    public async Task<Screen> ScreenAsync(int agentId)
    {
        var access = await _entitlements.GetAccessAsync(agentId, PackageFeatureCodes.CalendarScheduler);
        var link = await _db.CalendarLinks.AsNoTracking().FirstOrDefaultAsync(l => l.AgentUserId == agentId);
        var zone = await _db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.TimeZone).FirstOrDefaultAsync();
        return new Screen(access, link == null ? null : Address(link), AgentLocalTime.FromUtc(link?.LastReadAt, zone));
    }

    // On iPro's own address, never the adviser's: that one can change, and a phone keeps the address it was given.
    public string Address(CalendarLink link) =>
        $"{PortalUrlHelper.GetAgentPortalBaseUrl(_configuration).TrimEnd('/')}{Path}/{Uri.EscapeDataString(_links.Protect(link.LinkKey))}/ipro.ics";

    // What the Apple button opens: webcals asks over https, plain webcal (a local run) over http.
    public static string AppleAddress(string address) =>
        address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "webcals://" + address[8..] : "webcal://" + address[(address.IndexOf("://", StringComparison.Ordinal) + 3)..];

    // `replace`: a new address, and the old one stops working. Otherwise the one they have is kept.
    public async Task CreateAsync(int agentId, bool replace, DateTime nowUtc)
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        if (replace)
        {
            await _db.CalendarLinks.Where(l => l.AgentUserId == agentId)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.LinkKey, key).SetProperty(l => l.CreatedAt, nowUtc).SetProperty(l => l.LastReadAt, (DateTime?)null));
        }
        // Pressed twice at once: one row, the first one's.
        await _db.Database.ExecuteSqlInterpolatedAsync($"INSERT IGNORE INTO CalendarLinks (AgentUserId, LinkKey, CreatedAt) VALUES ({agentId}, {key}, {nowUtc})");
    }

    public Task RemoveAsync(int agentId) => _db.CalendarLinks.Where(l => l.AgentUserId == agentId).ExecuteDeleteAsync();

    // The calendar behind an address; null when it leads nowhere (made up, replaced, a closed account, a plan without the Calendar).
    public async Task<string?> ReadAsync(string? sealedLink, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(sealedLink) || sealedLink.Length > 600) return null;
        string key;
        try
        {
            key = _links.Unprotect(sealedLink);
        }
        catch (CryptographicException)
        {
            return null;
        }
        var link = await _db.CalendarLinks.AsNoTracking().FirstOrDefaultAsync(l => l.LinkKey == key);
        if (link == null) return null;
        var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == link.AgentUserId && a.IsActive);
        if (adviser == null || !await _entitlements.HasAccessAsync(adviser.Id, PackageFeatureCodes.CalendarScheduler)) return null;

        var noted = nowUtc - NoteReadEvery;
        await _db.CalendarLinks.Where(l => l.AgentUserId == adviser.Id && l.LinkKey == key && (l.LastReadAt == null || l.LastReadAt < noted))
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.LastReadAt, (DateTime?)nowUtc));

        var now = AgentLocalTime.FromUtc(nowUtc, adviser.TimeZone);
        var today = now.Date;
        var (first, last) = (today.AddDays(-DaysBack), today.AddDays(DaysAhead));
        var entries = await (
            from f in _db.ClientFollowUps.AsNoTracking()
            where f.Client.AgentUserId == adviser.Id && f.DueAt >= first && f.DueAt < last
            orderby f.DueAt descending, f.Id descending   // past the most it can hold, the oldest go first
            select new
            {
                f.Id, f.Title, f.DueAt, f.IsCompleted, f.Client.FirstName, f.Client.LastName,
                Booked = _db.Bookings.Where(b => b.ClientFollowUpId == f.Id && b.Status == BookingStatus.Booked).Select(b => new { b.Minutes, b.Place }).FirstOrDefault()
            }).Take(Most).ToListAsync();
        // Marked done and still to come: off the phone, as it is off Google. A booked meeting stays until it is cancelled.
        entries = entries.Where(e => !e.IsCompleted || e.Booked != null || e.DueAt < now).OrderBy(e => e.DueAt).ThenBy(e => e.Id).ToList();
        return Text(entries.Select(e => new Entry(e.Id, Title(e.Title, $"{e.FirstName} {e.LastName}".Trim()), e.DueAt, e.Booked?.Minutes ?? DefaultMinutes, e.Booked?.Place ?? "")), adviser.TimeZone, nowUtc);
    }

    internal sealed record Entry(int Id, string Title, DateTime DueAt, int Minutes, string Place);

    private static string Title(string title, string client) =>
        client.Length == 0 || title.Contains(client, StringComparison.OrdinalIgnoreCase) ? title : $"{title} ({client})";

    internal static string Text(IEnumerable<Entry> entries, string? timeZone, DateTime nowUtc)
    {
        static string Utc(DateTime t) => t.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        static string Day(DateTime t) => t.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//iPro//Calendar//EN", "CALSCALE:GREGORIAN", "METHOD:PUBLISH",
            "X-WR-CALNAME:iPro", "REFRESH-INTERVAL;VALUE=DURATION:PT1H", "X-PUBLISHED-TTL:PT1H"
        };
        foreach (var entry in entries)
        {
            lines.AddRange(new[] { "BEGIN:VEVENT", $"UID:ipro-followup-{entry.Id}@iproadvisers.com", $"DTSTAMP:{Utc(nowUtc)}" });
            if (GoogleCalendarService.IsDateOnly(entry.DueAt))
                // A date with no time is a task for the day: it shows on the day and takes none of it.
                lines.AddRange(new[] { $"DTSTART;VALUE=DATE:{Day(entry.DueAt)}", $"DTEND;VALUE=DATE:{Day(entry.DueAt.AddDays(1))}", "TRANSP:TRANSPARENT" });
            else
            {
                var start = AgentLocalTime.ToUtc(entry.DueAt, timeZone);
                lines.AddRange(new[] { $"DTSTART:{Utc(start)}", $"DTEND:{Utc(start.AddMinutes(entry.Minutes))}" });
            }
            lines.Add($"SUMMARY:{BookingCalendarFile.Escape(entry.Title)}");
            if (entry.Place.Length > 0) lines.Add($"LOCATION:{BookingCalendarFile.Escape(entry.Place)}");
            lines.Add("END:VEVENT");
        }
        lines.Add("END:VCALENDAR");
        return string.Concat(lines.Select(l => BookingCalendarFile.Fold(l) + "\r\n"));
    }
}
