using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Admin.Infrastructure;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace IPRO.IntegrationTests;

// 780 (2026-12-19; the owner, decision 73): "The stock images should be available for all tasks that requires
// pictures", and "make it easy so we could upload a picture from superadmin and it will appear for all agents".
// One library in a table; every chooser reads it; SuperAdmin adds to it without a release.
public class Stock780Tests
{
    private static readonly string StockFolder = Path.Combine(RepoRoot(), "src", "IPRO.Web", "wwwroot", "images", "stock");

    // ---- the pictures the library starts with -------------------------------------------------------------------

    [Fact]
    public void Every_starting_picture_is_a_file_of_the_portal_with_its_strip_and_its_source()
    {
        Assert.Equal(49, StockPictureSeed.Added.Count);
        Assert.Equal(WebsiteStarterBannerCatalog.All.Count + StockPictureSeed.Added.Count, StockPictureSeed.All.Count);
        Assert.Equal(StockPictureSeed.All.Count, StockPictureSeed.All.Select(p => p.Url).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var entry in StockPictureSeed.Added)
        {
            var full = Path.Combine(StockFolder, entry.File);
            var strip = Path.Combine(StockFolder, "banner", Path.GetFileNameWithoutExtension(entry.File) + ".jpg");
            Assert.True(File.Exists(full), $"{entry.File} is listed and not in the folder");
            Assert.True(File.Exists(strip), $"{entry.File} has no banner strip");
            // Decision 61: nothing without a known source.
            Assert.False(string.IsNullOrWhiteSpace(entry.Source), $"{entry.File} has no source");
            Assert.InRange(entry.Source.Length, 1, StockPicture.SourceMax);
            Assert.InRange(entry.Name.Length, 1, StockPicture.NameMax);
            Assert.InRange(entry.Category.Length, 1, StockPicture.CategoryMax);

            using var picture = SKCodec.Create(full);
            Assert.True(picture != null, $"{entry.File} is not a picture SkiaSharp can read");
            Assert.True(Math.Max(picture!.Info.Width, picture.Info.Height) <= StockPictureRenditions.LongEdge, $"{entry.File} is larger than the library keeps");
            Assert.True(new FileInfo(full).Length <= 1024 * 1024, $"{entry.File} is {new FileInfo(full).Length / 1024} KB");

            // The strip is the shape and weight the newsletter's banner is drawn for (SharedBanners539Tests).
            using var cut = SKCodec.Create(strip);
            Assert.Equal((StockPictureRenditions.StripWidth, StockPictureRenditions.StripHeight), (cut!.Info.Width, cut.Info.Height));
            Assert.True(new FileInfo(strip).Length <= 200 * 1024, $"the strip of {entry.File} is {new FileInfo(strip).Length / 1024} KB");
        }

        // Nothing sits in the folders that the list does not name.
        var listed = StockPictureSeed.Added.Select(e => e.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(Directory.GetFiles(StockFolder).Select(Path.GetFileName), f => Assert.Contains(f!, listed));
        Assert.Equal(StockPictureSeed.Added.Count, Directory.GetFiles(Path.Combine(StockFolder, "banner")).Length);
    }

    [Fact]
    public async Task Start_up_adds_the_pictures_the_table_lacks_and_leaves_a_changed_row_alone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        db.StockPictures.RemoveRange(db.StockPictures);
        await db.SaveChangesAsync();

        await StartupSchemaRepair.EnsureStockPictureSchemaAsync(db);
        Assert.Equal(StockPictureSeed.All.Count, await db.StockPictures.CountAsync());
        // A banner that was always a strip is its own strip; a new picture has one of its own.
        var banner = await db.StockPictures.SingleAsync(p => p.Url == WebsiteStarterBannerCatalog.All[0].Url);
        Assert.Equal(banner.Url, banner.BannerUrl);
        var added = await db.StockPictures.SingleAsync(p => p.Url == StockPictureSeed.Added[0].Url);
        Assert.Equal(StockPictureSeed.Added[0].BannerUrl, added.BannerUrl);
        Assert.StartsWith("/images/stock/banner/", added.BannerUrl);

        // A SuperAdmin renames one, hides another and the portal restarts.
        banner.Name = "Renamed by a SuperAdmin";
        added.IsHidden = true;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(0, await StockPictures.AddMissingStartingPicturesAsync(db));
        await StartupSchemaRepair.EnsureStockPictureSchemaAsync(db);
        Assert.Equal(StockPictureSeed.All.Count, await db.StockPictures.CountAsync());
        Assert.Equal("Renamed by a SuperAdmin", (await db.StockPictures.AsNoTracking().SingleAsync(p => p.Id == banner.Id)).Name);

        // The hidden one is still a row (what uses it keeps working) and is not offered.
        var offered = await StockPictures.OfferedAsync(db);
        Assert.Equal(StockPictureSeed.All.Count - 1, offered.Count);
        Assert.DoesNotContain(offered, p => p.Id == added.Id);
        Assert.Null(await StockPictures.FindAsync(db, added.Id));
        Assert.NotNull(await StockPictures.FindAsync(db, banner.Id));
    }

    // ---- SuperAdmin adds one ---------------------------------------------------------------------------------------

    [Fact]
    public async Task An_uploaded_picture_is_kept_at_a_sensible_size_with_a_strip_and_is_offered_to_every_adviser()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blobs = new KeepingBlob();
        var audit = new RecordingAudit();
        var before = await db.StockPictures.CountAsync();

        var result = await Admin(db, blobs, audit).Upload(
            new List<IFormFile> { Picture(Jpeg(3000, 2000), "toronto-skyline_at_dusk.JPG") }, " Cities and places ", "Our own photograph");
        Assert.IsType<RedirectToActionResult>(result);

        var row = await db.StockPictures.AsNoTracking().OrderByDescending(p => p.Id).FirstAsync();
        Assert.Equal(before + 1, await db.StockPictures.CountAsync());
        Assert.Equal("Toronto skyline at dusk", row.Name);
        Assert.Equal("Cities and places", row.Category);
        Assert.Equal("Our own photograph", row.Source);
        Assert.Equal("admin", row.AddedBy);
        Assert.False(row.IsHidden);
        Assert.False(row.ShipsWithThePortal);

        // Two files in the shared-artwork container, public like the rest of it.
        Assert.Equal(2, blobs.Stored.Count);
        Assert.All(blobs.Stored.Values, f => Assert.Equal(("starter-content", "image/jpeg", false), (f.Container, f.ContentType, f.Private)));
        using var full = SKBitmap.Decode(blobs.Stored[row.Url].Bytes);
        Assert.Equal((1920, 1280), (full.Width, full.Height));
        using var strip = SKBitmap.Decode(blobs.Stored[row.BannerUrl].Bytes);
        Assert.Equal((StockPictureRenditions.StripWidth, StockPictureRenditions.StripHeight), (strip.Width, strip.Height));

        Assert.Contains(await StockPictures.OfferedAsync(db), p => p.Id == row.Id);
        Assert.Contains(audit.Entries, e => e.Action == "StockPictureUpload" && e.Details.Contains("toronto-skyline_at_dusk.JPG"));
        // An adviser who used it and then removes it from their article must not delete the library's file.
        Assert.True(await BlobReferences.IsReferencedAsync(db, row.Url));
        Assert.True(await BlobReferences.IsReferencedAsync(db, row.BannerUrl));
    }

    [Fact]
    public async Task A_picture_without_a_source_or_a_file_that_is_no_picture_is_refused_and_nothing_is_stored()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blobs = new KeepingBlob();
        var before = await db.StockPictures.CountAsync();

        // Decision 61: no source, no picture.
        var noSource = Admin(db, blobs, new RecordingAudit());
        await noSource.Upload(new List<IFormFile> { Picture(Jpeg(800, 600), "a.jpg") }, "Business", "  ");
        Assert.Contains("where these pictures came from", (string)noSource.TempData["Error"]!);

        var noGroup = Admin(db, blobs, new RecordingAudit());
        await noGroup.Upload(new List<IFormFile> { Picture(Jpeg(800, 600), "a.jpg") }, "", "Unsplash free licence");
        Assert.Contains("group", (string)noGroup.TempData["Error"]!);

        // A text file named .jpg: judged by its first bytes, like every other upload.
        var notAPicture = Admin(db, blobs, new RecordingAudit());
        await notAPicture.Upload(new List<IFormFile> { Picture(System.Text.Encoding.ASCII.GetBytes("<html>not a picture at all</html>"), "page.jpg") }, "Business", "Unsplash free licence");
        Assert.StartsWith("Not added: page.jpg:", (string)notAPicture.TempData["Error"]!);

        var tooMany = Admin(db, blobs, new RecordingAudit());
        await tooMany.Upload(Enumerable.Range(0, StockPicturesController.MostFilesAtOnce + 1).Select(i => (IFormFile)Picture(new byte[] { 1 }, $"p{i}.jpg")).ToList(), "Business", "Unsplash free licence");
        Assert.Contains("at most", (string)tooMany.TempData["Error"]!);

        Assert.Empty(blobs.Stored);
        Assert.Equal(before, await db.StockPictures.CountAsync());
    }

    [Fact]
    public async Task One_good_picture_among_bad_ones_is_added_and_the_bad_ones_are_named()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blobs = new KeepingBlob();
        var before = await db.StockPictures.CountAsync();

        var controller = Admin(db, blobs, new RecordingAudit());
        await controller.Upload(new List<IFormFile>
        {
            Picture(System.Text.Encoding.ASCII.GetBytes("plain text, not a picture"), "notes.png"),
            Picture(Jpeg(900, 1600), "tall-office-tower.jpg")
        }, "Business", "Unsplash free licence");

        Assert.Equal(before + 1, await db.StockPictures.CountAsync());
        Assert.Equal("1 picture added. Every adviser can choose it now.", controller.TempData["Success"]);
        Assert.StartsWith("Not added: notes.png:", (string)controller.TempData["Error"]!);
        // A tall picture keeps its shape; its strip is still the banner's shape.
        var row = await db.StockPictures.AsNoTracking().OrderByDescending(p => p.Id).FirstAsync();
        using var full = SKBitmap.Decode(blobs.Stored[row.Url].Bytes);
        Assert.Equal((900, 1600), (full.Width, full.Height));
        using var strip = SKBitmap.Decode(blobs.Stored[row.BannerUrl].Bytes);
        Assert.Equal((1280, 356), (strip.Width, strip.Height));
    }

    [Fact]
    public async Task A_superadmin_renames_regroups_and_hides_a_picture_and_there_is_no_way_to_delete_one()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await StockPictures.AddMissingStartingPicturesAsync(db);
        var audit = new RecordingAudit();
        var id = (await db.StockPictures.AsNoTracking().FirstAsync(p => p.Url == StockPictureSeed.Added[0].Url)).Id;

        await Admin(db, new KeepingBlob(), audit).Save(id, "  A   quiet desk ", "Business", "Unsplash free licence");
        var row = await db.StockPictures.AsNoTracking().SingleAsync(p => p.Id == id);
        Assert.Equal(("A quiet desk", "Business"), (row.Name, row.Category));

        var blank = Admin(db, new KeepingBlob(), audit);
        await blank.Save(id, "", "Business", "Unsplash free licence");
        Assert.Equal("A picture needs a name, a group and a source.", blank.TempData["Error"]);
        Assert.Equal("A quiet desk", (await db.StockPictures.AsNoTracking().SingleAsync(p => p.Id == id)).Name);

        await Admin(db, new KeepingBlob(), audit).SetHidden(id, true);
        Assert.True((await db.StockPictures.AsNoTracking().SingleAsync(p => p.Id == id)).IsHidden);
        await Admin(db, new KeepingBlob(), audit).SetHidden(id, false);
        Assert.False((await db.StockPictures.AsNoTracking().SingleAsync(p => p.Id == id)).IsHidden);
        Assert.Equal(new[] { "StockPictureEdit", "StockPictureHide", "StockPictureShow" }, audit.Entries.Select(e => e.Action).ToArray());

        // A file an adviser's sent newsletter shows must never be removed from here: hide is the only way off the list.
        Assert.DoesNotContain(typeof(StockPicturesController).GetMethods(), m => m.Name.Contains("Delete", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("Remove", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("[Authorize(Policy = \"SuperAdmin\")]", File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Admin", "Controllers", "StockPicturesController.cs")));
    }

    // The screen itself, from the admin app's compiled view: a Razor mistake a build cannot see fails here. With
    // STOCK_SCREEN_OUT set, the markup is written there to be looked at (the screen is behind the SuperAdmin sign-in).
    [Fact]
    public async Task The_superadmin_screen_lists_every_picture_in_its_group_with_upload_save_and_hide()
    {
        var pictures = StockPictureSeed.All.Take(3).Concat(StockPictureSeed.Added.Take(4).Select((e, i) => new StockPicture
        {
            Url = e.Url, BannerUrl = e.BannerUrl, Name = e.Name, Category = e.Category, Source = e.Source, IsHidden = i == 3
        })).Select((p, i) => { p.Id = i + 1; return p; }).ToList();
        pictures.Add(new StockPicture
        {
            Id = 99, Url = "https://blob.example.test/starter-content/abc_stock-harbour.jpg", BannerUrl = "https://blob.example.test/starter-content/abc_stock-banner-harbour.jpg",
            Name = "Harbour <at> dawn", Category = "Cities and places", Source = "Our own photograph", AddedBy = "owner", CreatedAt = new DateTime(2026, 12, 19)
        });

        var html = await BuilderImportScreens571Tests.RenderAsync("~/Views/StockPictures/Index.cshtml", pictures);

        Assert.Contains("action=\"/StockPictures/Upload\" enctype=\"multipart/form-data\"", html);
        Assert.Contains("name=\"pictures\"", html);
        Assert.Contains("multiple", html);
        Assert.Contains("name=\"source\"", html);
        Assert.Equal(pictures.Count, html.Split("action=\"/StockPictures/Save\"").Length - 1);
        Assert.Equal(pictures.Count, html.Split("action=\"/StockPictures/SetHidden\"").Length - 1);
        Assert.Equal(1, html.Split(">Show</button>").Length - 1);
        Assert.Contains("7 offered, 1 hidden", html);
        Assert.Contains("Uploaded by owner on Dec 19, 2026", html);
        Assert.Contains("Came with iPro", html);
        // A name is text, never markup.
        Assert.Contains("Harbour &lt;at&gt; dawn", html);
        Assert.DoesNotContain("Harbour <at> dawn", html);
        // Every form on the screen carries the forgery token, and none of them deletes.
        Assert.Equal(html.Split("<form ").Length - 1, html.Split("__RequestVerificationToken").Length - 1);
        Assert.DoesNotContain("Delete", html);

        if (Environment.GetEnvironmentVariable("STOCK_SCREEN_OUT") is { Length: > 0 } folder)
        {
            var portal = "file:///" + Path.Combine(RepoRoot(), "src", "IPRO.Web", "wwwroot").Replace('\\', '/');
            File.WriteAllText(Path.Combine(folder, "stock_pictures.html"), BuilderImportScreens571Tests.Shell(html.Replace("=\"/images/", "=\"" + portal + "/images/")));
        }
    }

    // ---- every screen that asks for a picture reads the library ---------------------------------------------------

    [Theory]
    [InlineData("Newsletter/Create.cshtml", "Strips = true")]
    [InlineData("Newsletter/Edit.cshtml", "Strips = true")]
    [InlineData("Newsletter/Edit.cshtml", "UrlInputId = \"articleImageUrl\"")]
    [InlineData("Articles/Create.cshtml", "IdInputId = \"stockPictureId\"")]
    [InlineData("Articles/Edit.cshtml", "IdInputId = \"stockPictureId\"")]
    [InlineData("WebsitePages/Edit.cshtml", "Pictures = Model.StarterBanners")]
    public void A_screen_that_takes_a_picture_shows_the_one_shared_chooser(string view, string with)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Views", view.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Contains("Html.PartialAsync(\"_StockPictureChooser\"", text);
        Assert.Contains(with, text);
        // No screen lists the pictures itself any more: that is how the newsletter fell behind.
        Assert.DoesNotContain("WebsiteStarterBannerCatalog", text);
    }

    [Fact]
    public void The_chooser_hands_a_banner_its_strip_and_anything_else_the_whole_picture()
    {
        var chooser = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Views", "Shared", "_StockPictureChooser.cshtml"));
        Assert.Contains("var address = Model.Strips ? picture.BannerUrl : picture.Url;", chooser);
        // The grid itself always shows the light strip: 100 whole pictures would be 30 MB of thumbnails.
        Assert.Contains("<img src=\"@picture.BannerUrl\" alt=\"@picture.Name\" loading=\"lazy\" />", chooser);
        Assert.Contains("<script nonce=\"@Context.GetCspNonce()\">", chooser);

        var editor = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Controllers", "WebsitePagesController.cs"));
        Assert.Equal(2, editor.Split("StarterBanners = await IPRO.DataAccess.StockPictures.OfferedAsync(_db)").Length - 1);
    }

    [Fact]
    public void Both_apps_make_the_library_at_start_up_and_superadmin_has_it_on_its_menu()
    {
        foreach (var app in new[] { "IPRO.Web", "IPRO.Admin" })
        {
            Assert.Contains("StartupSchemaRepair.EnsureStockPictureSchemaAsync(db)", File.ReadAllText(Path.Combine(RepoRoot(), "src", app, "Program.cs")));
        }
        Assert.Contains("href=\"/StockPictures\"", File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Admin", "Views", "Shared", "_Layout.cshtml")));
        Assert.Contains(("StockPictures", "Url"), BlobReferences.UrlColumns);
        Assert.Contains(("StockPictures", "BannerUrl"), BlobReferences.UrlColumns);
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    private static StockPicturesController Admin(IPRODbContext db, IBlobStorageService blobs, IAdminAuditLogService audit)
    {
        var services = new ServiceCollection();
        services.AddSingleton(blobs);
        var controller = new StockPicturesController(db, audit, services.BuildServiceProvider(), new ConfigurationBuilder().AddInMemoryCollection().Build());
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "admin") }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new TempDataDictionary(context, new NullTempData());
        return controller;
    }

    private static byte[] Jpeg(int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        surface.Canvas.Clear(new SKColor(40, 90, 160));
        using var paint = new SKPaint { Color = new SKColor(240, 200, 60) };
        surface.Canvas.DrawRect(width / 4f, height / 4f, width / 2f, height / 2f, paint);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
        return data.ToArray();
    }

    private static FormFile Picture(byte[] bytes, string name) =>
        new(new MemoryStream(bytes), 0, bytes.Length, "pictures", name) { Headers = new HeaderDictionary(), ContentType = "image/jpeg" };

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    private sealed class KeepingBlob : IBlobStorageService
    {
        public Dictionary<string, (byte[] Bytes, string Container, string ContentType, bool Private)> Stored { get; } = new();

        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate)
        {
            using var copy = new MemoryStream();
            fileStream.CopyTo(copy);
            var url = $"https://blob.example.test/{containerName}/{Guid.NewGuid():N}_{fileName}";
            Stored[url] = (copy.ToArray(), containerName, contentType, isPrivate);
            return Task.FromResult(url);
        }
        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(true);
        public Task<Stream?> DownloadAsync(string blobUrl) => Task.FromResult<Stream?>(null);
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://blob.example.test/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    private sealed class RecordingAudit : IAdminAuditLogService
    {
        public List<(string Action, string Details)> Entries { get; } = new();
        public Task LogAsync(int adminUserId, string adminUsername, string action, string details)
        {
            Entries.Add((action, details));
            return Task.CompletedTask;
        }
    }

    private sealed class NullTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
