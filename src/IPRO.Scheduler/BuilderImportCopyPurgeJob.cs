using System.Diagnostics;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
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
// Never touched: one still waiting (Pending), an open look (Preview), a package that was put back (Restored: the
// decision does not name it), and a Discarded package with no ClosedAt (no date to count the 90 days from: it is
// left as it is, not guessed).
//
// Decision 68 (2026-12-14; TODO 633, second half). A package on the site (Applied) keeps its own copy (it is the
// record of what the site got) but loses the OTHER copy it holds: the site as it was before (SnapshotJson), kept so
// the previous site can be put back. That copy is emptied once the package has been on the site more than
// BuilderImportService.PutBackDays days (the same 90), counted from AppliedAt; a "Start the website again" record is
// such a row too. From then on the screens stop offering the put-back (BuilderImportService.PutBackableIdAsync) and
// RestoreAsync refuses with CopyGone. The first run empties every copy already older than that. An Applied row with
// no AppliedAt is left as it is.
//
// TODO 708 (decision 13: deleting a gallery deletes its photos). A package brought in, or a start-again, may have
// removed a photo gallery; its photos stayed because the kept copy names them. When the copy goes they go too,
// unless something still uses them (GalleryPhotos: asked after the copy is emptied, the gallery's own container
// only). Only for a copy that says so (SiteSnapshot.GalleryPhotosGoWithIt, written from 708 on): the photos of a
// copy made earlier stay in storage (TODO 705, the owner's word first). Any other picture only the copy named
// simply stops being held back by it (BlobReferences reads SnapshotJson), exactly as after a put-back.
//
// A little at a time: BatchRows rows an UPDATE, each its own short transaction, by rising Id so a run always moves
// on; the whole run stops after TimeBudget and the next night goes on. A failure is logged and ends the run; nothing
// else needs this job.
//
// 683 (TODO 738 (3)): the nightly SELECT no longer looks at the stored copy. Neither long column is indexed, so with
// the "still has a copy" test in it MySQL read both long values of every dropped row before it could test anything.
// The SELECT now reads short columns only, and the UPDATE asks "still has a copy" for the (at most BatchRows) rows it
// is handed. What follows from that: every run finds the already-emptied old rows again and walks their ids, BatchRows
// at a time; the UPDATE matches none of them, so nothing is written and they are not counted (the number returned is
// still "copies emptied"). That walk is cheap (ids only), ends because the Id only rises, and is inside TimeBudget
// too. Running the job twice still does no harm.
public class BuilderImportCopyPurgeJob
{
    public const int KeepDays = 90;
    public const int BatchRows = 100;
    public static readonly TimeSpan TimeBudget = TimeSpan.FromMinutes(2);

    private readonly IPRODbContext _db;
    private readonly IBlobStorageService _blob;
    private readonly ILogger<BuilderImportCopyPurgeJob> _logger;

    public BuilderImportCopyPurgeJob(IPRODbContext db, IBlobStorageService blob, ILogger<BuilderImportCopyPurgeJob> logger)
    {
        _db = db; _blob = blob; _logger = logger;
    }

    public static DateTime Cutoff(DateTime nowUtc) => nowUtc.AddDays(-KeepDays);

    // Returns how many copies were emptied: stored copies of dropped packages and closed looks, plus kept copies of
    // replaced sites (decision 68).
    public Task<int> RunAsync() => RunAsync(DateTime.UtcNow, TimeBudget);

    public async Task<int> RunAsync(DateTime nowUtc, TimeSpan budget)
    {
        var cutoff = Cutoff(nowUtc);
        var started = Stopwatch.GetTimestamp();
        var rows = 0;
        var replaced = 0;
        var photos = 0;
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
                // something did bring back in between keeps its copy. The copy itself is tested here and not in the
                // SELECT above (TODO 738 (3)): an already-emptied row is passed over and not counted.
                rows += await _db.WebsiteBuilderImports
                    .Where(i => ids.Contains(i.Id) && i.Status == WebsiteBuilderImportStatus.Discarded
                                && (i.TemplateJson != BuilderImportService.NoTemplate || i.AssetMapJson != BuilderImportService.NoImages))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(i => i.TemplateJson, BuilderImportService.NoTemplate)
                        .SetProperty(i => i.AssetMapJson, BuilderImportService.NoImages));
                if (ids.Count < BatchRows) break;
            }

            // Decision 68: the kept copy of the site each package on the site replaced, past its 90 days. The same
            // walk: short columns in the SELECT, "still has the copy" asked in the UPDATE, the status and the date
            // asked again there (a package put back in between is Restored and has cleared its copy itself).
            var replacedCutoff = nowUtc.AddDays(-BuilderImportService.PutBackDays);
            after = 0;
            while (finished)
            {
                if (Stopwatch.GetElapsedTime(started) >= budget) { finished = false; break; }
                var afterId = after;
                var applied = await _db.WebsiteBuilderImports.AsNoTracking()
                    .Where(i => i.Id > afterId
                                && i.Status == WebsiteBuilderImportStatus.Applied
                                && i.AppliedAt != null && i.AppliedAt < replacedCutoff)
                    .OrderBy(i => i.Id)
                    .Select(i => i.Id)
                    .Take(BatchRows)
                    .ToListAsync();
                if (applied.Count == 0) break;
                after = applied[^1];
                // One copy at a time (each is a whole site): read for the galleries it names (708), then emptied.
                var withCopy = await _db.WebsiteBuilderImports.AsNoTracking()
                    .Where(i => applied.Contains(i.Id) && i.Status == WebsiteBuilderImportStatus.Applied
                                && i.AppliedAt != null && i.AppliedAt < replacedCutoff && i.SnapshotJson != null)
                    .OrderBy(i => i.Id)
                    .Select(i => i.Id)
                    .ToListAsync();
                foreach (var id in withCopy)
                {
                    if (Stopwatch.GetElapsedTime(started) >= budget) { finished = false; break; }
                    var copy = await _db.WebsiteBuilderImports.AsNoTracking().Where(i => i.Id == id).Select(i => i.SnapshotJson).FirstOrDefaultAsync();
                    var galleryFiles = GalleryPhotos.Files(SiteSnapshot.FromJson(copy));
                    var emptied = await _db.WebsiteBuilderImports
                        .Where(i => i.Id == id && i.Status == WebsiteBuilderImportStatus.Applied
                                    && i.AppliedAt != null && i.AppliedAt < replacedCutoff && i.SnapshotJson != null)
                        .ExecuteUpdateAsync(s => s.SetProperty(i => i.SnapshotJson, (string?)null));
                    if (emptied != 1) continue;   // put back in between: the site has its galleries again
                    replaced++;
                    var gone = await GalleryPhotos.DeleteUnusedAsync(_db, _blob, galleryFiles, _logger,
                        $"The kept copy of the previous site was deleted after {BuilderImportService.PutBackDays} days (import {id})");
                    photos += gone.Deleted;
                }
                if (!finished) break;
                if (applied.Count < BatchRows) break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Builder copy clean-up stopped after emptying {Rows} stored copy(ies) of closed looks and of packages dropped before {Cutoff:yyyy-MM-dd}, and {Replaced} kept copy(ies) of replaced sites; the next run goes on.",
                rows, cutoff, replaced);
            return rows + replaced;
        }

        if (!finished)
        {
            _logger.LogWarning("Builder copy clean-up used its {Minutes} minutes: {Rows} stored copy(ies) emptied so far; the next run goes on.",
                budget.TotalMinutes, rows + replaced);
        }
        else if (rows > 0)
        {
            _logger.LogInformation("Builder copy clean-up: emptied the stored copy of {Rows} closed look(s) and package(s) dropped before {Cutoff:yyyy-MM-dd} ({Days} days).",
                rows, cutoff, KeepDays);
        }
        // A warning, so production's log keeps it (Information lines are not kept there): a put-back ended.
        if (replaced > 0)
        {
            _logger.LogWarning("Builder copy clean-up: deleted the kept copy of the previous site for {Replaced} package(s) on a site for more than {Days} days; those sites can no longer be put back in one step. {Photos} photo file(s) of galleries those packages had removed were deleted with them.",
                replaced, BuilderImportService.PutBackDays, photos);
        }
        return rows + replaced;
    }
}
