using System.Diagnostics;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// Decision 50 (2026-12-07; 683, audit 2026-11-26, W09-06). Every package and every "See it on my site" look from the
// website builder is kept in WebsiteBuilderImports with a whole copy of the site (TemplateJson) and its list of
// pictures (AssetMapJson). A dropped one only had its status set to Discarded: the copy stayed for good, and nothing
// reads it again (only a waiting package or an open look can be shown or brought in).
//
// Once a night the stored copy is emptied, and the row itself (who sent it, when, when it was dropped, its counts)
// stays, for:
//   - a dropped or withdrawn package: Status Discarded with ClosedAt more than KeepDays days ago. "Dropped" is
//     BuilderImportService.DiscardAsync by the adviser or by iPro's staff; "withdrawn" is the same call made when a
//     newer send or a new opening of the builder replaces a waiting package. Both leave Discarded and ClosedAt.
//   - a closed look that still has its copy: Status Discarded and stored as the adviser's look
//     (WebsiteBuilderImportSources.LookFileName). BuilderImportService.DropPreviewAsync empties a look as it closes
//     it; this catches the looks closed before that was so, whatever their age.
// Never touched: a package on the site (Applied), one still waiting (Pending), an open look (Preview), a package that
// was put back (Restored: the decision does not name it), and a Discarded package with no ClosedAt (no date to count
// the 90 days from: it is left as it is, not guessed).
//
// A little at a time: BatchRows rows an UPDATE, each its own short transaction, by rising Id so a run always moves
// on; the whole run stops after TimeBudget and the next night goes on. Running it twice does no harm: an emptied row
// is not found again. A failure is logged and ends the run; nothing else needs this job.
public class BuilderImportCopyPurgeJob
{
    public const int KeepDays = 90;
    public const int BatchRows = 100;
    public static readonly TimeSpan TimeBudget = TimeSpan.FromMinutes(2);

    private readonly IPRODbContext _db;
    private readonly ILogger<BuilderImportCopyPurgeJob> _logger;

    public BuilderImportCopyPurgeJob(IPRODbContext db, ILogger<BuilderImportCopyPurgeJob> logger)
    {
        _db = db; _logger = logger;
    }

    public static DateTime Cutoff(DateTime nowUtc) => nowUtc.AddDays(-KeepDays);

    // Returns how many rows had their stored copy emptied.
    public Task<int> RunAsync() => RunAsync(DateTime.UtcNow, TimeBudget);

    public async Task<int> RunAsync(DateTime nowUtc, TimeSpan budget)
    {
        var cutoff = Cutoff(nowUtc);
        var started = Stopwatch.GetTimestamp();
        var rows = 0;
        var finished = true;
        var after = 0;
        try
        {
            while (true)
            {
                if (Stopwatch.GetElapsedTime(started) >= budget) { finished = false; break; }
                var afterId = after;
                var ids = await _db.WebsiteBuilderImports.AsNoTracking()
                    .Where(i => i.Id > afterId
                                && i.Status == WebsiteBuilderImportStatus.Discarded
                                && (i.TemplateJson != BuilderImportService.NoTemplate || i.AssetMapJson != BuilderImportService.NoImages)
                                && ((i.Source == WebsiteBuilderImportSources.Customer && i.FileName == WebsiteBuilderImportSources.LookFileName)
                                    || (i.ClosedAt != null && i.ClosedAt < cutoff)))
                    .OrderBy(i => i.Id)
                    .Select(i => i.Id)
                    .Take(BatchRows)
                    .ToListAsync();
                if (ids.Count == 0) break;
                after = ids[^1];
                // Discarded is an end state (nothing brings a dropped package or a closed look back), so the rows
                // just read are still the ones to empty; the status is asked again all the same, so a row that
                // something did bring back in between keeps its copy.
                rows += await _db.WebsiteBuilderImports
                    .Where(i => ids.Contains(i.Id) && i.Status == WebsiteBuilderImportStatus.Discarded)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(i => i.TemplateJson, BuilderImportService.NoTemplate)
                        .SetProperty(i => i.AssetMapJson, BuilderImportService.NoImages));
                if (ids.Count < BatchRows) break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Builder copy clean-up stopped after emptying {Rows} stored copy(ies) of closed looks and of packages dropped before {Cutoff:yyyy-MM-dd}; the next run goes on.",
                rows, cutoff);
            return rows;
        }

        if (!finished)
        {
            _logger.LogWarning("Builder copy clean-up used its {Minutes} minutes: {Rows} stored copy(ies) emptied so far; the next run goes on.",
                budget.TotalMinutes, rows);
        }
        else if (rows > 0)
        {
            _logger.LogInformation("Builder copy clean-up: emptied the stored copy of {Rows} closed look(s) and package(s) dropped before {Cutoff:yyyy-MM-dd} ({Days} days).",
                rows, cutoff, KeepDays);
        }
        return rows;
    }
}
