using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Utility;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using H = IPRO.IntegrationTests.SiteHandoverReturn572Tests;
using MemoryBlob = IPRO.IntegrationTests.BuilderImport571Tests.MemoryBlob;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 25, group B: the website builder's stored copies and starter content.
//   W09-06  decision 50 (2026-12-07): a closed look's stored copy goes at once; a dropped or withdrawn package's
//           after 90 days; the row that says who and when stays; a package on the site or waiting is not touched
//   A03-13  the starter page seeders ran again when their marker pages were deleted or re-addressed
//   W09-17  storage not answering during a hand-over is a 503 from the builder's door, not a 422
//   W09-14  the erasure job sent the shared key to any address, plain http included
//   W10-22, U01-17  dead files: HomeController.Error and its view, BannerSlider.cshtml, site.js's data-confirm
//           handler, TenantResolver.cs
//   W09-11  the Google callback's state checks (another adviser's, an expired, a tampered state) had no test
public class Batch25BuilderTests
{
    private const string Template = "{\"pages\":[{\"slug\":\"home\",\"title\":\"A whole site, kept as text\"}]}";
    private const string Images = "[{\"Ref\":\"assets/a.png\",\"Url\":\"https://blob.example.test/website-media/a.png\",\"MediaAssetId\":0,\"Created\":false,\"Sha256\":\"sha-a\",\"Bytes\":16}]";

    // ---------------------------------------------------------------- W09-06 (decision 50): a look

    [Fact]
    public async Task Closing_a_look_empties_its_stored_copy_at_once_and_keeps_the_line_that_says_who_and_when()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var site = (await H.SeedFittingSiteAsync(db, blob)).Site;
        var own = await blob.UploadAsync(new MemoryStream(H.Png(51)), "look-only.png", BuilderImportService.MediaContainer, "image/png", false);
        var now = DateTime.UtcNow;

        var look = Row(site, WebsiteBuilderImportStatus.Preview, null, WebsiteBuilderImportSources.Customer, WebsiteBuilderImportSources.LookFileName);
        look.AssetMapJson = JsonSerializer.Serialize(new List<BuilderImportService.StoredImage> { new("assets/look-only.png", own, 0, true, "sha-look-only", 16) });
        look.UploadedBy = "the adviser";
        look.CreatedAt = now.AddMinutes(-20);
        look.PreviewKey = new string('a', 48);
        look.PreviewKeyExpiresAt = now.AddMinutes(40);
        var waiting = Row(site, WebsiteBuilderImportStatus.Pending, null, WebsiteBuilderImportSources.Customer, WebsiteBuilderImportSources.SentFileName);
        db.AddRange(look, waiting);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var tracked = await db.WebsiteBuilderImports.SingleAsync(i => i.Id == look.Id);
        Assert.True(await BuilderImportService.DropPreviewAsync(db, blob, tracked));
        db.ChangeTracker.Clear();

        var closed = await db.WebsiteBuilderImports.AsNoTracking().SingleAsync(i => i.Id == look.Id);
        // The copy is gone: the site's text and the list of its pictures (the look's own file went with it).
        Assert.Equal(string.Empty, closed.TemplateJson);
        Assert.Equal("[]", closed.AssetMapJson);
        Assert.Empty(BuilderImportService.StoredImages(closed));
        Assert.Contains(own, blob.Deleted);
        // The line stays: what it was, whose, who made it, when, when it was closed, how large it was.
        Assert.Equal(WebsiteBuilderImportStatus.Discarded, closed.Status);
        Assert.NotNull(closed.ClosedAt);
        Assert.Equal((WebsiteBuilderImportSources.LookFileName, WebsiteBuilderImportSources.Customer, "the adviser", "Redesign", 3, 7),
            (closed.FileName, closed.Source, closed.UploadedBy, closed.TemplateName, closed.PageCount, closed.BlockCount));
        Assert.Equal(site.AgentUserId, closed.AgentUserId);
        Assert.True(Math.Abs((closed.CreatedAt - look.CreatedAt).TotalSeconds) < 1);

        // What is still waiting keeps everything.
        var kept = await db.WebsiteBuilderImports.AsNoTracking().SingleAsync(i => i.Id == waiting.Id);
        Assert.Equal((WebsiteBuilderImportStatus.Pending, Template, Images), (kept.Status, kept.TemplateJson, kept.AssetMapJson));
    }

    [Fact]
    public async Task A_look_whose_hour_is_over_is_emptied_by_the_ten_minute_job_and_a_dropped_package_keeps_its_copy_for_now()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var site = (await H.SeedFittingSiteAsync(db, blob)).Site;
        var now = DateTime.UtcNow;

        var stale = Row(site, WebsiteBuilderImportStatus.Preview, null, WebsiteBuilderImportSources.Customer, WebsiteBuilderImportSources.LookFileName);
        stale.AssetMapJson = "[]";
        stale.PreviewKey = new string('b', 48);
        stale.PreviewKeyExpiresAt = now.AddMinutes(-5);
        var waiting = Row(site, WebsiteBuilderImportStatus.Pending, null);
        waiting.AssetMapJson = "[]";
        db.AddRange(stale, waiting);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(1, await BuilderImportService.DropStalePreviewsAsync(db, blob, now));
        db.ChangeTracker.Clear();
        var closed = await db.WebsiteBuilderImports.AsNoTracking().SingleAsync(i => i.Id == stale.Id);
        Assert.Equal((WebsiteBuilderImportStatus.Discarded, string.Empty, "[]"), (closed.Status, closed.TemplateJson, closed.AssetMapJson));

        // A package that is dropped is not a look: its copy stays (for 90 days), with the day it was dropped.
        var tracked = await db.WebsiteBuilderImports.SingleAsync(i => i.Id == waiting.Id);
        Assert.True(await BuilderImportService.DiscardAsync(db, blob, tracked));
        db.ChangeTracker.Clear();
        var dropped = await db.WebsiteBuilderImports.AsNoTracking().SingleAsync(i => i.Id == waiting.Id);
        Assert.Equal((WebsiteBuilderImportStatus.Discarded, Template), (dropped.Status, dropped.TemplateJson));
        Assert.NotNull(dropped.ClosedAt);
        // And the nightly job leaves it alone the same day.
        Assert.Equal(0, await CopyPurge(db).RunAsync(DateTime.UtcNow, TimeSpan.FromMinutes(2)));
        Assert.Equal(Template, await db.WebsiteBuilderImports.AsNoTracking().Where(i => i.Id == waiting.Id).Select(i => i.TemplateJson).SingleAsync());
    }

    // ---------------------------------------------------------------- W09-06 (decision 50): the nightly job

    [Fact]
    public void The_stored_copy_of_a_dropped_package_is_kept_for_90_days()
    {
        Assert.Equal(90, BuilderImportCopyPurgeJob.KeepDays);
        var now = new DateTime(2027, 3, 15, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc), BuilderImportCopyPurgeJob.Cutoff(now));
    }

    [Fact]
    public async Task The_nightly_job_empties_only_packages_dropped_over_90_days_ago_and_closed_looks()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = (await H.SeedFittingSiteAsync(db, new MemoryBlob())).Site;
        var now = DateTime.UtcNow;
        var cutoff = BuilderImportCopyPurgeJob.Cutoff(now);
        const string customer = WebsiteBuilderImportSources.Customer;

        // Emptied: a package dropped 91 days ago (by staff), one withdrawn 91 days ago (the adviser's), and a look
        // closed yesterday that still has its copy (closed before looks were emptied as they close).
        var droppedLongAgo = Row(site, WebsiteBuilderImportStatus.Discarded, cutoff.AddDays(-1));
        var withdrawnLongAgo = Row(site, WebsiteBuilderImportStatus.Discarded, cutoff.AddDays(-1), customer, WebsiteBuilderImportSources.SentFileName);
        var closedLook = Row(site, WebsiteBuilderImportStatus.Discarded, now.AddDays(-1), customer, WebsiteBuilderImportSources.LookFileName);
        // Kept: dropped 89 days ago; dropped with no date (not guessed); a staff upload that only has a look's file
        // name; on the site; waiting; put back; an open look.
        var droppedLately = Row(site, WebsiteBuilderImportStatus.Discarded, cutoff.AddDays(1));
        var droppedNoDate = Row(site, WebsiteBuilderImportStatus.Discarded, null);
        var staffNamedLikeALook = Row(site, WebsiteBuilderImportStatus.Discarded, now.AddDays(-10), WebsiteBuilderImportSources.Staff, WebsiteBuilderImportSources.LookFileName);
        var onTheSite = Row(site, WebsiteBuilderImportStatus.Applied, null);
        onTheSite.AppliedAt = now.AddDays(-200);
        var waiting = Row(site, WebsiteBuilderImportStatus.Pending, null, customer, WebsiteBuilderImportSources.SentFileName);
        var putBack = Row(site, WebsiteBuilderImportStatus.Restored, now.AddDays(-200));
        var openLook = Row(site, WebsiteBuilderImportStatus.Preview, null, customer, WebsiteBuilderImportSources.LookFileName);
        openLook.PreviewKey = new string('c', 48);
        openLook.PreviewKeyExpiresAt = now.AddMinutes(30);
        var emptied = new[] { droppedLongAgo, withdrawnLongAgo, closedLook };
        var kept = new[] { droppedLately, droppedNoDate, staffNamedLikeALook, onTheSite, waiting, putBack, openLook };
        db.AddRange(emptied);
        db.AddRange(kept);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(3, await CopyPurge(db).RunAsync(now, TimeSpan.FromMinutes(2)));

        var rows = await db.WebsiteBuilderImports.AsNoTracking().ToDictionaryAsync(i => i.Id);
        foreach (var row in emptied)
        {
            Assert.Equal((string.Empty, "[]"), (rows[row.Id].TemplateJson, rows[row.Id].AssetMapJson));
            // The who-and-when line is as it was.
            Assert.Equal((row.Status, row.FileName, row.Source, "owner", "Redesign", 3, 7),
                (rows[row.Id].Status, rows[row.Id].FileName, rows[row.Id].Source, rows[row.Id].UploadedBy, rows[row.Id].TemplateName, rows[row.Id].PageCount, rows[row.Id].BlockCount));
            Assert.NotNull(rows[row.Id].ClosedAt);
            Assert.True(Math.Abs((rows[row.Id].ClosedAt!.Value - row.ClosedAt!.Value).TotalSeconds) < 1);
            Assert.True(Math.Abs((rows[row.Id].CreatedAt - row.CreatedAt).TotalSeconds) < 1);
        }
        foreach (var row in kept)
        {
            Assert.Equal((row.Status, Template, Images), (rows[row.Id].Status, rows[row.Id].TemplateJson, rows[row.Id].AssetMapJson));
        }

        // A second run finds nothing.
        Assert.Equal(0, await CopyPurge(db).RunAsync(now, TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public async Task The_nightly_job_works_through_more_rows_than_one_batch_and_stops_when_its_time_is_up()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = (await H.SeedFittingSiteAsync(db, new MemoryBlob())).Site;
        var now = DateTime.UtcNow;
        var count = BuilderImportCopyPurgeJob.BatchRows + 5;
        db.AddRange(Enumerable.Range(0, count).Select(_ => Row(site, WebsiteBuilderImportStatus.Discarded, now.AddDays(-120))));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // No time: nothing is touched, and nothing fails.
        Assert.Equal(0, await CopyPurge(db).RunAsync(now, TimeSpan.Zero));
        Assert.Equal(count, await db.WebsiteBuilderImports.CountAsync(i => i.TemplateJson != ""));

        Assert.Equal(count, await CopyPurge(db).RunAsync(now, TimeSpan.FromMinutes(2)));
        Assert.Equal(0, await db.WebsiteBuilderImports.CountAsync(i => i.TemplateJson != "" || i.AssetMapJson != "[]"));
        Assert.Equal(count, await db.WebsiteBuilderImports.CountAsync());
    }

    [Fact]
    public void The_nightly_job_is_on_the_schedule()
    {
        var program = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Program.cs"));
        Assert.Contains("RecurringJob.AddOrUpdate<BuilderImportCopyPurgeJob>(\"builder-import-copy-purge\", job => job.RunAsync(), \"30 8 * * *\");", program);
    }

    // ---------------------------------------------------------------- A03-13

    [Fact]
    public async Task Starter_pages_deleted_in_SuperAdmin_do_not_come_back_and_the_services_pages_stay_on()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterPagesAsync(db);
        Assert.Equal(new[] { WebsiteStarterContentSeeder.BaseStep, WebsiteStarterContentSeeder.GenericStep, WebsiteStarterContentSeeder.NavV2Step }, await RecordedStepsAsync(db));
        Assert.True(await db.WebsiteStarterPages.AnyAsync(p => p.Slug == "testimonials"));
        Assert.All(await db.WebsiteStarterPages.AsNoTracking().Where(p => p.Slug == "services").ToListAsync(), p => Assert.False(p.IsActive));

        // The owner deletes every Testimonials page and switches the Services pages back on.
        await DeletePagesAsync(db, await db.WebsiteStarterPages.Where(p => p.Slug == "testimonials").Select(p => p.Id).ToListAsync());
        await db.WebsiteStarterPages.Where(p => p.Slug == "services").ExecuteUpdateAsync(u => u.SetProperty(p => p.IsActive, true));
        var before = await PagesAsync(db);

        await SeedStarterPagesAsync(db);   // the next release

        Assert.Equal(before, await PagesAsync(db));
        Assert.False(await db.WebsiteStarterPages.AnyAsync(p => p.Slug == "testimonials"));
        var services = await db.WebsiteStarterPages.AsNoTracking().Where(p => p.Slug == "services").ToListAsync();
        Assert.NotEmpty(services);
        Assert.All(services, p => Assert.True(p.IsActive));
        // One Free Newsletter and one Request Meeting page for each business type, not two.
        foreach (var slug in new[] { "free-newsletter", "request-meeting" })
        {
            var perType = await db.WebsiteStarterPages.AsNoTracking().Where(p => p.Slug == slug).Select(p => p.BusinessType).ToListAsync();
            Assert.Equal(perType.Distinct().Count(), perType.Count);
        }
    }

    [Fact]
    public async Task A_deleted_generic_set_does_not_come_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterPagesAsync(db);
        const string generic = StarterBusinessTypes.Generic;
        Assert.Equal(6, await db.WebsiteStarterPages.CountAsync(p => p.BusinessType == generic));

        await DeletePagesAsync(db, await db.WebsiteStarterPages.Where(p => p.BusinessType == generic).Select(p => p.Id).ToListAsync());
        var before = await PagesAsync(db);

        await SeedStarterPagesAsync(db);

        Assert.Equal(before, await PagesAsync(db));
        Assert.False(await db.WebsiteStarterPages.AnyAsync(p => p.BusinessType == generic));
    }

    [Fact]
    public async Task With_every_starter_page_deleted_the_next_start_adds_none()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterPagesAsync(db);
        Assert.True(await db.WebsiteStarterPages.CountAsync() > 16);

        await DeletePagesAsync(db, await db.WebsiteStarterPages.Select(p => p.Id).ToListAsync());

        await SeedStarterPagesAsync(db);

        Assert.Equal(0, await db.WebsiteStarterPages.CountAsync());
        Assert.Equal(0, await db.WebsiteStarterBlocks.CountAsync());
    }

    [Fact]
    public async Task At_the_first_start_after_the_release_the_pages_there_are_recorded_as_they_stand()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterPagesAsync(db);
        // The database as the release finds it: every page, and nothing recorded. One page carries the owner's words.
        await db.SeededItems.Where(s => s.Kind == SeedLedger.FixUps).ExecuteDeleteAsync();
        await db.WebsiteStarterPages.Where(p => p.Slug == "about" && p.BusinessType == "Mortgage").ExecuteUpdateAsync(u => u.SetProperty(p => p.Title, "About our brokerage"));
        var before = await PagesAsync(db);
        Assert.Empty(await RecordedStepsAsync(db));

        await SeedStarterPagesAsync(db);

        Assert.Equal(before, await PagesAsync(db));
        Assert.Equal(new[] { WebsiteStarterContentSeeder.BaseStep, WebsiteStarterContentSeeder.GenericStep, WebsiteStarterContentSeeder.NavV2Step }, await RecordedStepsAsync(db));
        // And a start after that records nothing twice.
        await SeedStarterPagesAsync(db);
        Assert.Equal(3, (await RecordedStepsAsync(db)).Length);
    }

    // ---------------------------------------------------------------- W09-17

    [Fact]
    public async Task The_builders_door_answers_503_when_storage_does_not_answer_and_422_when_a_picture_is_missing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var seeded = await H.SeedFittingSiteAsync(db, blob);
        await BuilderBeta.SetAsync(db, seeded.Site.AgentUserId, enabled: true, adviserPublishes: false, "owner");
        var pass = await BuilderBeta.IssuePassAsync(db, seeded.Site, false, DateTime.UtcNow);
        var token = (await BuilderBeta.RedeemPassAsync(db, pass, DateTime.UtcNow)).Granted!.Token;
        db.ChangeTracker.Clear();

        // Storage is down: "try again in a minute", as when there is no storage at all. Nothing was handed over.
        var down = Assert.IsType<ObjectResult>(await Api(db, new FailingBlob(blob, 503), token).Handover());
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, down.StatusCode);
        Assert.Contains("Try again in a minute", JsonSerializer.Serialize(down.Value));
        Assert.DoesNotContain("page editor", JsonSerializer.Serialize(down.Value));
        Assert.False(await db.WebsiteBuilderHandovers.AnyAsync());
        db.ChangeTracker.Clear();

        // One picture that is not there is still the adviser's to replace: 422 with the picture named.
        blob.Files.Remove(seeded.LogoUrl);
        var missing = Assert.IsType<UnprocessableEntityObjectResult>(await Api(db, blob, token).Handover());
        Assert.Contains("Choose it again", JsonSerializer.Serialize(missing.Value));
        Assert.False(await db.WebsiteBuilderHandovers.AnyAsync());
    }

    // ---------------------------------------------------------------- W09-14

    [Theory]
    [InlineData("https://builder.example.test", true)]
    [InlineData("http://builder.example.test", false)]
    [InlineData("http://10.0.0.5:5310", false)]
    [InlineData("http://localhost:5310", true)]
    [InlineData("http://127.0.0.1:5310", true)]
    [InlineData("http://[::1]:5310", true)]
    [InlineData("http://localhost.evil.example.test", false)]
    [InlineData("http://127.0.0.1.evil.example.test", false)]
    [InlineData("ftp://builder.example.test", false)]
    public void The_erasure_job_sends_the_shared_key_over_https_or_to_this_computer_only(string address, bool sent)
    {
        Assert.Equal(sent, BuilderBetaJob.SendsKeySafely(new Uri(address)));
    }

    [Fact]
    public async Task An_erasure_is_not_sent_to_a_plain_http_builder_and_waits_until_the_address_is_https()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        db.BuilderTenantErasures.Add(new BuilderTenantErasure { Tenant = "t_batch25_tenant" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var builder = new CountingBuilder();
        await BetaJob(db, builder, "http://builder.example.test").RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(0, builder.Calls);
        var owed = await db.BuilderTenantErasures.AsNoTracking().SingleAsync();
        Assert.Equal((0, string.Empty), (owed.Attempts, owed.LastError));

        // The same erasure goes once the address says https.
        await BetaJob(db, builder, "https://builder.example.test").RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(1, builder.Calls);
        Assert.Equal("https", builder.LastScheme);
        Assert.False(await db.BuilderTenantErasures.AnyAsync());
    }

    // ---------------------------------------------------------------- W10-22, U01-17

    [Fact]
    public void The_dead_files_are_gone_and_nothing_names_them()
    {
        var root = RepoRoot();
        Assert.False(File.Exists(Path.Combine(root, "src", "IPRO.Utility", "TenantResolver.cs")), "TenantResolver.cs still exists");
        Assert.False(File.Exists(Path.Combine(root, "src", "IPRO.Web", "Views", "Home", "Error.cshtml")), "Views/Home/Error.cshtml still exists");
        Assert.False(File.Exists(Path.Combine(root, "src", "IPRO.Web", "Views", "Shared", "Components", "BannerSlider.cshtml")), "BannerSlider.cshtml still exists");
        Assert.Null(typeof(HomeController).GetMethod("Error"));
        Assert.DoesNotContain("data-confirm", File.ReadAllText(Path.Combine(root, "src", "IPRO.Web", "wwwroot", "js", "site.js")));

        // Nothing in the source names what was deleted, and no portal view or script carries a bare data-confirm
        // attribute that the deleted handler would have answered (data-confirm-message is the layout's own).
        var bareConfirm = new Regex(@"data-confirm(?![-\w])|dataset\.confirm\b");
        var named = new Regex(@"ITenantResolver|DomainTenantResolver|BannerSlider|""/Home/Error");   // the quoted path, as a redirect or an error handler would write it
        var offenders = new List<string>();
        foreach (var file in SourceFiles(Path.Combine(root, "src"), ".cs", ".cshtml", ".js"))
        {
            var text = File.ReadAllText(file);
            if (named.IsMatch(text)) offenders.Add(file + ": names a deleted file");
            if (file.Contains(Path.Combine("src", "IPRO.Web") + Path.DirectorySeparatorChar, StringComparison.Ordinal) && bareConfirm.IsMatch(text))
                offenders.Add(file + ": data-confirm has no handler any more (use class js-confirm-submit with data-confirm-message)");
        }
        Assert.True(offenders.Count == 0, string.Join("\n", offenders));
    }

    // ---------------------------------------------------------------- W09-11

    [Fact]
    public async Task Googles_callback_refuses_a_state_made_for_another_adviser()
    {
        var provider = new EphemeralDataProtectionProvider();
        var google = new RecordingGoogle();
        var controller = Calendar(google, provider, agentId: 71);

        var result = await controller.Callback("code", State(provider, $"72|{DateTime.UtcNow.Ticks}"), null);

        Assert.IsType<ForbidResult>(result);
        Assert.Equal(0, google.Exchanges);
    }

    [Fact]
    public async Task Googles_callback_sends_an_expired_state_back_to_the_profile_with_a_message()
    {
        var provider = new EphemeralDataProtectionProvider();
        var google = new RecordingGoogle();
        var controller = Calendar(google, provider, agentId: 71);

        var result = await controller.Callback("code", State(provider, $"71|{DateTime.UtcNow.AddMinutes(-11).Ticks}"), null);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(("Profile", "Account"), (redirect.ActionName, redirect.ControllerName));
        Assert.Equal("The Google Calendar connection request expired. Please try again.", controller.TempData["Error"]);
        Assert.Equal(0, google.Exchanges);

        // Another adviser's expired state is expired too: it never reaches the exchange either.
        var other = Calendar(google, provider, agentId: 71);
        Assert.IsType<RedirectToActionResult>(await other.Callback("code", State(provider, $"72|{DateTime.UtcNow.AddMinutes(-11).Ticks}"), null));
        Assert.Equal(0, google.Exchanges);
    }

    [Fact]
    public async Task Googles_callback_sends_a_tampered_or_unreadable_state_back_to_the_profile_with_a_message()
    {
        var provider = new EphemeralDataProtectionProvider();
        var google = new RecordingGoogle();
        var good = State(provider, $"71|{DateTime.UtcNow.Ticks}");
        var middle = good.Length / 2;
        var states = new string?[]
        {
            null,
            string.Empty,
            "not-a-state",
            $"71|{DateTime.UtcNow.Ticks}",                                                  // the plain text, never protected
            good[..middle] + (good[middle] == 'A' ? 'B' : 'A') + good[(middle + 1)..],      // one character changed
            good[..^4],                                                                     // cut short
            new EphemeralDataProtectionProvider().CreateProtector("IPRO.Web.GoogleCalendar.State.v1").Protect($"71|{DateTime.UtcNow.Ticks}"),   // another key
            provider.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1").Protect($"71|{DateTime.UtcNow.Ticks}"),                              // another purpose
            State(provider, "71"),                                                          // protected, but no time in it
            State(provider, "seventy-one|soon"),                                            // protected, but not numbers
        };

        foreach (var state in states)
        {
            var controller = Calendar(google, provider, agentId: 71);
            var redirect = Assert.IsType<RedirectToActionResult>(await controller.Callback("code", state, null));
            Assert.Equal(("Profile", "Account"), (redirect.ActionName, redirect.ControllerName));
            Assert.Equal("The Google Calendar connection request was invalid. Please try again.", controller.TempData["Error"]);
        }
        Assert.Equal(0, google.Exchanges);
    }

    [Fact]
    public async Task Googles_callback_takes_the_advisers_own_state_inside_its_ten_minutes()
    {
        var provider = new EphemeralDataProtectionProvider();
        var google = new RecordingGoogle();
        var controller = Calendar(google, provider, agentId: 71);

        // Nine minutes old and the adviser's own: the checks pass and Google is asked for the tokens. (The stand-in
        // answers without an account email, which ends the connect before anything is stored.)
        var result = await controller.Callback("code", State(provider, $"71|{DateTime.UtcNow.AddMinutes(-9).Ticks}"), null);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(1, google.Exchanges);
        Assert.Equal(GoogleCalendarController.AccountUnreadMessage, controller.TempData["Error"]);
    }

    // ---------------------------------------------------------------- helpers

    private static WebsiteBuilderImport Row(AgentWebsite site, string status, DateTime? closedAt,
        string source = WebsiteBuilderImportSources.Staff, string fileName = "package.zip") => new()
    {
        AgentUserId = site.AgentUserId, AgentWebsiteId = site.Id, Status = status, Source = source, FileName = fileName,
        PackageSha256 = new string('a', 64), TemplateName = "Redesign", Theme = "modern", PageCount = 3, BlockCount = 7,
        TemplateJson = Template, AssetMapJson = Images, UploadedBy = "owner",
        CreatedAt = DateTime.UtcNow.AddDays(-210), ClosedAt = closedAt
    };

    private static BuilderImportCopyPurgeJob CopyPurge(IPRODbContext db) => new(db, new MemoryBlob(), NullLogger<BuilderImportCopyPurgeJob>.Instance);

    private static async Task SeedStarterPagesAsync(IPRODbContext db)
    {
        await WebsiteStarterContentSeeder.SeedAsync(db);
        await WebsiteStarterContentSeeder.SeedNavV2AdditionsAsync(db);
        await WebsiteStarterContentSeeder.SeedGenericEditionAsync(db);
        db.ChangeTracker.Clear();
    }

    private static async Task DeletePagesAsync(IPRODbContext db, List<int> pageIds)
    {
        await db.WebsiteStarterBlocks.Where(b => pageIds.Contains(b.WebsiteStarterPageId)).ExecuteDeleteAsync();
        await db.WebsiteStarterPages.Where(p => pageIds.Contains(p.Id)).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
    }

    // Every starter page as "business type / address / title / on or off", in a fixed order.
    private static async Task<string[]> PagesAsync(IPRODbContext db) =>
        (await db.WebsiteStarterPages.AsNoTracking().Select(p => new { p.Id, p.BusinessType, p.Slug, p.Title, p.IsActive }).ToListAsync())
        .OrderBy(p => p.Id)
        .Select(p => $"{p.Id}: {p.BusinessType} / {p.Slug} / {p.Title} / {(p.IsActive ? "on" : "off")}")
        .ToArray();

    private static async Task<string[]> RecordedStepsAsync(IPRODbContext db) =>
        (await db.SeededItems.AsNoTracking().Where(s => s.Kind == SeedLedger.FixUps).Select(s => s.SeedKey).ToListAsync())
        .Where(k => k.StartsWith("starter-pages.", StringComparison.Ordinal))
        .OrderBy(k => k, StringComparer.Ordinal)
        .ToArray();

    // The builder's server at iPro's door, as BuilderBeta585Tests builds it, with every feature granted.
    private static BuilderApiController Api(IPRODbContext db, IBlobStorageService blob, string bearer)
    {
        var services = new ServiceCollection().AddSingleton(blob).BuildServiceProvider();
        var controller = new BuilderApiController(db, new GrantAll(), BuilderConfiguration("https://builder.example.test"), services,
            new WebRoot(), NullLogger<BuilderApiController>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer " + bearer;
        context.Request.Headers[BuilderApiController.ServiceKeyHeader] = ServiceKey;
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        return controller;
    }

    private const string ServiceKey = "service-key-for-tests-0123456789abcdef";

    private static IConfiguration BuilderConfiguration(string builderAddress) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["App:BaseUrl"] = "https://portal.example.test/",
        ["Builder:BaseUrl"] = builderAddress,
        ["Builder:ServiceKey"] = ServiceKey
    }).Build();

    private static BuilderBetaJob BetaJob(IPRODbContext db, CountingBuilder builder, string builderAddress) =>
        new(db, new MemoryBlob(), new OneClient(builder), BuilderConfiguration(builderAddress), NullLogger<BuilderBetaJob>.Instance);

    private static GoogleCalendarController Calendar(IGoogleCalendarService google, IDataProtectionProvider provider, int agentId)
    {
        // No database: none of the state checks reads one, and a state that fails them must never get that far.
        var controller = new GoogleCalendarController(null!, google, new GrantAll(), new ConfigurationBuilder().Build(), provider);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(context, new H.NullTempData());
        return controller;
    }

    private static string State(IDataProtectionProvider provider, string payload) =>
        provider.CreateProtector("IPRO.Web.GoogleCalendar.State.v1").Protect(payload);

    private static IEnumerable<string> SourceFiles(string folder, params string[] extensions)
    {
        var skip = new[] { Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar,
            Path.DirectorySeparatorChar + "lib" + Path.DirectorySeparatorChar, Path.DirectorySeparatorChar + "node_modules" + Path.DirectorySeparatorChar,
            Path.DirectorySeparatorChar + "publish" + Path.DirectorySeparatorChar };   // a local publish folder is git-ignored
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Where(f => !skip.Any(s => f.Contains(s, StringComparison.OrdinalIgnoreCase)))
            .Where(f => !f.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase));
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    // Storage that answers every read with an error of the given status (503: it is down).
    private sealed class FailingBlob : IBlobStorageService
    {
        private readonly IBlobStorageService _inner;
        private readonly int _status;

        public FailingBlob(IBlobStorageService inner, int status)
        {
            _inner = inner;
            _status = status;
        }

        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) =>
            _inner.UploadAsync(fileStream, fileName, containerName, contentType, isPrivate);
        public Task<bool> DeleteAsync(string blobUrl) => _inner.DeleteAsync(blobUrl);
        public Task<Stream?> DownloadAsync(string blobUrl) =>
            Task.FromException<Stream?>(new Azure.RequestFailedException(_status, "storage answered " + _status));
        public Task<List<string>> ListAsync(string containerName) => _inner.ListAsync(containerName);
        public string GetPublicUrl(string containerName, string fileName) => _inner.GetPublicUrl(containerName, fileName);
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => _inner.EnsureContainerAccessAsync(containerName, isPrivate);
    }

    // The builder's server: counts what it is sent and answers 200.
    private sealed class CountingBuilder : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string LastScheme { get; private set; } = string.Empty;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastScheme = request.RequestUri!.Scheme;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"erased\":true}", System.Text.Encoding.UTF8, "application/json")   // X04-01
            });
        }
    }

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    // Google, counting the token exchanges asked of it; it answers without an account email.
    private sealed class RecordingGoogle : IGoogleCalendarService
    {
        public int Exchanges { get; private set; }

        public Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri)
        {
            Exchanges++;
            return Task.FromResult(new GoogleTokenResult("access-25", "refresh-25", DateTime.UtcNow.AddHours(1), string.Empty));
        }

        public string BuildAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<(string AccessToken, DateTime ExpiresAt)> RefreshAccessTokenAsync(string refreshToken) => throw new NotSupportedException();
        public Task<GoogleEventListResult> ListEventsAsync(string accessToken, string calendarId, string? syncToken) => throw new NotSupportedException();
        public Task<string> CreateEventAsync(string accessToken, string calendarId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => throw new NotSupportedException();
        public Task UpdateEventAsync(string accessToken, string calendarId, string googleEventId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => throw new NotSupportedException();
        public Task DeleteEventAsync(string accessToken, string calendarId, string googleEventId) => throw new NotSupportedException();
        public Task RevokeTokenAsync(string token) => Task.CompletedTask;
    }

    private sealed class GrantAll : IPRO.Business.Interfaces.IPackageEntitlementService
    {
        public Task<IPRO.Business.Interfaces.PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new IPRO.Business.Interfaces.PackageFeatureAccess { FeatureCode = featureCode, IsIncluded = true, LimitValue = 50 });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(true);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.Distinct().ToDictionary(a => a, _ => true));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    private sealed class WebRoot : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = Path.Combine(Path.GetTempPath(), "ipro-batch25-webroot");
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "IPRO.Web";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Production";
    }
}
