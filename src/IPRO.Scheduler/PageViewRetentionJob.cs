using System.Diagnostics;
using IPRO.DataAccess;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// 683 (audit 2026-11-26, W07-06; the owner 2026-12-01: "13 months"). Every view of an adviser's public page
// (WebsitePageViews) and of iPro's own public pages (PlatformPageViews) was kept for ever; nothing deleted a row
// but the erasure of a whole account. Once a night the rows older than KeepMonths months are removed. The
// analytics pages read at most the last 180 days, so nothing they show changes; what goes is gone for good.
//
// A little at a time, so that a first run with a great deal to remove does not hold a table for minutes:
//   - each DELETE takes at most BatchRows rows and is its own short transaction;
//   - WebsitePageViews has no index on CreatedAt alone, so it is cleared website by website through
//     IX_WebsitePageViews_AgentWebsiteId_CreatedAt (every row belongs to a website: the foreign key cascades);
//     PlatformPageViews is cleared through IX_PlatformPageViews_CreatedAt;
//   - the whole run stops after TimeBudget, and the next night goes on where this one stopped.
// A failure is logged and ends the run; nothing here is needed by anything else.
public class PageViewRetentionJob
{
    public const int KeepMonths = 13;
    public const int BatchRows = 2000;
    public static readonly TimeSpan TimeBudget = TimeSpan.FromMinutes(3);

    private readonly IPRODbContext _db;
    private readonly ILogger<PageViewRetentionJob> _logger;

    public PageViewRetentionJob(IPRODbContext db, ILogger<PageViewRetentionJob> logger)
    {
        _db = db; _logger = logger;
    }

    public static DateTime Cutoff(DateTime nowUtc) => nowUtc.AddMonths(-KeepMonths);

    // Returns how many rows were removed.
    public Task<int> RunAsync() => RunAsync(DateTime.UtcNow, TimeBudget);

    public async Task<int> RunAsync(DateTime nowUtc, TimeSpan budget)
    {
        var cutoff = Cutoff(nowUtc);
        var started = Stopwatch.GetTimestamp();
        bool OutOfTime() => Stopwatch.GetElapsedTime(started) >= budget;
        var siteRows = 0;
        var platformRows = 0;
        var finished = true;
        try
        {
            // iPro's own pages first: one table, one index, usually the smaller job.
            while (true)
            {
                if (OutOfTime()) { finished = false; break; }
                var removed = await _db.Database.ExecuteSqlRawAsync(
                    $"DELETE FROM `PlatformPageViews` WHERE `CreatedAt` < {{0}} LIMIT {BatchRows}", cutoff);
                platformRows += removed;
                if (removed < BatchRows) break;
            }

            // The advisers' sites, one website at a time. A website with nothing that old costs one index look.
            var websiteIds = finished
                ? await _db.AgentWebsites.AsNoTracking().OrderBy(w => w.Id).Select(w => w.Id).ToListAsync()
                : new List<int>();
            foreach (var websiteId in websiteIds)
            {
                while (true)
                {
                    if (OutOfTime()) { finished = false; break; }
                    var removed = await _db.Database.ExecuteSqlRawAsync(
                        $"DELETE FROM `WebsitePageViews` WHERE `AgentWebsiteId` = {{0}} AND `CreatedAt` < {{1}} LIMIT {BatchRows}", websiteId, cutoff);
                    siteRows += removed;
                    if (removed < BatchRows) break;
                }
                if (!finished) break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Page-view retention stopped after removing {SiteRows} website and {PlatformRows} platform page view(s) older than {Cutoff:yyyy-MM-dd}; the next run goes on.",
                siteRows, platformRows, cutoff);
            return siteRows + platformRows;
        }

        if (!finished)
        {
            _logger.LogWarning("Page-view retention used its {Minutes} minutes: {SiteRows} website and {PlatformRows} platform page view(s) older than {Cutoff:yyyy-MM-dd} removed so far; the next run goes on.",
                budget.TotalMinutes, siteRows, platformRows, cutoff);
        }
        else if (siteRows + platformRows > 0)
        {
            _logger.LogInformation("Page-view retention: removed {SiteRows} website and {PlatformRows} platform page view(s) older than {Cutoff:yyyy-MM-dd} ({Months} months).",
                siteRows, platformRows, cutoff, KeepMonths);
        }
        return siteRows + platformRows;
    }
}
