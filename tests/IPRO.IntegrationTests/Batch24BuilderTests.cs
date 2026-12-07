using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using IPRO.Admin.Models;
using IPRO.Business.Services;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Xunit;
using H = IPRO.IntegrationTests.SiteHandoverReturn572Tests;
using MemoryBlob = IPRO.IntegrationTests.BuilderImport571Tests.MemoryBlob;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 24, group E: the website builder's hand-over and import, pictures, SuperAdmin's
// template screens and the shared services.
//   W09-02  dropping a look or a package loaded every other package of the site whole
//   W09-05  the adviser's review never named a section that publishing removes
//   W09-07  a logo set in iPro after the builder was opened was removed or put back by the publish
//   W09-12  the pixel cap let through a JPEG whose header has a TEM marker before its frame header
//   W09-14  Builder:BaseUrl could be plain http anywhere
//   W09-16  My Website offered "Continue my draft" after an opening that was refused
//   W09-17  storage not answering during a hand-over told the adviser to choose every picture again
//   W11-07  the 40-megapixel cap refused large phone JPEGs that are read already made smaller (baseline ones
//           only: a progressive JPEG is held at its full size, so it keeps the cap)
//   A03-17  the template screens loaded every adviser, website and package as tracked rows
//   L01-19  a send's audience was stored without being checked
//   U01-17  IsAdminDomain was true for any host that began "admin."
//   U01-19, L01-25  the Utility and Business projects referenced Hangfire and used none of it
public class Batch24BuilderTests
{
    // ---------------------------------------------------------------- W09-02

    [Fact]
    public async Task Dropping_a_look_loads_no_other_package_of_the_site_but_the_one_that_inherits_a_picture()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var site = (await H.SeedFittingSiteAsync(db, blob)).Site;
        var shared = await blob.UploadAsync(new MemoryStream(H.Png(31)), "shared.png", BuilderImportService.MediaContainer, "image/png", false);
        var alone = await blob.UploadAsync(new MemoryStream(H.Png(32)), "alone.png", BuilderImportService.MediaContainer, "image/png", false);
        var now = DateTime.UtcNow;

        string Map(params BuilderImportService.StoredImage[] images) => JsonSerializer.Serialize(images.ToList());
        WebsiteBuilderImport Row(string status, string map) => new()
        {
            AgentUserId = site.AgentUserId, AgentWebsiteId = site.Id, Status = status, FileName = "package.zip",
            TemplateJson = new string('x', 4000), AssetMapJson = map, CreatedAt = now,
            SnapshotJson = status == WebsiteBuilderImportStatus.Applied ? "{\"Pages\":[]}" : null,
            AppliedAt = status == WebsiteBuilderImportStatus.Applied ? now : null
        };

        // Three packages that went onto the site, one still waiting that links the same picture as the look, and the look.
        var applied = new[] { Row(WebsiteBuilderImportStatus.Applied, "[]"), Row(WebsiteBuilderImportStatus.Applied, "[]"), Row(WebsiteBuilderImportStatus.Applied, "[]") };
        var heir = Row(WebsiteBuilderImportStatus.Pending, Map(new BuilderImportService.StoredImage("assets/shared.png", shared, 0, false, "sha-shared", 16)));
        var look = Row(WebsiteBuilderImportStatus.Preview, Map(
            new BuilderImportService.StoredImage("assets/shared.png", shared, 0, true, "sha-shared", 16),
            new BuilderImportService.StoredImage("assets/alone.png", alone, 0, true, "sha-alone", 16)));
        look.PreviewKey = new string('a', 48);
        look.PreviewKeyExpiresAt = now.AddHours(1);
        db.AddRange(applied);
        db.AddRange(heir, look);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var tracked = await db.WebsiteBuilderImports.SingleAsync(i => i.Id == look.Id);
        Assert.True(await BuilderImportService.DropPreviewAsync(db, blob, tracked));

        // Only the look and the package that inherits its picture were ever loaded as rows: not the three on the site.
        var loaded = db.ChangeTracker.Entries<WebsiteBuilderImport>().Select(e => e.Entity.Id).OrderBy(id => id).ToList();
        Assert.Equal(new[] { heir.Id, look.Id }.OrderBy(id => id), loaded);

        // The picture nothing else links is deleted; the shared one becomes the waiting package's own.
        Assert.Contains(alone, blob.Deleted);
        Assert.DoesNotContain(shared, blob.Deleted);
        db.ChangeTracker.Clear();
        var inherited = BuilderImportService.StoredImages(await db.WebsiteBuilderImports.AsNoTracking().SingleAsync(i => i.Id == heir.Id));
        Assert.True(Assert.Single(inherited).Created);
        Assert.Equal(WebsiteBuilderImportStatus.Discarded, (await db.WebsiteBuilderImports.AsNoTracking().SingleAsync(i => i.Id == look.Id)).Status);
    }

    // ---------------------------------------------------------------- W09-05

    [Fact]
    public async Task The_advisers_review_names_each_section_that_publishing_removes()
    {
        var plan = new SiteImportPlan
        {
            Fingerprint = "plan-24",
            Pages = new[]
            {
                new PlannedPage
                {
                    Page = new WebsitePage { Id = 3, Title = "Fees", Slug = "fees" },
                    Change = PageChange.Replaced,
                    Changes = new List<string>(),
                    SectionsGoing = new[]
                    {
                        new SectionGoing(5, WebsiteBlockTypes.Text, "Mortgage sums", RemovedInBuilder: true, Kept: false),
                        new SectionGoing(6, WebsiteBlockTypes.Text, "Opening hours", RemovedInBuilder: false, Kept: true)
                    }
                },
                new PlannedPage
                {
                    Page = new WebsitePage { Id = 4, Title = "Team", Slug = "team" },
                    Change = PageChange.Replaced,
                    Changes = new List<string>(),
                    SectionsGoing = new[] { new SectionGoing(8, WebsiteBlockTypes.Text, "Join us", RemovedInBuilder: false, Kept: false) }
                }
            }
        };
        var model = new WebsiteBuilderReviewViewModel(new WebsiteBuilderImport { Id = 24 }, plan, "/look?page=", true);

        var html = await BuilderBeta585Tests.RenderPortalAsync("~/Views/WebsiteBuilder/Review.cshtml", model);

        Assert.Equal(2, html.Split("Removed from this page:").Length - 1);
        Assert.Contains("Mortgage sums", html);
        Assert.Contains("You took it out in the builder.", html);
        Assert.Contains("Join us", html);
        Assert.Contains("What you sent does not have it.", html);
        // The kept one is still said as kept, and is not among the removed.
        Assert.Contains("Kept from the page editor, at the end of the page:", html);
        var removedLine = html[html.IndexOf("Removed from this page:", StringComparison.Ordinal)..];
        removedLine = removedLine[..removedLine.IndexOf("</div>", StringComparison.Ordinal)];
        Assert.DoesNotContain("Opening hours", removedLine);
    }

    // ---------------------------------------------------------------- W09-07

    [Fact]
    public async Task A_logo_changed_in_iPro_stays_when_the_builder_came_back_with_the_one_it_was_given()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var site = (await H.SeedFittingSiteAsync(db, blob)).Site;
        var handover = await HandOverAsync(db, blob, site);

        // In My Website, after the builder was opened: a new logo.
        var newLogo = await blob.UploadAsync(new MemoryStream(H.Png(71)), "new-logo.png", "agent-logos", "image/png", false);
        (await db.AgentWebsites.SingleAsync(w => w.Id == site.Id)).LogoUrl = newLogo;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // The builder changed a heading and left the logo alone.
        var import = await StoreAsync(db, blob, site, H.Return(handover.Zip, t => H.Block(t, "about", 0)["heading"] = "About the bakery"));
        var plan = (await BuilderImportService.PlanAsync(db, import))!.Plan!;
        Assert.Equal(newLogo, plan.LogoUrlAfter);
        Assert.Equal(LogoChange.Unchanged, plan.Logo);
        Assert.False(plan.LogoChangedSinceHandover);

        Assert.True((await BuilderImportService.ApplyAsync(db, import, new HashSet<int>(), null, "owner", reviewedPlan: plan.Fingerprint)).Ok);
        db.ChangeTracker.Clear();
        Assert.Equal(newLogo, (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == site.Id)).LogoUrl);
    }

    [Fact]
    public async Task A_logo_added_in_iPro_stays_when_the_site_went_to_the_builder_without_one()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var seeded = (await H.SeedFittingSiteAsync(db, blob)).Site;
        (await db.AgentWebsites.SingleAsync(w => w.Id == seeded.Id)).LogoUrl = string.Empty;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var site = await db.AgentWebsites.AsNoTracking().Include(w => w.AgentUser).Include(w => w.Template).SingleAsync(w => w.Id == seeded.Id);
        var handover = await HandOverAsync(db, blob, site);

        // The card on My Website says to upload a logo under Website Settings; the adviser does.
        var added = await blob.UploadAsync(new MemoryStream(H.Png(72)), "first-logo.png", "agent-logos", "image/png", false);
        (await db.AgentWebsites.SingleAsync(w => w.Id == site.Id)).LogoUrl = added;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var import = await StoreAsync(db, blob, site, H.Return(handover.Zip, _ => { }));
        var plan = (await BuilderImportService.PlanAsync(db, import))!.Plan!;
        Assert.Equal(added, plan.LogoUrlAfter);
        Assert.Equal(LogoChange.Unchanged, plan.Logo);
        Assert.False(plan.LogoChangedSinceHandover);
    }

    [Fact]
    public async Task A_logo_changed_on_both_sides_is_still_the_builders_and_the_review_says_so()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var site = (await H.SeedFittingSiteAsync(db, blob)).Site;
        var handover = await HandOverAsync(db, blob, site);

        var newLogo = await blob.UploadAsync(new MemoryStream(H.Png(73)), "new-logo.png", "agent-logos", "image/png", false);
        (await db.AgentWebsites.SingleAsync(w => w.Id == site.Id)).LogoUrl = newLogo;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // The builder gave the site another logo too.
        var import = await StoreAsync(db, blob, site, H.Return(handover.Zip, t =>
        {
            t["logoRef"] = "assets/builder-logo.png";
            t["assets"]!.AsArray().Add(new JsonObject { ["ref"] = "assets/builder-logo.png", ["type"] = "image/png" });
        }, addFiles: new[] { ("assets/builder-logo.png", H.Png(74)) }));
        var plan = (await BuilderImportService.PlanAsync(db, import))!.Plan!;
        Assert.Equal(LogoChange.Replaced, plan.Logo);
        Assert.True(plan.LogoChangedSinceHandover);
        Assert.NotEqual(newLogo, plan.LogoUrlAfter);
        Assert.NotEqual(site.LogoUrl, plan.LogoUrlAfter);

        var view = (ViewResult)await H.Controller(db, blob, new H.RecordingAudit()).Review(import.Id, null, null);
        var html = await BuilderImportScreens571Tests.RenderAsync("~/Views/BuilderImports/Review.cshtml", (BuilderImportReviewViewModel)view.Model!);
        Assert.Contains("The logo was changed in iPro after the hand-over.", html);
    }

    // ---------------------------------------------------------------- W09-12

    [Fact]
    public void A_JPEG_with_a_TEM_marker_before_its_frame_header_is_still_measured()
    {
        // SOI, TEM (FF 01, which stands alone), then a baseline frame header that says 60,000 x 60,000 pixels, EOI.
        var crafted = new byte[]
        {
            0xFF, 0xD8,
            0xFF, 0x01,
            0xFF, 0xC0, 0x00, 0x11, 0x08, 0xEA, 0x60, 0xEA, 0x60, 0x03, 0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00,
            0xFF, 0xD9
        };
        Assert.True(ImageDimensions.TryRead(crafted, ".jpg", out var width, out var height));
        Assert.Equal((60_000, 60_000), (width, height));
        Assert.False(ImageDimensions.WithinCap(width, height));

        // The same file without the TEM marker reads as before.
        var plain = crafted.Take(2).Concat(crafted.Skip(4)).ToArray();
        Assert.True(ImageDimensions.TryRead(plain, ".jpeg", out width, out height));
        Assert.Equal((60_000, 60_000), (width, height));
    }

    // ---------------------------------------------------------------- W09-14

    [Theory]
    [InlineData("https://builder.example.test", true)]
    [InlineData("http://builder.example.test", false)]
    [InlineData("http://10.0.0.5:5310", false)]
    [InlineData("http://localhost:5310", true)]
    [InlineData("http://127.0.0.1:5310", true)]
    [InlineData("ftp://builder.example.test", false)]
    public void The_builders_address_is_https_or_this_computer(string address, bool taken)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Builder:BaseUrl"] = address + "/",
            ["Builder:ServiceKey"] = "service-key-for-tests-0123456789abcdef"
        }).Build();
        Assert.Equal(taken ? address : null, WebsiteBuilderController.BuilderBaseUrl(configuration));
    }

    // ---------------------------------------------------------------- W09-16

    [Fact]
    public async Task The_card_offers_a_draft_only_once_the_builder_was_given_the_site()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var site = (await H.SeedFittingSiteAsync(db, blob)).Site;
        var now = DateTime.UtcNow;
        await BuilderBeta.SetAsync(db, site.AgentUserId, enabled: true, adviserPublishes: false, "owner");

        // The pass is traded for a session (the visit is recorded), and then the opening is refused: no hand-over.
        var pass = await BuilderBeta.IssuePassAsync(db, site, startFresh: false, now);
        Assert.NotNull((await BuilderBeta.RedeemPassAsync(db, pass, now)).Granted);
        db.ChangeTracker.Clear();
        Assert.NotNull((await BuilderBeta.FindAsync(db, site.AgentUserId))!.LastOpenedAt);
        Assert.False((await BuilderBeta.StateAsync(db, site, now)).HasDraft);

        // A hand-over iPro's staff made in SuperAdmin is not the adviser's draft either.
        db.WebsiteBuilderHandovers.Add(new WebsiteBuilderHandover
        {
            AgentUserId = site.AgentUserId, AgentWebsiteId = site.Id, HandoverId = "h_staffstaffstaff01", IssuedAt = now.AddMinutes(-5),
            IssuedBy = "owner", SessionExpiresAt = now.AddHours(1)
        });
        await db.SaveChangesAsync();
        Assert.False((await BuilderBeta.StateAsync(db, site, now)).HasDraft);

        // Once the builder was given the site for the adviser, there is a draft to continue.
        db.WebsiteBuilderHandovers.Add(new WebsiteBuilderHandover
        {
            AgentUserId = site.AgentUserId, AgentWebsiteId = site.Id, HandoverId = "h_draftdraftdraft24", IssuedAt = now,
            IssuedBy = BuilderBeta.CustomerIssuer, SessionExpiresAt = now.AddHours(1)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var state = await BuilderBeta.StateAsync(db, site, now);
        Assert.True(state.HasDraft);
        Assert.NotNull(state.OpenDraft);
    }

    // ---------------------------------------------------------------- W09-17

    [Fact]
    public async Task Storage_not_answering_is_one_plain_reason_and_not_a_list_of_pictures_to_choose_again()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var seeded = await H.SeedFittingSiteAsync(db, blob);
        var allowed = SiteHandoverService.AllowedBlockTypes(true, true, true);

        var down = await SiteHandoverService.BuildAsync(db, new FailingBlob(blob, 503), seeded.Site, allowed, 0);
        Assert.False(down.CanHandOver);
        Assert.True(down.StorageDidNotAnswer);
        Assert.Equal(SiteHandoverService.StorageDidNotAnswerMessage, Assert.Single(down.Blockers));
        Assert.Contains("Try again in a minute", down.Blockers[0]);
        Assert.DoesNotContain("Choose it again", down.Blockers[0]);
        await Assert.ThrowsAsync<SiteHandoverService.StorageDidNotAnswerException>(() => SiteHandoverService.FetchImageAsync(new FailingBlob(blob, 503), seeded.LogoUrl));
        // So is no answer at all (0), "wait" (408, 429), any 5xx, a broken connection and a timeout.
        foreach (var status in new[] { 0, 408, 429, 500 })
            await Assert.ThrowsAsync<SiteHandoverService.StorageDidNotAnswerException>(() => SiteHandoverService.FetchImageAsync(new FailingBlob(blob, status), seeded.LogoUrl));
        await Assert.ThrowsAsync<SiteHandoverService.StorageDidNotAnswerException>(() => SiteHandoverService.FetchImageAsync(new FailingBlob(blob, new IOException("the connection was closed")), seeded.LogoUrl));
        await Assert.ThrowsAsync<SiteHandoverService.StorageDidNotAnswerException>(() => SiteHandoverService.FetchImageAsync(new FailingBlob(blob, new TaskCanceledException("timed out")), seeded.LogoUrl));

        // An answer that refuses one file (400, 403, 409) is about that picture, as it always was: null from the
        // read and the picture named, so the adviser can replace it. "Try again in a minute" would never end.
        foreach (var status in new[] { 400, 403, 409 })
            Assert.Null(await SiteHandoverService.FetchImageAsync(new FailingBlob(blob, status), seeded.LogoUrl));
        var refused = await SiteHandoverService.BuildAsync(db, new FailingBlob(blob, 400), seeded.Site, allowed, 0);
        Assert.False(refused.CanHandOver);
        Assert.False(refused.StorageDidNotAnswer);
        Assert.DoesNotContain(SiteHandoverService.StorageDidNotAnswerMessage, refused.Blockers);
        Assert.Contains(refused.Blockers, b => b.Contains("could not be read from iPro's storage") && b.Contains("Choose it again"));

        // "No such file" is still about that one picture: null from the read, and the picture named in the refusal.
        Assert.Null(await SiteHandoverService.FetchImageAsync(new FailingBlob(blob, 404), seeded.LogoUrl));
        blob.Files.Remove(seeded.LogoUrl);
        var missing = await SiteHandoverService.BuildAsync(db, blob, seeded.Site, allowed, 0);
        Assert.False(missing.CanHandOver);
        Assert.False(missing.StorageDidNotAnswer);
        Assert.Contains(missing.Blockers, b => b.Contains("could not be read from iPro's storage") && b.Contains("Choose it again"));

        // And with storage answering and the file there, the site is handed over.
        blob.Files[seeded.LogoUrl] = H.Png(1);
        Assert.True((await SiteHandoverService.BuildAsync(db, blob, seeded.Site, allowed, 0)).CanHandOver);
    }

    // ---------------------------------------------------------------- W11-07

    [Fact]
    public async Task A_fifty_megapixel_phone_JPEG_is_taken_and_the_side_limit_still_stands()
    {
        // 8,160 x 6,120 pixels: what a current phone's main camera saves. Past the 40 megapixels a picture read whole
        // may have; as a JPEG it is read at a quarter of that size.
        var phone = Jpeg(8160, 6120);
        Assert.Null(GalleryImages.TooLarge(phone));
        Assert.Null(GalleryImages.TooLargeToRead(phone));
        var photo = await GalleryImages.ProcessOneAtATimeAsync(phone);
        Assert.NotNull(photo);
        Assert.Equal((8160, 6120), (photo!.SourceWidth, photo.SourceHeight));
        Assert.Equal((1600, 1200), (photo.Full.Width, photo.Full.Height));
        Assert.NotNull(photo.Tile);

        // A JPEG past 12,000 pixels on a side is refused as before, from its header alone.
        var wide = Jpeg(12_001, 16);
        Assert.Equal((12_001, 16), GalleryImages.TooLarge(wide));
        Assert.Null(GalleryImages.Process(wide));
        Assert.Contains("at most 12,000 a side and 40 megapixels (only a JPG photo as a phone or camera saves it may have more", GalleryImages.TooLargeText((12_001, 16)));
    }

    // Review of batch 24 (finding 2): only a baseline JPEG is read line by line. A progressive one is held at its
    // full size before it can be made smaller, so past 40 megapixels it is refused as every other picture is.
    [Fact]
    public void A_progressive_JPEG_past_forty_megapixels_is_refused_and_a_baseline_one_is_not()
    {
        // From the header alone: frame type C0 or C1 with one scan of all its components, and nothing else.
        Assert.True(ImageDimensions.IsSingleScanBaselineJpeg(JpegHeader(0xC0, 8160, 6120, 3, 3)));
        Assert.True(ImageDimensions.IsSingleScanBaselineJpeg(JpegHeader(0xC1, 8160, 6120, 3, 3)));
        Assert.True(ImageDimensions.IsSingleScanBaselineJpeg(JpegHeader(0xC0, 8160, 6120, 1, 1)));
        Assert.False(ImageDimensions.IsSingleScanBaselineJpeg(JpegHeader(0xC2, 8160, 6120, 3, 3)));   // progressive
        Assert.False(ImageDimensions.IsSingleScanBaselineJpeg(JpegHeader(0xC3, 8160, 6120, 3, 3)));   // lossless
        Assert.False(ImageDimensions.IsSingleScanBaselineJpeg(JpegHeader(0xC9, 8160, 6120, 3, 3)));   // arithmetic
        Assert.False(ImageDimensions.IsSingleScanBaselineJpeg(JpegHeader(0xC0, 8160, 6120, 3, 1)));   // baseline in several scans
        var cut = JpegHeader(0xC0, 8160, 6120, 3, 3);
        Assert.False(ImageDimensions.IsSingleScanBaselineJpeg(cut.Take(cut.Length - 16).ToArray()));  // no scan header to read
        Assert.False(ImageDimensions.IsSingleScanBaselineJpeg(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52 }));
        // The size is read from a progressive header as before.
        Assert.True(ImageDimensions.TryRead(JpegHeader(0xC2, 8160, 6120, 3, 3), ".jpg", out var width, out var height));
        Assert.Equal((8160, 6120), (width, height));

        // Through the gallery: the same 50-megapixel picture, its frame header marked baseline, then progressive.
        var baseline = Jpeg(8160, 6120);
        Assert.Null(GalleryImages.TooLarge(baseline));
        var progressive = AsProgressive(baseline);
        Assert.Equal((8160, 6120), GalleryImages.TooLarge(progressive));
        Assert.Null(GalleryImages.Process(progressive));
        Assert.Contains("8,160 x 6,120 pixels: at most 12,000 a side and 40 megapixels", GalleryImages.TooLargeText((8160, 6120)));
        Assert.Contains("progressive", GalleryImages.TooLargeText((8160, 6120)));

        // Inside 40 megapixels a progressive JPEG is not refused for its size, as before.
        Assert.Null(GalleryImages.TooLarge(AsProgressive(Jpeg(640, 480))));
    }

    // ---------------------------------------------------------------- A03-17

    [Fact]
    public async Task The_template_screens_read_what_they_show_and_track_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = (await H.SeedFittingSiteAsync(db, new MemoryBlob())).Site;
        await db.AgentUsers.Where(a => a.Id == site.AgentUserId).ExecuteUpdateAsync(a => a.SetProperty(x => x.PasswordHash, "a-stored-hash"));
        await db.BillingRules.Where(r => r.Id == site.AgentUser.PackageId).ExecuteUpdateAsync(r => r.SetProperty(x => x.DefaultWebsiteTemplateId, (int?)site.TemplateId));
        db.ChangeTracker.Clear();

        // Website Templates: the counts and names are right, and no row of any table is left tracked.
        var index = Assert.IsType<ViewResult>(await Templates(db).Index());
        var usage = Assert.IsAssignableFrom<IEnumerable<WebsiteTemplateUsageViewModel>>(index.Model).Single(u => u.Template.Id == site.TemplateId);
        Assert.Equal(1, usage.WebsiteCount);
        Assert.Equal(1, usage.PublishedWebsiteCount);
        Assert.Equal(new[] { "Bake House" }, usage.AgentNames);
        Assert.Equal(1, usage.PackageDefaultCount);
        Assert.Single(usage.PackageNames);
        Assert.True(usage.IsInUse);
        Assert.Empty(db.ChangeTracker.Entries());

        // Edit: the adviser picker holds a name and an email, never the adviser's whole row.
        var edit = Templates(db);
        Assert.IsType<ViewResult>(await edit.Edit(site.TemplateId));
        var picker = Assert.IsAssignableFrom<IEnumerable<AgentUser>>((object)edit.ViewBag.Agents).ToList();
        var listed = Assert.Single(picker, a => a.Id == site.AgentUserId);
        Assert.Equal("Bake", listed.FirstName);
        Assert.Equal("handover@example.com", listed.Email);
        Assert.All(picker, a => Assert.Equal(string.Empty, a.PasswordHash));
        Assert.Empty(db.ChangeTracker.Entries<AgentUser>());

        // A template in use is still refused deletion, from the same counts.
        var delete = Templates(db);
        await delete.Delete(site.TemplateId);
        Assert.True(await db.WebsiteTemplates.AsNoTracking().AnyAsync(t => t.Id == site.TemplateId));
    }

    // ---------------------------------------------------------------- L01-19

    [Fact]
    public async Task A_send_is_recorded_only_for_an_audience_that_is_the_advisers_own()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var mine = await AdviserAsync(db, "one");
        var theirs = await AdviserAsync(db, "two");
        var newsletter = new NewsLetter { AgentUserId = mine, Subject = "Spring news", HtmlBody = "<p>Hello</p>" };
        var myCategory = new ClientCategory { AgentUserId = mine, Name = "Families" };
        var theirCategory = new ClientCategory { AgentUserId = theirs, Name = "Businesses" };
        var myClient = new Client { AgentUserId = mine, FirstName = "Pat", LastName = "Sample", Email = "pat.sample@example.com" };
        var theirClient = new Client { AgentUserId = theirs, FirstName = "Lee", LastName = "Other", Email = "lee.other@example.com" };
        db.AddRange(newsletter, myCategory, theirCategory, myClient, theirClient);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new NewsLetterService(new UnitOfWork(db), null!, db);
        var when = DateTime.UtcNow.AddDays(3);

        // "Selected clients" has no list behind it; another adviser's category or client is not this adviser's audience.
        var refused = new[]
        {
            await service.TryScheduleSendAsync(newsletter.Id, mine, when, NewsLetterAudienceType.SelectedClients),
            await service.TryScheduleSendAsync(newsletter.Id, mine, when, NewsLetterAudienceType.AccountType, theirCategory.Id),
            await service.TryScheduleSendAsync(newsletter.Id, mine, when, NewsLetterAudienceType.AccountType),
            await service.TryScheduleSendAsync(newsletter.Id, mine, when, NewsLetterAudienceType.IndividualClient, null, theirClient.Id),
            await service.TryScheduleSendAsync(newsletter.Id, mine, when, NewsLetterAudienceType.IndividualClient)
        };
        Assert.All(refused, r => { Assert.Null(r.Send); Assert.False(r.Repeat); });
        Assert.False(await db.NewsLetterSends.AsNoTracking().AnyAsync());

        // Their own category, their own client and all subscribers are recorded as before.
        var byCategory = await service.TryScheduleSendAsync(newsletter.Id, mine, when, NewsLetterAudienceType.AccountType, myCategory.Id);
        Assert.Equal(myCategory.Id, byCategory.Send!.ClientCategoryId);
        Assert.Equal("Account type: Families", byCategory.Send.AudienceLabel);
        var byClient = await service.TryScheduleSendAsync(newsletter.Id, mine, when, NewsLetterAudienceType.IndividualClient, null, myClient.Id);
        Assert.Equal(myClient.Id, byClient.Send!.ClientId);
        Assert.NotNull((await service.TryScheduleSendAsync(newsletter.Id, mine, when)).Send);
        Assert.Equal(3, await db.NewsLetterSends.AsNoTracking().CountAsync());
    }

    // ---------------------------------------------------------------- U01-17

    [Fact]
    public void Only_the_configured_admin_host_is_the_admin_host()
    {
        var resolver = new DomainTenantResolver("Admin.Example.Test");
        Assert.True(resolver.IsAdminDomain(Request("admin.example.test")));
        Assert.True(resolver.IsAdminDomain(Request("ADMIN.example.test")));
        Assert.False(resolver.IsAdminDomain(Request("admin.someadviser.example")));
        Assert.False(resolver.IsAdminDomain(Request("www.someadviser.example")));
        Assert.Null(resolver.GetCurrentDomain(Request("admin.example.test")));
        Assert.Equal("admin.someadviser.example", resolver.GetCurrentDomain(Request("admin.someadviser.example")));
        Assert.False(new DomainTenantResolver(string.Empty).IsAdminDomain(Request("admin.someadviser.example")));
    }

    // ---------------------------------------------------------------- U01-19, L01-25

    [Theory]
    [InlineData(@"src\IPRO.Utility\IPRO.Utility.csproj")]
    [InlineData(@"src\IPRO.Business\IPRO.Business.csproj")]
    public void A_project_that_uses_no_Hangfire_does_not_reference_it(string project)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), project.Replace('\\', Path.DirectorySeparatorChar)));
        Assert.DoesNotContain("Hangfire", text);
        Assert.DoesNotContain("keep your other PackageReference", text);

        // And no source file of the project names it (a comment about the /hangfire address aside).
        var folder = Path.GetDirectoryName(Path.Combine(RepoRoot(), project.Replace('\\', Path.DirectorySeparatorChar)))!;
        var sources = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar));
        foreach (var source in sources)
        {
            var code = File.ReadAllText(source);
            Assert.False(code.Contains("using Hangfire", StringComparison.Ordinal) || code.Contains("Hangfire.", StringComparison.Ordinal), source);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static async Task<SiteHandover> HandOverAsync(IPRODbContext db, MemoryBlob blob, AgentWebsite site)
    {
        var handover = await SiteHandoverService.BuildAsync(db, blob, site, SiteHandoverService.AllowedBlockTypes(true, true, true), AgentStorage.LimitBytes(50));
        Assert.True(handover.CanHandOver, string.Join("\n", handover.Blockers));
        await SiteHandoverService.RecordAsync(db, site, handover, "owner");
        db.ChangeTracker.Clear();
        return handover;
    }

    private static async Task<WebsiteBuilderImport> StoreAsync(IPRODbContext db, MemoryBlob blob, AgentWebsite site, byte[] zip)
    {
        var context = await BuilderImportService.ContextAsync(db, site, AgentStorage.LimitBytes(50), BuilderPackageReader.PeekHandoverId(zip));
        var package = BuilderPackageReader.Read(zip, context);
        Assert.True(package.IsValid, string.Join("\n", package.Problems.Select(p => $"{p.Where}: {p.Message}")));
        var stored = await BuilderImportService.StoreAsync(db, blob, site, package, "package.zip", "owner");
        db.ChangeTracker.Clear();
        return await db.WebsiteBuilderImports.SingleAsync(i => i.Id == stored.Id);
    }

    private static IPRO.Admin.Controllers.WebsiteTemplatesController Templates(IPRODbContext db)
    {
        var controller = new IPRO.Admin.Controllers.WebsiteTemplatesController(new UnitOfWork(db), null!, NullLogger<IPRO.Admin.Controllers.WebsiteTemplatesController>.Instance,
            new ConfigurationBuilder().Build(), new H.RecordingAudit());
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "admin24") }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(http, new H.NullTempData());
        return controller;
    }

    private static async Task<int> AdviserAsync(IPRODbContext db, string tag)
    {
        var rule = new BillingRule { PackageName = $"Pkg-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"b24-{Guid.NewGuid():N}"[..20], Email = $"batch24-{tag}@example.com", FirstName = "Sam", LastName = "Adviser " + tag,
            CompanyName = "Sample Advice", DomainName = $"b24-{Guid.NewGuid():N}"[..24], PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static HttpContext Request(string host)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host);
        return context;
    }

    // A real JPEG of one grey, made from an 8-bit bitmap (a byte a pixel).
    private static byte[] Jpeg(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Gray8, SKAlphaType.Opaque));
        bitmap.Erase(new SKColor(120, 120, 120));
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 80);
        return data.ToArray();
    }

    // The start of a JPEG and nothing more: a frame header of the given kind and size, then its first scan header.
    private static byte[] JpegHeader(byte frameMarker, int width, int height, int components, int scanComponents)
    {
        var bytes = new List<byte> { 0xFF, 0xD8, 0xFF, frameMarker };
        var frameLength = 8 + 3 * components;
        bytes.AddRange(new byte[] { (byte)(frameLength >> 8), (byte)frameLength, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, (byte)components });
        for (var i = 1; i <= components; i++) bytes.AddRange(new byte[] { (byte)i, 0x11, 0 });
        var scanLength = 6 + 2 * scanComponents;
        bytes.AddRange(new byte[] { 0xFF, 0xDA, (byte)(scanLength >> 8), (byte)scanLength, (byte)scanComponents });
        for (var i = 1; i <= scanComponents; i++) bytes.AddRange(new byte[] { (byte)i, 0 });
        bytes.AddRange(new byte[] { 0, 63, 0, 0xFF, 0xD9 });
        return bytes.ToArray();
    }

    // The same file with its frame header marked progressive (SOF0 to SOF2). Only its header is ever read here.
    private static byte[] AsProgressive(byte[] jpeg)
    {
        var copy = (byte[])jpeg.Clone();
        var offset = 2;
        while (offset + 4 <= copy.Length && copy[offset] == 0xFF)
        {
            if (copy[offset + 1] == 0xC0)
            {
                copy[offset + 1] = 0xC2;
                return copy;
            }
            offset += 2 + ((copy[offset + 2] << 8) | copy[offset + 3]);
        }
        throw new InvalidOperationException("No baseline frame header in the test picture.");
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    // Storage that answers every read with an error: of the given status (503: it is down; 404: no such file;
    // 400: it will not take this address), or the given failure (a broken connection, a timeout).
    private sealed class FailingBlob : IBlobStorageService
    {
        private readonly IBlobStorageService _inner;
        private readonly Exception _error;

        public FailingBlob(IBlobStorageService inner, int status)
            : this(inner, new Azure.RequestFailedException(status, "storage answered " + status)) { }

        public FailingBlob(IBlobStorageService inner, Exception error)
        {
            _inner = inner;
            _error = error;
        }

        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) =>
            _inner.UploadAsync(fileStream, fileName, containerName, contentType, isPrivate);
        public Task<bool> DeleteAsync(string blobUrl) => _inner.DeleteAsync(blobUrl);
        public Task<Stream?> DownloadAsync(string blobUrl) =>
            Task.FromException<Stream?>(_error);
        public Task<List<string>> ListAsync(string containerName) => _inner.ListAsync(containerName);
        public string GetPublicUrl(string containerName, string fileName) => _inner.GetPublicUrl(containerName, fileName);
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => _inner.EnsureContainerAccessAsync(containerName, isPrivate);
    }
}
