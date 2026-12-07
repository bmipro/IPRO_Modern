using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

public sealed record PlatformVisitorBreakdown(string Label, int Views, int Visitors);
public sealed record PlatformVisitorDay(DateTime Date, int Views, int Visitors);
// 537: who a sign-up was. SignedUpAt is on the report's clock (the platform's zone, like its days);
// LandedOn is the name and page of the view that placed them (empty when none matched).
public sealed record PlatformSignup(int AgentUserId, string Name, string Company, string Email, string Package, DateTime SignedUpAt, string LandedOn);
public sealed record PlatformSignupCount(string Label, int SignUps, IReadOnlyList<PlatformSignup> Who);

public sealed class PlatformVisitorReport
{
    public int PeriodDays { get; init; }
    public int TotalViews { get; init; }
    public int UniqueVisitors { get; init; }
    public int PreviousViews { get; init; }
    public int SignUps { get; init; }
    public int SignUpsWithOrigin { get; init; }
    public IReadOnlyList<PlatformVisitorDay> Daily { get; init; } = Array.Empty<PlatformVisitorDay>();
    public IReadOnlyList<PlatformVisitorBreakdown> ByPage { get; init; } = Array.Empty<PlatformVisitorBreakdown>();
    public IReadOnlyList<PlatformVisitorBreakdown> ByHost { get; init; } = Array.Empty<PlatformVisitorBreakdown>();
    public IReadOnlyList<PlatformVisitorBreakdown> ByReferrer { get; init; } = Array.Empty<PlatformVisitorBreakdown>();
    public IReadOnlyList<PlatformVisitorBreakdown> ByCampaign { get; init; } = Array.Empty<PlatformVisitorBreakdown>();
    public IReadOnlyList<PlatformSignupCount> SignUpsByOrigin { get; init; } = Array.Empty<PlatformSignupCount>();
}

// 512 (2026-09-22): visits to the PLATFORM's own public pages, counted the way adviser sites' visits
// are (PublicWebsiteController.TrackPageViewAsync): no cookie, a one-way hashed visitor that changes
// monthly, DNT honoured, crawlers and link previews skipped -- plus the campaign tags a link carries,
// and, for a self-registered adviser, the origin of the most recent view by the same hashed visitor.
// Set-based writes, like 498 and 508: nothing is tracked, and recording twice is not an error.
public static class PlatformVisits
{
    public const string DirectLabel = "Direct / unknown";
    private const int MatchWindowDays = 31;

    // The same person for a month, nobody after: the hash changes when the month does, so nothing
    // here can follow a visitor across months, and the raw address is never stored.
    //
    // 683 (audit 2026-11-26, D01-16; TODO 736 (10)): with a key it is an HMAC, as an adviser site's visitor hash has
    // been since W07-15 (PublicWebsiteController.VisitorHashFor): the same server secret, the same prefix, so one
    // setting (Analytics__VisitorHashKey, else the tracking-link signing secret) covers both. Without a secret
    // anyone holding a copy of the table could try every IPv4 address with the row's month and browser and read
    // the visitor's address back. With no key (a local run, a test) it is the plain hash, as before; 64 hex
    // characters either way. Rows stored before the key keep the plain hash until the 13-month clean-up removes
    // them (PageViewRetentionJob); SignupVisitorHashAsync still finds them for the 31 days a sign-up looks back.
    public static string VisitorHash(string? ipAddress, string? userAgent, DateTime nowUtc, string? key = null)
    {
        var input = Encoding.UTF8.GetBytes($"platform|{nowUtc:yyyy-MM}|{ipAddress ?? string.Empty}|{userAgent ?? string.Empty}");
        return string.IsNullOrEmpty(key)
            ? Convert.ToHexString(SHA256.HashData(input))
            : Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(VisitorHashKeyPrefix + key), input));
    }

    // The prefix PublicWebsiteController.VisitorHashFor puts before the same secret.
    public const string VisitorHashKeyPrefix = "ipro-visitor-hash|";

    // 683 (W12-13, moved here from PlatformVisitRecorder for D01-16): which of a visitor's hashes a sign-up is
    // placed by. The hash changes with the month, so this month's and last month's are both looked at, within
    // the same 31 days: the one holding the latest view that came from somewhere, else the one holding the latest
    // view at all, else this month's. D01-16: when a key is in use, the plain hashes of the same two months are
    // looked at too, so a visitor whose views were stored before the key (or before a change of key back to none)
    // is still placed; after 31 days no such view is in the window and those two never match anything.
    public static async Task<string> SignupVisitorHashAsync(IPRODbContext db, string? ipAddress, string? userAgent, DateTime nowUtc, string? key = null)
    {
        var thisMonth = VisitorHash(ipAddress, userAgent, nowUtc, key);
        var candidates = new List<string> { thisMonth, VisitorHash(ipAddress, userAgent, nowUtc.AddMonths(-1), key) };
        if (!string.IsNullOrEmpty(key))
        {
            candidates.Add(VisitorHash(ipAddress, userAgent, nowUtc));
            candidates.Add(VisitorHash(ipAddress, userAgent, nowUtc.AddMonths(-1)));
        }
        var since = nowUtc.AddDays(-MatchWindowDays);
        var views = db.PlatformPageViews.AsNoTracking()
            .Where(v => candidates.Contains(v.VisitorHash) && v.CreatedAt >= since && v.CreatedAt <= nowUtc);
        var placed = await views
            .Where(v => v.Source != "" || v.Medium != "" || v.Campaign != "" || v.ReferrerHost != "")
            .OrderByDescending(v => v.CreatedAt)
            .Select(v => v.VisitorHash)
            .FirstOrDefaultAsync();
        return placed
               ?? await views.OrderByDescending(v => v.CreatedAt).Select(v => v.VisitorHash).FirstOrDefaultAsync()
               ?? thisMonth;
    }

    // The per-site list plus the tools that fetch our pages without a person behind them: our own
    // checks (curl), monitors, and the libraries crawlers are written with.
    private static readonly string[] BotMarkers =
    {
        "bot", "crawler", "spider", "slurp", "preview", "facebookexternalhit", "whatsapp", "headless",
        "curl/", "wget/", "python-requests", "python-urllib", "go-http-client", "okhttp", "java/",
        "httpclient", "libwww", "scrapy", "monitor", "uptime", "pingdom", "postman", "insomnia"
    };

    public static bool IsLikelyBot(string? userAgent) =>
        string.IsNullOrWhiteSpace(userAgent) ||
        BotMarkers.Any(marker => userAgent.Contains(marker, StringComparison.OrdinalIgnoreCase));

    // Null means "not a visit": Do Not Track, or no browser behind the request.
    public static PlatformPageView? Build(string? host, string? path, string? source, string? medium, string? campaign,
        string? referrerHost, string? userAgent, bool doNotTrack, string? ipAddress, DateTime nowUtc, string? visitorHashKey = null)
    {
        if (doNotTrack || IsLikelyBot(userAgent)) return null;

        var cleanPath = (path ?? string.Empty).Trim();
        return new PlatformPageView
        {
            Host = Host(host, 255),
            Path = Cut(cleanPath.Length == 0 ? "/" : cleanPath, 200),
            ReferrerHost = Host(referrerHost, 255),
            Source = Tag(source),
            Medium = Tag(medium),
            Campaign = Tag(campaign),
            VisitorHash = VisitorHash(ipAddress, userAgent, nowUtc, visitorHashKey),
            CreatedAt = nowUtc
        };
    }

    // How an origin reads on the report: the campaign tags when the link carried any, else the
    // referring site, else direct.
    public static string OriginLabel(string? source, string? medium, string? campaign, string? referrerHost)
    {
        var tags = new[] { source, medium, campaign }.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!.Trim()).ToList();
        if (tags.Count > 0) return string.Join(" / ", tags);
        return string.IsNullOrWhiteSpace(referrerHost) ? DirectLabel : referrerHost.Trim();
    }

    public static async Task RecordAsync(IPRODbContext db, PlatformPageView view)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO `PlatformPageViews` (`Host`, `Path`, `ReferrerHost`, `Source`, `Medium`, `Campaign`, `VisitorHash`, `CreatedAt`)
VALUES ({view.Host}, {view.Path}, {view.ReferrerHost}, {view.Source}, {view.Medium}, {view.Campaign}, {view.VisitorHash}, {view.CreatedAt})");
    }

    // The origin of a sign-up: the most recent view by the same hashed visitor that CAME from
    // somewhere (a campaign tag or a referring site) within the month, else their most recent view,
    // else nothing known -- a row is written either way, so the report can say how many sign-ups
    // it could and could not place.
    public static async Task RecordSignupOriginAsync(IPRODbContext db, int agentUserId, string visitorHash, DateTime nowUtc)
    {
        var since = nowUtc.AddDays(-MatchWindowDays);
        var views = await db.PlatformPageViews.AsNoTracking()
            .Where(v => v.VisitorHash == visitorHash && v.CreatedAt >= since && v.CreatedAt <= nowUtc)
            .OrderByDescending(v => v.CreatedAt)
            .ToListAsync();
        var chosen = views.FirstOrDefault(v => v.Source.Length > 0 || v.Medium.Length > 0 || v.Campaign.Length > 0 || v.ReferrerHost.Length > 0)
                     ?? views.FirstOrDefault();

        var host = chosen?.Host ?? string.Empty;
        var path = chosen?.Path ?? string.Empty;
        var referrer = chosen?.ReferrerHost ?? string.Empty;
        var source = chosen?.Source ?? string.Empty;
        var medium = chosen?.Medium ?? string.Empty;
        var campaign = chosen?.Campaign ?? string.Empty;
        var firstSeen = chosen?.CreatedAt;

        var updated = await db.PlatformSignupOrigins
            .Where(o => o.AgentUserId == agentUserId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Host, host)
                .SetProperty(o => o.Path, path)
                .SetProperty(o => o.ReferrerHost, referrer)
                .SetProperty(o => o.Source, source)
                .SetProperty(o => o.Medium, medium)
                .SetProperty(o => o.Campaign, campaign)
                .SetProperty(o => o.FirstSeenAt, firstSeen)
                .SetProperty(o => o.RecordedAt, nowUtc));
        if (updated == 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO `PlatformSignupOrigins` (`AgentUserId`, `Host`, `Path`, `ReferrerHost`, `Source`, `Medium`, `Campaign`, `FirstSeenAt`, `RecordedAt`)
VALUES ({agentUserId}, {host}, {path}, {referrer}, {source}, {medium}, {campaign}, {firstSeen}, {nowUtc})
ON DUPLICATE KEY UPDATE `Host` = VALUES(`Host`), `Path` = VALUES(`Path`), `ReferrerHost` = VALUES(`ReferrerHost`), `Source` = VALUES(`Source`),
    `Medium` = VALUES(`Medium`), `Campaign` = VALUES(`Campaign`), `FirstSeenAt` = VALUES(`FirstSeenAt`), `RecordedAt` = VALUES(`RecordedAt`)");
        }
    }

    public static async Task<PlatformVisitorReport> ReportAsync(IPRODbContext db, int days, DateTime nowUtc, string? zone = null)
    {
        var cutoff = nowUtc.AddDays(-days);
        var previousCutoff = cutoff.AddDays(-days);
        var period = db.PlatformPageViews.AsNoTracking().Where(v => v.CreatedAt >= cutoff && v.CreatedAt <= nowUtc);

        var totalViews = await period.CountAsync();
        var uniqueVisitors = await period.Select(v => v.VisitorHash).Distinct().CountAsync();
        var previousViews = await db.PlatformPageViews.AsNoTracking()
            .CountAsync(v => v.CreatedAt >= previousCutoff && v.CreatedAt < cutoff);

        // 517: a day is the platform's own day (Admin:TimeZone, Eastern when unset -- the clock the
        // SuperAdmin header shows), not the server's UTC day: at 8:42 p.m. in Toronto the report had
        // already started "Wed, Sep 23". Grouped here, as the rows are read, because the zone
        // conversion is not SQL (and the campaign label is computed).
        //
        // 683 (audit 2026-11-26, D01-17): the period is read ONCE and never held. It was loaded into memory twice
        // (every view's time and visitor, then every view's page and origin): a 90-day report after a script had
        // asked for the home page all week held millions of rows two times over. Each view is now counted as it
        // arrives and let go; what is kept is one count per day, page, host and origin, and the visitors seen in
        // each. The figures are the same.
        var byDay = new Dictionary<DateTime, Tally>();
        var pages = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var hosts = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var referrers = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var campaigns = new Dictionary<string, Tally>(StringComparer.Ordinal);
        var visitorNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var views = period
            .Select(v => new { v.CreatedAt, v.Path, v.Host, v.ReferrerHost, v.Source, v.Medium, v.Campaign, v.VisitorHash })
            .AsAsyncEnumerable();
        await foreach (var view in views)
        {
            // One string per visitor, however many of their rows are read.
            if (!visitorNames.TryGetValue(view.VisitorHash, out var visitor))
            {
                visitor = view.VisitorHash;
                visitorNames[visitor] = visitor;
            }
            AddView(byDay, AgentLocalTime.FromUtc(view.CreatedAt, zone).Date, visitor);
            AddView(pages, view.Path, visitor);
            AddView(hosts, view.Host, visitor);
            AddView(referrers, view.ReferrerHost.Length == 0 ? DirectLabel : view.ReferrerHost, visitor);
            AddView(campaigns, OriginLabel(view.Source, view.Medium, view.Campaign, view.ReferrerHost), visitor);
        }

        var daily = byDay
            .Select(d => new PlatformVisitorDay(d.Key, d.Value.Views, d.Value.Visitors.Count))
            .OrderBy(d => d.Date)
            .ToList();

        static List<PlatformVisitorBreakdown> Group(Dictionary<string, Tally> tallies) =>
            tallies
                .Select(t => new PlatformVisitorBreakdown(t.Key, t.Value.Views, t.Value.Visitors.Count))
                .OrderByDescending(b => b.Views).ThenBy(b => b.Label, StringComparer.Ordinal)
                .Take(25)
                .ToList();

        var byPage = Group(pages);
        var byHost = Group(hosts);
        var byReferrer = Group(referrers);
        var byCampaign = Group(campaigns);

        // 537: the origin is stored against the adviser who signed up, so the report can say WHO, not
        // only how many (the owner: "we know someone did but we dont know who it was"). The join to the
        // adviser drops no row, so the counts are what they were: an origin row cannot outlive its
        // adviser (the foreign key cascades, and AgentDataEraser removes it with the account). The
        // package is a left join, so an adviser whose plan row is gone is still named.
        var signups = await (
            from o in db.PlatformSignupOrigins.AsNoTracking()
            where o.RecordedAt >= cutoff && o.RecordedAt <= nowUtc
            join a in db.AgentUsers.AsNoTracking() on o.AgentUserId equals a.Id
            join p in db.BillingRules.AsNoTracking() on a.PackageId equals p.Id into packages
            from p in packages.DefaultIfEmpty()
            select new
            {
                o.AgentUserId, o.Source, o.Medium, o.Campaign, o.ReferrerHost, o.Host, o.Path, o.RecordedAt,
                a.FirstName, a.LastName, Company = a.CompanyName, a.Email,
                Package = p == null ? null : p.PackageName
            }).ToListAsync();
        var signupsByOrigin = signups
            .GroupBy(o => OriginLabel(o.Source, o.Medium, o.Campaign, o.ReferrerHost))
            .Select(g => new PlatformSignupCount(g.Key, g.Count(), g
                .OrderByDescending(o => o.RecordedAt)
                .Select(o => new PlatformSignup(
                    o.AgentUserId,
                    $"{o.FirstName} {o.LastName}".Trim(),
                    (o.Company ?? string.Empty).Trim(),
                    (o.Email ?? string.Empty).Trim(),
                    o.Package ?? string.Empty,
                    AgentLocalTime.FromUtc(o.RecordedAt, zone),
                    o.Host.Length == 0 ? string.Empty : o.Host + o.Path))
                .ToList()))
            .OrderByDescending(s => s.SignUps).ThenBy(s => s.Label, StringComparer.Ordinal)
            .ToList();

        return new PlatformVisitorReport
        {
            PeriodDays = days,
            TotalViews = totalViews,
            UniqueVisitors = uniqueVisitors,
            PreviousViews = previousViews,
            SignUps = signups.Count,
            SignUpsWithOrigin = signups.Count(o => o.Source.Length > 0 || o.Medium.Length > 0 || o.Campaign.Length > 0 || o.ReferrerHost.Length > 0),
            Daily = daily,
            ByPage = byPage,
            ByHost = byHost,
            ByReferrer = byReferrer,
            ByCampaign = byCampaign,
            SignUpsByOrigin = signupsByOrigin
        };
    }

    // 683 (D01-17): the views and the distinct visitors of one line of the report.
    private sealed class Tally
    {
        public int Views;
        public readonly HashSet<string> Visitors = new(StringComparer.Ordinal);
    }

    private static void AddView<TKey>(Dictionary<TKey, Tally> tallies, TKey key, string visitor) where TKey : notnull
    {
        if (!tallies.TryGetValue(key, out var tally)) tallies[key] = tally = new Tally();
        tally.Views++;
        tally.Visitors.Add(visitor);
    }

    private static string Host(string? value, int max) => Cut((value ?? string.Empty).Trim().Trim('.').ToLowerInvariant(), max);
    private static string Tag(string? value) => Cut((value ?? string.Empty).Trim().ToLowerInvariant(), 100);
    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];
}
