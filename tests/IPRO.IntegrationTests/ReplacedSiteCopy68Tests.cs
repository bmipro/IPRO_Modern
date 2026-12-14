using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Scheduler;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using H = IPRO.IntegrationTests.SiteHandoverReturn572Tests;
using MemoryBlob = IPRO.IntegrationTests.BuilderImport571Tests.MemoryBlob;

namespace IPRO.IntegrationTests;

// Decision 68 (2026-12-14; TODO 633, second half): the kept copy of the site a package replaced
// (WebsiteBuilderImports.SnapshotJson on an Applied row) is deleted 90 days after the package went on. The row
// and the package's own copy stay; the screens stop offering the put-back and say until when it is there.
public class ReplacedSiteCopy68Tests
{
    private const string Template = "{\"pages\":[{\"slug\":\"home\",\"title\":\"The package's own copy\"}]}";
    private const string Images = "[]";
    private const string Snapshot = "{\"Pages\":[]}";

    [Fact]
    public void The_last_day_a_put_back_is_sure_to_be_there_is_the_day_before_the_nightly_run_that_deletes_it()
    {
        Assert.Equal(90, BuilderImportService.PutBackDays);
        Assert.Equal(BuilderImportCopyPurgeJob.KeepDays, BuilderImportService.PutBackDays);
        // On at noon UTC on October 3: the 90 days are over at noon on January 1, the run of January 2 deletes it.
        Assert.Equal(new DateTime(2027, 1, 1), BuilderImportService.PutBackLastDay(new DateTime(2026, 10, 3, 12, 0, 0, DateTimeKind.Utc)));
        // On at 08:00 UTC: the 90 days are over half an hour before the run of January 1, which deletes it.
        Assert.Equal(new DateTime(2026, 12, 31), BuilderImportService.PutBackLastDay(new DateTime(2026, 10, 3, 8, 0, 0, DateTimeKind.Utc)));
        // On at 08:30 UTC exactly: that run's cutoff is not yet past it, so the next night's run does it.
        Assert.Equal(new DateTime(2027, 1, 1), BuilderImportService.PutBackLastDay(new DateTime(2026, 10, 3, 8, 30, 0, DateTimeKind.Utc)));

        // The hour the screens count from is the hour the job really runs at.
        var program = File.ReadAllText(Path.Combine(Lock583.RepoRoot(), "src", "IPRO.Web", "Program.cs"));
        Assert.Contains("RecurringJob.AddOrUpdate<BuilderImportCopyPurgeJob>(\"builder-import-copy-purge\", job => job.RunAsync(), \"30 8 * * *\");", program);
        Assert.Equal(new TimeSpan(8, 30, 0), BuilderImportService.NightlyPurgeAtUtc);
    }

    [Fact]
    public async Task The_nightly_job_deletes_the_kept_copy_of_a_site_replaced_over_90_days_ago_and_nothing_else()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = (await H.SeedFittingSiteAsync(db, new MemoryBlob())).Site;
        var now = DateTime.UtcNow;

        // Deleted: on the site 91 days and 200 days (the first run takes every older one), a start-again too.
        var old = Applied(site, now.AddDays(-91));
        var older = Applied(site, now.AddDays(-200));
        var startedAgain = Applied(site, now.AddDays(-120));
        startedAgain.PackageSha256 = SiteStartAgainService.StartAgainMarker;
        // Kept: on the site 89 days; on the site with no date (not guessed).
        var recent = Applied(site, now.AddDays(-89));
        var noDate = Applied(site, null);
        db.AddRange(old, older, startedAgain, recent, noDate);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var job = new BuilderImportCopyPurgeJob(db, new MemoryBlob(), NullLogger<BuilderImportCopyPurgeJob>.Instance);
        Assert.Equal(3, await job.RunAsync(now, TimeSpan.FromMinutes(2)));

        var rows = await db.WebsiteBuilderImports.AsNoTracking().ToDictionaryAsync(i => i.Id);
        foreach (var row in new[] { old, older, startedAgain })
        {
            Assert.Null(rows[row.Id].SnapshotJson);
            // The package is still on the site, with its own copy and its who-and-when line.
            Assert.Equal((WebsiteBuilderImportStatus.Applied, Template, Images, "owner", 3, 7),
                (rows[row.Id].Status, rows[row.Id].TemplateJson, rows[row.Id].AssetMapJson, rows[row.Id].AppliedBy, rows[row.Id].PageCount, rows[row.Id].BlockCount));
            Assert.NotNull(rows[row.Id].AppliedAt);
        }
        Assert.Equal(Snapshot, rows[recent.Id].SnapshotJson);
        Assert.Equal(Snapshot, rows[noDate.Id].SnapshotJson);

        // The next night finds nothing more.
        Assert.Equal(0, await job.RunAsync(now, TimeSpan.FromMinutes(2)));
        // No time at all: nothing is touched and nothing fails.
        Assert.Equal(0, await job.RunAsync(now.AddDays(5), TimeSpan.Zero));
        Assert.Equal(Snapshot, await db.WebsiteBuilderImports.AsNoTracking().Where(i => i.Id == recent.Id).Select(i => i.SnapshotJson).SingleAsync());
    }

    [Fact]
    public async Task Once_the_kept_copy_is_deleted_no_screen_offers_the_put_back_and_a_put_back_is_refused_in_plain_words()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = (await H.SeedFittingSiteAsync(db, new MemoryBlob())).Site;
        var now = DateTime.UtcNow;
        var pagesBefore = await db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == site.Id).OrderBy(p => p.Id).Select(p => p.Slug).ToListAsync();

        var package = Applied(site, now.AddDays(-89));
        package.Source = WebsiteBuilderImportSources.Customer;
        db.Add(package);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Inside the 90 days: offered to the adviser and to iPro's staff.
        Assert.Equal(package.Id, await BuilderImportService.PutBackableIdAsync(db, site.Id));
        Assert.Equal(package.Id, (await BuilderBeta.StateAsync(db, site, now)).PutBack?.Id);

        // Three days on, the nightly job deletes the copy.
        var later = now.AddDays(3);
        Assert.Equal(1, await new BuilderImportCopyPurgeJob(db, new MemoryBlob(), NullLogger<BuilderImportCopyPurgeJob>.Instance).RunAsync(later, TimeSpan.FromMinutes(2)));
        db.ChangeTracker.Clear();

        Assert.Null(await BuilderImportService.PutBackableIdAsync(db, site.Id));
        Assert.Null((await BuilderBeta.StateAsync(db, site, later)).PutBack);
        Assert.Null(await SiteStartAgainService.PutBackableAsync(db, site.Id));
        // The package is still the one on the site.
        Assert.Equal(package.Id, await BuilderImportService.LatestAppliedIdAsync(db, site.Id));

        // A put-back posted from a page left open is refused, says why, and changes nothing.
        var row = await db.WebsiteBuilderImports.FirstAsync(i => i.Id == package.Id);
        var result = await BuilderImportService.RestoreAsync(db, row, new MemoryBlob());
        Assert.False(result.Ok);
        Assert.Equal(BuilderImportService.CopyGone, Assert.Single(result.Problems));
        Assert.Contains("90 days", BuilderImportService.CopyGone);
        db.ChangeTracker.Clear();
        Assert.Equal(WebsiteBuilderImportStatus.Applied, await db.WebsiteBuilderImports.AsNoTracking().Where(i => i.Id == package.Id).Select(i => i.Status).SingleAsync());
        Assert.Equal(pagesBefore, await db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == site.Id).OrderBy(p => p.Id).Select(p => p.Slug).ToListAsync());
    }

    [Fact]
    public void The_screens_that_offer_the_put_back_ask_whether_the_copy_is_still_there_and_show_its_last_day()
    {
        Assert.Contains("BuilderImportService.PutBackableIdAsync(db, site.Id)", Lock583.Read(@"src\IPRO.Business\SiteImport\BuilderBeta.cs"));
        Assert.Contains("BuilderImportService.PutBackableIdAsync(db, websiteId)", Lock583.Read(@"src\IPRO.Business\SiteImport\SiteStartAgainService.cs"));
        Assert.Contains("BuilderImportService.PutBackableIdAsync(_db, site.Id)", Lock583.Read(@"src\IPRO.Admin\Controllers\BuilderImportsController.cs"));
        Assert.Contains("BuilderImportService.PutBackLastDay(wentOn)", Lock583.Read(@"src\IPRO.Web\Views\Website\_BuilderBetaCard.cshtml"));
        Assert.Contains("BuilderImportService.PutBackLastDay(wentOn)", Lock583.Read(@"src\IPRO.Admin\Views\BuilderImports\Index.cshtml"));
        Assert.Contains("BuilderImportService.PutBackLastDay(startedAgain.AppliedAt.Value)", Lock583.Read(@"src\IPRO.Admin\Views\Agents\Details.cshtml"));
    }

    private static WebsiteBuilderImport Applied(AgentWebsite site, DateTime? appliedAt) => new()
    {
        AgentUserId = site.AgentUserId, AgentWebsiteId = site.Id, Status = WebsiteBuilderImportStatus.Applied, FileName = "package.zip",
        PackageSha256 = new string('a', 64), TemplateName = "Redesign", Theme = "modern", PageCount = 3, BlockCount = 7,
        TemplateJson = Template, AssetMapJson = Images, SnapshotJson = Snapshot, UploadedBy = "owner", AppliedBy = "owner",
        CreatedAt = DateTime.UtcNow.AddDays(-210), AppliedAt = appliedAt
    };
}
