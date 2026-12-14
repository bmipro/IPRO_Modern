using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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

// TODO 708 (decision 13: deleting a gallery deletes its photos), for the doors the page editor's fix did not cover:
// a builder package or a start-again (the photos go when the kept copy of the site goes, 90 days on, decision 68),
// a put-back (the galleries the site had at that moment), and SuperAdmin's Rebuild Request Meeting
// (TwelfthBatch683CDataTests has that one, with its controller).
public class GalleryPhotos708Tests
{
    [Fact]
    public void Only_files_of_the_gallerys_own_container_are_named_and_a_copy_made_before_708_names_none()
    {
        var settings = Gallery(("https://blob.example.test/website-gallery/a.jpg", "https://blob.example.test/website-gallery/a_t.jpg"),
            ("https://blob.example.test/website-gallery/a.jpg", ""),
            ("https://blob.example.test/website-media/library.jpg", ""),
            ("https://elsewhere.example.test/photo.jpg", ""));
        Assert.Equal(new[] { "https://blob.example.test/website-gallery/a.jpg", "https://blob.example.test/website-gallery/a_t.jpg" },
            GalleryPhotos.Files(new[] { settings, null, "not json" }));

        var copy = new SiteSnapshot
        {
            Pages = { new SiteSnapshot.PageSnapshot { Blocks =
            {
                new SiteSnapshot.BlockSnapshot { BlockType = WebsiteBlockTypes.Gallery, SettingsJson = settings },
                // Another kind of section with the same settings text is not a gallery.
                new SiteSnapshot.BlockSnapshot { BlockType = WebsiteBlockTypes.Form, SettingsJson = Gallery(("https://blob.example.test/website-gallery/z.jpg", "")) }
            } } }
        };
        // A copy made before 708 does not say its photos go with it: none is named, so none is deleted.
        Assert.Empty(GalleryPhotos.Files(copy));
        Assert.Empty(GalleryPhotos.Files((SiteSnapshot?)null));
        copy.GalleryPhotosGoWithIt = true;
        Assert.Equal(2, GalleryPhotos.Files(SiteSnapshot.FromJson(copy.ToJson())).Count);

        // Every copy made from now on says so.
        Assert.True(SiteSnapshot.Capture(new AgentWebsite(), Array.Empty<WebsitePage>()).GalleryPhotosGoWithIt);
        Assert.False(SiteSnapshot.FromJson("{\"Pages\":[]}")!.GalleryPhotosGoWithIt);
    }

    [Fact]
    public async Task When_the_kept_copy_goes_after_90_days_the_photos_of_the_galleries_it_names_go_unless_still_used()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var seeded = await H.SeedFittingSiteAsync(db, blob);
        var site = seeded.Site;
        var now = DateTime.UtcNow;

        var gone = await PhotoAsync(blob, "gone.jpg");
        var goneTile = await PhotoAsync(blob, "gone_t.jpg");
        var stillShown = await PhotoAsync(blob, "still-shown.jpg");
        var library = await blob.UploadAsync(new MemoryStream(H.Png(3)), "library.png", BuilderImportService.MediaContainer, "image/png", false);
        var before708 = await PhotoAsync(blob, "before-708.jpg");
        var recent = await PhotoAsync(blob, "recent.jpg");

        // The home page still shows one of the photos in a gallery of today's site.
        db.WebsiteContentBlocks.Add(new WebsiteContentBlock { WebsitePageId = seeded.HomeId, BlockType = WebsiteBlockTypes.Gallery, SettingsJson = Gallery((stillShown, "")), SortOrder = 90, IsVisible = true });

        var old = Applied(site, now.AddDays(-91), Copy(true, Gallery((gone, goneTile), (stillShown, ""), (library, ""))));
        var oldBefore708 = Applied(site, now.AddDays(-120), Copy(false, Gallery((before708, ""))));
        var inside = Applied(site, now.AddDays(-30), Copy(true, Gallery((recent, ""))));
        db.AddRange(old, oldBefore708, inside);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var job = new BuilderImportCopyPurgeJob(db, blob, NullLogger<BuilderImportCopyPurgeJob>.Instance);
        Assert.Equal(2, await job.RunAsync(now, TimeSpan.FromMinutes(2)));

        // Both old copies are emptied; only the photos nothing uses any more, of the copy that says so, are deleted.
        Assert.Equal(new[] { gone, goneTile }.OrderBy(x => x), blob.Deleted.OrderBy(x => x));
        Assert.All(new[] { stillShown, library, before708, recent }, file => Assert.True(blob.Files.ContainsKey(file)));
        Assert.Null(await db.WebsiteBuilderImports.AsNoTracking().Where(i => i.Id == old.Id).Select(i => i.SnapshotJson).SingleAsync());
        Assert.Null(await db.WebsiteBuilderImports.AsNoTracking().Where(i => i.Id == oldBefore708.Id).Select(i => i.SnapshotJson).SingleAsync());
        Assert.NotNull(await db.WebsiteBuilderImports.AsNoTracking().Where(i => i.Id == inside.Id).Select(i => i.SnapshotJson).SingleAsync());

        // The next night deletes nothing more.
        Assert.Equal(0, await job.RunAsync(now, TimeSpan.FromMinutes(2)));
        Assert.Equal(2, blob.Deleted.Count);
    }

    [Fact]
    public async Task Putting_the_previous_site_back_deletes_the_photos_of_the_galleries_it_removes_and_keeps_the_ones_that_come_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var seeded = await H.SeedFittingSiteAsync(db, blob);
        var site = await db.AgentWebsites.FirstAsync(w => w.Id == seeded.Site.Id);

        // The previous site had a gallery with one photo.
        var kept = await PhotoAsync(blob, "kept.jpg");
        db.WebsiteContentBlocks.Add(new WebsiteContentBlock { WebsitePageId = seeded.HomeId, BlockType = WebsiteBlockTypes.Gallery, SettingsJson = Gallery((kept, "")), SortOrder = 90, IsVisible = true });
        await db.SaveChangesAsync();
        var pages = await db.WebsitePages.Where(p => p.AgentWebsiteId == site.Id).Include(p => p.Blocks).ToListAsync();
        var package = Applied(seeded.Site, DateTime.UtcNow.AddDays(-1), SiteSnapshot.Capture(site, pages).ToJson());
        db.Add(package);
        // Since the package went on, the adviser added a second gallery with a new photo and that same old one.
        var added = await PhotoAsync(blob, "added-since.jpg");
        db.WebsiteContentBlocks.Add(new WebsiteContentBlock { WebsitePageId = seeded.HomeId, BlockType = WebsiteBlockTypes.Gallery, SettingsJson = Gallery((added, ""), (kept, "")), SortOrder = 91, IsVisible = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var row = await db.WebsiteBuilderImports.FirstAsync(i => i.Id == package.Id);
        var result = await BuilderImportService.RestoreAsync(db, row, blob);
        Assert.True(result.Ok, string.Join(" ", result.Problems));

        Assert.Equal(new[] { added }, blob.Deleted);
        Assert.True(blob.Files.ContainsKey(kept));
        var galleries = await db.WebsiteContentBlocks.AsNoTracking().Where(b => b.WebsitePage.AgentWebsiteId == site.Id && b.BlockType == WebsiteBlockTypes.Gallery).Select(b => b.SettingsJson).ToListAsync();
        Assert.Equal(new[] { kept }, GalleryPhotos.Files(galleries));
    }

    [Fact]
    public void The_doors_are_wired_to_the_shared_clean_up()
    {
        var job = Lock583.Read(@"src\IPRO.Scheduler\BuilderImportCopyPurgeJob.cs");
        Assert.Contains("GalleryPhotos.Files(SiteSnapshot.FromJson(copy))", job);
        Assert.Contains("if (emptied != 1) continue;", job);
        var service = Lock583.Read(@"src\IPRO.Business\SiteImport\BuilderImportService.cs");
        Assert.Contains("GalleryPhotosGoWithIt = true,", service);
        Assert.Contains("await GalleryPhotos.DeleteUnusedAsync(db, blob, galleryFilesNow, logger,", service);
        var agents = Lock583.Read(@"src\IPRO.Admin\Controllers\AgentsController.cs");
        Assert.Contains("galleryFiles = GalleryPhotos.Files(oldBlocks);", agents);
        Assert.Contains("BuilderImportService.RestoreAsync(_db, import, _services.GetService(typeof(IBlobStorageService)) as IBlobStorageService, _logger);", agents);
    }

    internal static string Gallery(params (string Url, string Thumb)[] photos) =>
        JsonSerializer.Serialize(new WebsiteGallerySettings { Images = photos.Select(p => new WebsiteGalleryImage { Url = p.Url, ThumbUrl = p.Thumb }).ToList() });

    internal static Task<string> PhotoAsync(MemoryBlob blob, string name) =>
        blob.UploadAsync(new MemoryStream(H.Png(7)), name, "website-gallery", "image/jpeg", false);

    private static string Copy(bool photosGoWithIt, string gallerySettings) => new SiteSnapshot
    {
        GalleryPhotosGoWithIt = photosGoWithIt,
        Pages = { new SiteSnapshot.PageSnapshot { Id = 1, Title = "Old", Slug = "old", Blocks = { new SiteSnapshot.BlockSnapshot { BlockType = WebsiteBlockTypes.Gallery, SettingsJson = gallerySettings } } } }
    }.ToJson();

    private static WebsiteBuilderImport Applied(AgentWebsite site, DateTime appliedAt, string snapshotJson) => new()
    {
        AgentUserId = site.AgentUserId, AgentWebsiteId = site.Id, Status = WebsiteBuilderImportStatus.Applied, FileName = "package.zip",
        PackageSha256 = new string('a', 64), TemplateName = "Redesign", Theme = "modern", PageCount = 3, BlockCount = 7,
        TemplateJson = "{}", AssetMapJson = "[]", SnapshotJson = snapshotJson, UploadedBy = "owner", AppliedBy = "owner",
        CreatedAt = appliedAt, AppliedAt = appliedAt
    };
}
