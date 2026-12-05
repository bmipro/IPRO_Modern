using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Admin.Models;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 20, group B: the SuperAdmin content screens.
//   A03-11  a starter block's site picture (/images/...), tel: and mailto: links were emptied and the block "saved"
//   A03-12  a starter page title with no letters a to z gave an empty page address, which was saved
//   A03-15  the content forms did not check lengths: an over-long value was an error page and a lost edit
//   A03-16  turning a card design's sends to unsubscribed clients on left no specific audit record
//   A03-18  an e-card picture's size came from hidden form fields, not from the file
//   A03-19  the "put the previous site back" button dropped off the list after 30 later packages
public class Batch20AdminContentTests
{
    // ---- A03-15: lengths ---------------------------------------------------------------------------------------

    [Fact]
    public async Task An_overlong_newsletter_template_subject_is_refused_with_a_message_and_nothing_is_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var controller = Prepare(new NewsletterTemplatesController(new UnitOfWork(db), new RecordingAudit()));

        var result = await controller.Edit(new NewsLetterTemplate
        {
            Name = "B20 newsletter", Subject = new string('s', 250), HtmlBody = "<p>Hello</p>", TextBody = "Hello", IsActive = true
        });

        Assert.IsType<ViewResult>(result);
        Assert.Contains(controller.ModelState[string.Empty]!.Errors, e => e.ErrorMessage == "Subject line can be at most 200 characters. This one has 250.");
        db.ChangeTracker.Clear();
        Assert.False(await db.NewsLetterTemplates.AnyAsync(t => t.Name == "B20 newsletter"));
    }

    [Fact]
    public async Task An_overlong_letter_template_name_is_refused_with_a_message_and_nothing_is_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var controller = Prepare(new ELetterTemplatesController(db, new RecordingAudit()));

        var result = await controller.Edit(new ELetterTemplate
        {
            Key = "b20-letter", Name = new string('n', 121), Subject = "Hello", Body = "<p>Dear client</p>", IsActive = true
        });

        Assert.IsType<ViewResult>(result);
        Assert.Contains(controller.ModelState[string.Empty]!.Errors, e => e.ErrorMessage == "Template name can be at most 120 characters. This one has 121.");
        db.ChangeTracker.Clear();
        Assert.False(await db.ELetterTemplates.AnyAsync(t => t.Key == "b20-letter"));
    }

    [Fact]
    public async Task An_overlong_card_design_name_is_refused_with_a_message_and_nothing_is_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var controller = CardController(db, new RecordingAudit());

        var result = await controller.Edit(Generated("b20-long-name", new string('d', 121)), null);

        Assert.IsType<ViewResult>(result);
        Assert.Contains(controller.ModelState[string.Empty]!.Errors, e => e.ErrorMessage == "Design name can be at most 120 characters. This one has 121.");
        db.ChangeTracker.Clear();
        Assert.False(await db.ECardDesigns.AnyAsync(d => d.Key == "b20-long-name"));
    }

    [Fact]
    public async Task An_overlong_starter_page_description_or_block_heading_is_refused_with_a_message()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var businessType = BusinessType();

        var create = StarterController(db);
        Assert.IsType<RedirectToActionResult>(await create.SavePage(0, businessType, null, "Services", "services", "", "", new string('m', 321), false, true, true));
        Assert.Equal("SEO Description can be at most 320 characters. This one has 321.", create.TempData["Error"]);
        db.ChangeTracker.Clear();
        Assert.False(await db.WebsiteStarterPages.AnyAsync(p => p.BusinessType == businessType));

        var (pageId, blockId) = await SeedStarterBlockAsync(db, businessType);
        var update = StarterController(db);
        Assert.IsType<RedirectToActionResult>(await update.UpdateBlock(blockId, new string('h', 221), "", "Body", "", "", "", true));
        Assert.Equal("Heading can be at most 220 characters. This one has 221.", update.TempData["Error"]);
        db.ChangeTracker.Clear();
        Assert.Equal("Before", (await db.WebsiteStarterBlocks.AsNoTracking().SingleAsync(b => b.Id == blockId)).Heading);
        Assert.True(pageId > 0);
    }

    // ---- A03-12: an empty page address --------------------------------------------------------------------------

    [Fact]
    public async Task A_starter_page_whose_title_gives_no_address_is_refused_and_not_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var businessType = BusinessType();
        // Two CJK characters, built from their code points so this file stays ASCII.
        var title = new string(new[] { (char)0x65E5, (char)0x672C });

        var controller = StarterController(db);
        var result = Assert.IsType<RedirectToActionResult>(await controller.SavePage(0, businessType, null, title, "", "", "", "", false, true, true));

        Assert.Equal("Create", result.ActionName);
        Assert.Contains("would have no address", controller.TempData["Error"] as string);
        db.ChangeTracker.Clear();
        Assert.False(await db.WebsiteStarterPages.AnyAsync(p => p.BusinessType == businessType));
    }

    // ---- A03-11: what a starter block keeps --------------------------------------------------------------------

    [Fact]
    public async Task A_starter_block_keeps_a_site_picture_a_phone_link_and_an_email_link()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (_, blockId) = await SeedStarterBlockAsync(db, BusinessType());

        var first = StarterController(db);
        Assert.IsType<RedirectToActionResult>(await first.UpdateBlock(blockId, "Call us", "", "Body", "/images/starter-banners/b20-office.jpg", "Call", "tel:(416)-555-0199", true));
        Assert.Equal("Starter block saved.", first.TempData["Success"]);
        Assert.Null(first.TempData["Error"]);
        db.ChangeTracker.Clear();
        var block = await db.WebsiteStarterBlocks.AsNoTracking().SingleAsync(b => b.Id == blockId);
        Assert.Equal("/images/starter-banners/b20-office.jpg", block.ImageUrl);
        Assert.Equal("tel:(416)-555-0199", block.ButtonUrl);

        Assert.IsType<RedirectToActionResult>(await StarterController(db).UpdateBlock(blockId, "Write to us", "", "Body", "/images/starter-banners/b20-office.jpg", "Email", "mailto:office@example.com", true));
        db.ChangeTracker.Clear();
        Assert.Equal("mailto:office@example.com", (await db.WebsiteStarterBlocks.AsNoTracking().SingleAsync(b => b.Id == blockId)).ButtonUrl);
    }

    [Fact]
    public async Task A_refused_starter_block_picture_or_link_keeps_the_previous_one_and_is_named_on_the_screen()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (_, blockId) = await SeedStarterBlockAsync(db, BusinessType());

        var controller = StarterController(db);
        Assert.IsType<RedirectToActionResult>(await controller.UpdateBlock(blockId, "New heading", "", "Body", "javascript:alert(1)", "Go", "//elsewhere.example/page", true));

        var error = Assert.IsType<string>(controller.TempData["Error"]);
        Assert.Contains("\"javascript:alert(1)\"", error);
        Assert.Contains("\"//elsewhere.example/page\"", error);
        db.ChangeTracker.Clear();
        var block = await db.WebsiteStarterBlocks.AsNoTracking().SingleAsync(b => b.Id == blockId);
        Assert.Equal("New heading", block.Heading);                              // the rest of the block is saved
        Assert.Equal("https://blob.example.test/starter-content/before.jpg", block.ImageUrl);
        Assert.Equal("/contact", block.ButtonUrl);
    }

    // ---- A03-16: the audit names the unsubscribe switch --------------------------------------------------------

    [Fact]
    public async Task Turning_a_designs_sends_to_unsubscribed_clients_on_is_named_in_the_audit_entry()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        Assert.IsType<RedirectToActionResult>(await CardController(db, new RecordingAudit()).Edit(Generated("b20-audit", "Audit card"), null));
        db.ChangeTracker.Clear();
        var saved = await db.ECardDesigns.AsNoTracking().SingleAsync(d => d.Key == "b20-audit");
        Assert.False(saved.SendAfterUnsubscribe);

        var audit = new RecordingAudit();
        var posted = Generated("b20-audit", "Audit card");
        posted.Id = saved.Id;
        posted.SendAfterUnsubscribe = true;
        posted.IsActive = false;
        Assert.IsType<RedirectToActionResult>(await CardController(db, audit).Edit(posted, null));

        var entry = Assert.Single(audit.Entries, e => e.Action == "ECardDesignEdit");
        Assert.Contains("sends to unsubscribed clients: OFF -> ON", entry.Details);
        Assert.Contains("offered to advisers: ON -> OFF", entry.Details);
        db.ChangeTracker.Clear();
        Assert.True((await db.ECardDesigns.AsNoTracking().SingleAsync(d => d.Id == saved.Id)).SendAfterUnsubscribe);
    }

    // ---- A03-18: the picture's size from the file ---------------------------------------------------------------

    [Fact]
    public async Task A_card_pictures_size_is_read_from_the_file_not_from_the_forms_hidden_fields()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        // A new design submitted before the page's script filled the size in: 0 x 0 on the form.
        var fresh = new ECardDesign { Key = "b20-size", Occasion = "Birthday", Name = "Size card", Kind = ECardArtKinds.Image, IsActive = true, Width = 0, Height = 0 };
        Assert.IsType<RedirectToActionResult>(await CardController(db, new RecordingAudit(), withStorage: true).Edit(fresh, Png(40, 30)));
        db.ChangeTracker.Clear();
        var saved = await db.ECardDesigns.AsNoTracking().SingleAsync(d => d.Key == "b20-size");
        Assert.Equal((40, 30), (saved.Width, saved.Height));

        // A picture replaced while the form still holds the old one's size.
        var replaced = new ECardDesign
        {
            Id = saved.Id, Key = saved.Key, Occasion = "Birthday", Name = "Size card", Kind = ECardArtKinds.Image, ImageUrl = saved.ImageUrl,
            IsActive = true, Width = 40, Height = 30
        };
        Assert.IsType<RedirectToActionResult>(await CardController(db, new RecordingAudit(), withStorage: true).Edit(replaced, Png(1200, 900)));
        db.ChangeTracker.Clear();
        var after = await db.ECardDesigns.AsNoTracking().SingleAsync(d => d.Id == saved.Id);
        Assert.Equal((1200, 900), (after.Width, after.Height));
    }

    // ---- A03-19: the package on the site stays listed -----------------------------------------------------------

    [Fact]
    public async Task The_package_on_the_site_stays_listed_with_its_put_back_button_after_thirty_later_packages()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await BuilderImport571Tests.SeedSiteAsync(db);

        var applied = new WebsiteBuilderImport
        {
            AgentUserId = site.AgentUserId, AgentWebsiteId = site.Id, Status = WebsiteBuilderImportStatus.Applied, FileName = "on-the-site.zip",
            PackageSha256 = new string('a', 64), TemplateName = "On the site", AppliedAt = DateTime.UtcNow.AddDays(-40), SnapshotJson = "{}"
        };
        db.WebsiteBuilderImports.Add(applied);
        await db.SaveChangesAsync();
        for (var i = 0; i < 31; i++)
        {
            db.WebsiteBuilderImports.Add(new WebsiteBuilderImport
            {
                AgentUserId = site.AgentUserId, AgentWebsiteId = site.Id, Status = WebsiteBuilderImportStatus.Discarded, FileName = $"later-{i}.zip",
                PackageSha256 = new string('b', 64), TemplateName = "Later", ClosedAt = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var model = Assert.IsType<BuilderImportIndexViewModel>(Assert.IsType<ViewResult>(await BuilderController(db).Index(site.AgentUserId)).Model);

        Assert.Equal(applied.Id, model.RestorableId);
        Assert.Equal(31, model.Imports.Count);                                  // the newest 30, and the one on the site
        Assert.Equal(applied.Id, model.Imports.Last().Id);
        Assert.Equal(30, model.Imports.Count(i => i.Status == WebsiteBuilderImportStatus.Discarded));
    }

    // ---- harness -------------------------------------------------------------------------------------------------

    private static string BusinessType() => ($"B20-{Guid.NewGuid():N}")[..24];

    private static ECardDesign Generated(string key, string name) => new()
    {
        Key = key, Occasion = "Birthday", Name = name, Kind = ECardArtKinds.Generated, Accent = "#1e3a8a", Emoji = "*", IsActive = true
    };

    private static async Task<(int PageId, int BlockId)> SeedStarterBlockAsync(IPRODbContext db, string businessType)
    {
        var page = new WebsiteStarterPage { BusinessType = businessType, Title = "About", Slug = "about", NavigationLabel = "About", IsActive = true };
        db.WebsiteStarterPages.Add(page);
        await db.SaveChangesAsync();
        var block = new WebsiteStarterBlock
        {
            WebsiteStarterPageId = page.Id, BlockType = WebsiteBlockTypes.Hero, Heading = "Before", Body = "Body",
            ImageUrl = "https://blob.example.test/starter-content/before.jpg", ButtonText = "Contact", ButtonUrl = "/contact"
        };
        db.WebsiteStarterBlocks.Add(block);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (page.Id, block.Id);
    }

    // A PNG of the given size: the signature and the IHDR chunk are all a size reader needs.
    private static IFormFile Png(int width, int height)
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
        bytes.AddRange(BigEndian(width));
        bytes.AddRange(BigEndian(height));
        bytes.AddRange(new byte[] { 8, 2, 0, 0, 0, 0, 0, 0, 0 });
        bytes.AddRange(new byte[64]);
        var stream = new MemoryStream(bytes.ToArray());
        return new FormFile(stream, 0, stream.Length, "artwork", "card.png") { Headers = new HeaderDictionary(), ContentType = "image/png" };
    }

    private static byte[] BigEndian(int value) => new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };

    private static T Prepare<T>(T controller) where T : Controller
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "admin") }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new TempDataDictionary(context, new NullTempData());
        return controller;
    }

    private static StarterContentController StarterController(IPRODbContext db) =>
        Prepare(new StarterContentController(db, new RecordingAudit(), new ServiceCollection().BuildServiceProvider()));

    private static ECardDesignsController CardController(IPRODbContext db, IAdminAuditLogService audit, bool withStorage = false)
    {
        var services = new ServiceCollection();
        if (withStorage) services.AddSingleton<IBlobStorageService>(new FakeBlob());
        return Prepare(new ECardDesignsController(db, services.BuildServiceProvider(), audit, new ConfigurationBuilder().AddInMemoryCollection().Build()));
    }

    private static BuilderImportsController BuilderController(IPRODbContext db)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["App:PortalBaseUrl"] = "https://portal.example.test/" })
            .Build();
        return Prepare(new BuilderImportsController(db, new PackageEntitlementService(new UnitOfWork(db), db), new RecordingAudit(),
            configuration, new ServiceCollection().BuildServiceProvider()));
    }

    [Fact]
    public void A_turned_phone_photo_keeps_the_size_the_browser_showed()
    {
        // Header 4000x3000, browser turned it and posted 3000x4000: the posted size is the one people see.
        Assert.Equal((3000, 4000), IPRO.Admin.Controllers.ECardDesignsController.ChooseArtworkSize(4000, 3000, 3000, 4000));
        // Any other posted numbers: the header wins, as A03-18 asks.
        Assert.Equal((4000, 3000), IPRO.Admin.Controllers.ECardDesignsController.ChooseArtworkSize(4000, 3000, 600, 400));
        Assert.Equal((4000, 3000), IPRO.Admin.Controllers.ECardDesignsController.ChooseArtworkSize(4000, 3000, 0, 0));
        Assert.Equal((500, 500), IPRO.Admin.Controllers.ECardDesignsController.ChooseArtworkSize(500, 500, 500, 500));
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

    private sealed class FakeBlob : IBlobStorageService
    {
        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) =>
            Task.FromResult($"https://blob.example.test/{containerName}/{Guid.NewGuid():N}-{fileName}");
        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(true);
        public Task<Stream?> DownloadAsync(string blobUrl) => Task.FromResult<Stream?>(null);
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://blob.example.test/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    private sealed class NullTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
