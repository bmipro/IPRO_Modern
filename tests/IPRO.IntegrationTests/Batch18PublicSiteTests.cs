using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: batch 18, group B (public websites).
//   W07-11  a download or a Did You Know sign-up is taken only from a visible block on a published page
//   W07-12  a proxied picture whose name holds '#', '?' or a real "%20" loads
//   W07-17  blog post dates are the adviser's own calendar day
//   W07-18  an open blog post names its own title, summary and canonical address
//   W07-24  a lead-magnet file missing from storage is a 404, not the error page
//   W07-28  a required choice question answered with a made-up option counts as unanswered
public class Batch18PublicSiteTests
{
    private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";

    // ---------------------------------------------------------------- W07-11

    [Fact]
    public async Task A_download_link_is_given_only_for_a_visible_block_on_a_published_page()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var document = new AgentDocument { AgentUserId = site.AgentId, FileName = "checklist.pdf", BlobUrl = "https://files.example.test/agent-documents/checklist.pdf", ContentType = "application/pdf" };
        db.Add(document);
        await db.SaveChangesAsync();
        var settings = new WebsiteLeadMagnetSettings { AgentDocumentId = document.Id }.ToJson();

        var published = new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "Downloads", Slug = "downloads", NavigationLabel = "Downloads", IsPublished = true };
        var draft = new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "Coming soon", Slug = "coming-soon", NavigationLabel = "Coming soon", IsPublished = false };
        db.AddRange(published, draft);
        await db.SaveChangesAsync();
        var shown = new WebsiteContentBlock { WebsitePageId = published.Id, BlockType = WebsiteBlockTypes.LeadMagnet, Heading = "Checklist", IsVisible = true, SettingsJson = settings };
        var hidden = new WebsiteContentBlock { WebsitePageId = published.Id, BlockType = WebsiteBlockTypes.LeadMagnet, Heading = "Withdrawn", IsVisible = false, SettingsJson = settings };
        var onDraft = new WebsiteContentBlock { WebsitePageId = draft.Id, BlockType = WebsiteBlockTypes.LeadMagnet, Heading = "Not yet", IsVisible = true, SettingsJson = settings };
        db.AddRange(shown, hidden, onDraft);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // The visible block on a published page earns its link, as before.
        var ok = await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.LeadMagnet, "reader-1@example.test", "/downloads", leadMagnetBlockId: shown.Id);
        Assert.Contains("&dl=", ok);

        // A hidden block and a block on a draft page give none. (Before: both gave a 30-minute link.)
        var fromHidden = await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.LeadMagnet, "reader-2@example.test", "/downloads", leadMagnetBlockId: hidden.Id);
        Assert.Equal("/downloads?submitted=leadmagnet", fromHidden);
        var fromDraft = await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.LeadMagnet, "reader-3@example.test", "/downloads", leadMagnetBlockId: onDraft.Id);
        Assert.Equal("/downloads?submitted=leadmagnet", fromDraft);
    }

    [Fact]
    public async Task A_did_you_know_sign_up_on_a_hidden_block_or_a_draft_page_queues_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var published = new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "Tips", Slug = "tips", NavigationLabel = "Tips", IsPublished = true };
        var draft = new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "Draft tips", Slug = "draft-tips", NavigationLabel = "Draft tips", IsPublished = false };
        var article = new Article { AgentUserId = site.AgentId, Title = "Tip 1", Content = "<p>A tip.</p>", IsPublished = true };
        db.AddRange(published, draft, article);
        await db.SaveChangesAsync();
        var settings = new WebsiteDidYouKnowSettings { ArticleIds = new List<int> { article.Id } }.ToJson();
        var shown = new WebsiteContentBlock { WebsitePageId = published.Id, BlockType = WebsiteBlockTypes.DidYouKnow, Heading = "Did you know?", IsVisible = true, SettingsJson = settings };
        var hidden = new WebsiteContentBlock { WebsitePageId = published.Id, BlockType = WebsiteBlockTypes.DidYouKnow, Heading = "Hidden", IsVisible = false, SettingsJson = settings };
        var onDraft = new WebsiteContentBlock { WebsitePageId = draft.Id, BlockType = WebsiteBlockTypes.DidYouKnow, Heading = "Draft", IsVisible = true, SettingsJson = settings };
        db.AddRange(shown, hidden, onDraft);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        async Task<int> QueuedForAsync(string email) =>
            await db.DidYouKnowEmailQueueItems.AsNoTracking().CountAsync(q => db.Clients.Any(c => c.Id == q.ClientId && c.Email == email));

        Assert.Equal("/tips?submitted=didyouknow&q=1",
            await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.DidYouKnow, "curious-1@example.test", "/tips", didYouKnowBlockId: shown.Id));
        Assert.Equal(1, await QueuedForAsync("curious-1@example.test"));

        Assert.Equal("/tips?submitted=didyouknow&q=0",
            await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.DidYouKnow, "curious-2@example.test", "/tips", didYouKnowBlockId: hidden.Id));
        Assert.Equal(0, await QueuedForAsync("curious-2@example.test"));

        Assert.Equal("/tips?submitted=didyouknow&q=0",
            await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.DidYouKnow, "curious-3@example.test", "/tips", didYouKnowBlockId: onDraft.Id));
        Assert.Equal(0, await QueuedForAsync("curious-3@example.test"));
    }

    // ---------------------------------------------------------------- W07-24

    [Fact]
    public async Task A_lead_magnet_file_missing_from_storage_is_not_found_not_an_error()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var document = new AgentDocument { AgentUserId = site.AgentId, FileName = "gone.pdf", BlobUrl = "https://files.example.test/agent-documents/gone.pdf", ContentType = "application/pdf" };
        db.Add(document);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var expires = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();
        var token = platform.Keys.CreateProtector("IPRO.Web.PublicWebsite.LeadMagnetDownload.v1").Protect($"{document.Id}|{site.AgentId}|{expires}");

        // Storage throws for a file that is gone, as the real one does. (Before: the exception reached the error page.)
        var controller = Public(db, platform, site.Host, new MissingFiles());
        Assert.IsType<NotFoundResult>(await controller.DownloadLeadMagnet(token));
    }

    // ---------------------------------------------------------------- W07-28

    [Fact]
    public async Task A_required_choice_answered_with_a_made_up_option_is_turned_down()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var form = new WebsiteForm { AgentUserId = site.AgentId, Title = "Request a meeting", IsActive = true };
        db.Add(form);
        await db.SaveChangesAsync();
        var office = new WebsiteFormField { WebsiteFormId = form.Id, FieldType = WebsiteFormFieldTypes.Dropdown, Label = "Preferred office", IsRequired = true, SortOrder = 1 };
        db.Add(office);
        await db.SaveChangesAsync();
        db.AddRange(
            new WebsiteFormFieldOption { WebsiteFormFieldId = office.Id, Text = "Toronto", SortOrder = 1 },
            new WebsiteFormFieldOption { WebsiteFormFieldId = office.Id, Text = "Ottawa", SortOrder = 2 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // "x" is no option of the question: it is missing, the form comes back. (Before: saved without the answer.)
        var madeUp = await SubmitFormAsync(db, platform, site.Host, form.Id, office.Id, "made-up@example.test", "x");
        Assert.Equal("/meet", madeUp);
        Assert.False(await db.WebsiteLeads.AnyAsync(l => l.Email == "made-up@example.test"));

        // A real option is taken, as before.
        var real = await SubmitFormAsync(db, platform, site.Host, form.Id, office.Id, "real@example.test", "Ottawa");
        Assert.Equal($"/meet?submitted=form&formId={form.Id}", real);
        Assert.True(await db.WebsiteLeads.AnyAsync(l => l.Email == "real@example.test"));
    }

    // ---------------------------------------------------------------- W07-12

    [Theory]
    [InlineData("0a1b_Logo #2.png")]
    [InlineData("0a1b_what?.png")]
    [InlineData("0a1b_50%20off.png")]
    [InlineData("0a1b_plain name.png")]
    public async Task A_proxied_picture_is_asked_of_storage_under_its_exact_name(string nameAsTheRequestGivesIt)
    {
        var blobs = new RecordingPictures();
        var result = await Media(blobs).Get("agent-logos", nameAsTheRequestGivesIt);

        Assert.IsType<FileStreamResult>(result);
        var asked = Assert.Single(blobs.Asked);
        // What the storage layer reads out of the address (BlobStorageService.ParseBlobUrl: split, then one decode).
        var parts = new Uri(asked).AbsolutePath.TrimStart('/').Split('/', 2);
        Assert.Equal("agent-logos", Uri.UnescapeDataString(parts[0]));
        Assert.Equal(nameAsTheRequestGivesIt, Uri.UnescapeDataString(parts[1]));
    }

    [Theory]
    [InlineData("%2e%2e/agent-documents/x.pdf")]
    [InlineData("../agent-documents/x.pdf")]
    [InlineData("%252e%252e/agent-documents/x.pdf")]
    public async Task A_proxied_path_that_hides_a_step_out_of_its_container_is_still_refused(string path)
    {
        var blobs = new RecordingPictures();
        Assert.IsType<NotFoundResult>(await Media(blobs).Get("agent-logos", path));
        Assert.Empty(blobs.Asked);
    }

    // ---------------------------------------------------------------- W07-17

    [Fact]
    public void A_post_date_is_the_advisers_own_calendar_day()
    {
        // 4:30 p.m. on November 25 in British Columbia is 00:30 on the 26th in UTC.
        var publishedUtc = new DateTime(2026, 11, 26, 0, 30, 0, DateTimeKind.Utc);
        var vancouver = new AgentUser { TimeZone = AgentLocalTime.BritishColumbiaTimeZone };
        Assert.Equal(new DateTime(2026, 11, 25).ToString("MMMM d, yyyy"), PublicBlogPost.Date(publishedUtc, vancouver));
        // No zone set: the default (Eastern), as every other adviser date.
        Assert.Equal(new DateTime(2026, 11, 25).ToString("MMMM d, yyyy"), PublicBlogPost.Date(publishedUtc, new AgentUser()));
        // Morning in UTC is the same day everywhere in Canada.
        Assert.Equal(new DateTime(2026, 11, 26).ToString("MMMM d, yyyy"), PublicBlogPost.Date(new DateTime(2026, 11, 26, 18, 0, 0, DateTimeKind.Utc), vancouver));
    }

    [Theory]
    [InlineData(PublicSitePages.Modern)]
    [InlineData(PublicSitePages.Classic)]
    [InlineData(PublicSitePages.Editorial)]
    public async Task Every_design_prints_a_post_date_on_the_advisers_calendar(string design)
    {
        var site = PublicSitePages.Build(design, tweak: website => website.AgentUser.TimeZone = AgentLocalTime.BritishColumbiaTimeZone);
        var blog = site.Blogs.Values.Single();
        var evening = new Article { Id = 31, Title = "Year-end planning", Summary = "Five things to do before December 31.", PublishedAt = new DateTime(2026, 11, 26, 0, 30, 0, DateTimeKind.Utc), IsPublished = true };
        blog.Posts = new List<Article> { evening };

        var list = await PublicSitePages.RenderAsync(site.Model("resources"));
        Assert.Contains(new DateTime(2026, 11, 25).ToString("MMMM d, yyyy"), list);
        Assert.DoesNotContain(new DateTime(2026, 11, 26).ToString("MMMM d, yyyy"), list);

        blog.SelectedPost = evening;
        var open = await PublicSitePages.RenderAsync(site.Model("resources"));
        Assert.Contains(new DateTime(2026, 11, 25).ToString("MMMM d, yyyy"), open);
        Assert.DoesNotContain(new DateTime(2026, 11, 26).ToString("MMMM d, yyyy"), open);
    }

    [Fact]
    public void Every_design_asks_the_one_date_rule()
    {
        foreach (var design in new[] { "_ModernManagedPage", "_ClassicManagedPage", "_EditorialManagedPage" })
        {
            var view = Read($@"src\IPRO.Web\Views\PublicWebsite\{design}.cshtml");
            Assert.DoesNotContain("PublishedAt.Value.ToString(", view);
            Assert.Equal(2, view.Split("PublicBlogPost.Date(post.PublishedAt.Value, Model.Website.AgentUser)").Length - 1);
        }
    }

    // ---------------------------------------------------------------- W07-18

    [Theory]
    [InlineData(PublicSitePages.Modern)]
    [InlineData(PublicSitePages.Classic)]
    [InlineData(PublicSitePages.Editorial)]
    public async Task An_open_post_names_its_own_title_summary_and_address(string design)
    {
        var site = PublicSitePages.Build(design);
        var blog = site.Blogs.Values.Single();
        var post = blog.Posts.Single();

        // The list page names itself.
        var list = await PublicSitePages.RenderAsync(site.Model("resources"));
        Assert.Contains("<link rel=\"canonical\" href=\"https://rivers.example.test/resources\" />", list);
        Assert.DoesNotContain("?post=" + post.Id + "\" />", list);

        // The open post names itself. (Before: the list page's canonical address and title.)
        blog.SelectedPost = post;
        var open = await PublicSitePages.RenderAsync(site.Model("resources"));
        Assert.Contains($"<link rel=\"canonical\" href=\"https://rivers.example.test/resources?post={post.Id}\" />", open);
        Assert.Contains($"<meta property=\"og:url\" content=\"https://rivers.example.test/resources?post={post.Id}\" />", open);
        Assert.Contains($"<title>{post.Title} | Rivers Financial</title>", open);
        Assert.Contains($"<meta name=\"description\" content=\"{post.Summary}\" />", open);
        Assert.DoesNotContain("<link rel=\"canonical\" href=\"https://rivers.example.test/resources\" />", open);
    }

    [Fact]
    public void A_post_without_a_summary_keeps_the_page_description_and_a_post_without_a_title_the_page_title()
    {
        var post = new Article { Id = 5, Title = " ", Summary = "" };
        Assert.Equal("Blog | Rivers Financial", PublicBlogPost.Title(post, "Blog | Rivers Financial", "Rivers Financial"));
        Assert.Equal("The page's own words.", PublicBlogPost.Description(post, "The page's own words."));
        Assert.Equal("/news?post=5", PublicBlogPost.Address("/news", post));
        Assert.Equal("/?post=5", PublicBlogPost.Address("/", post));
    }

    // ---------------------------------------------------------------- harness

    private sealed class Platform
    {
        public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());
        public IDataProtectionProvider Keys { get; } = new EphemeralDataProtectionProvider();
        public TestEmailRecorder Email { get; } = new();
    }

    private sealed record SeededSite(int AgentId, int WebsiteId, string Host);

    // A published website on its own proven domain, as TwelfthBatch683BTests seeds one.
    private static async Task<SeededSite> SeedSiteAsync(IPRODbContext db)
    {
        var tag = Guid.NewGuid().ToString("N");
        var host = $"b18-{tag}"[..14] + ".example.test";
        var agent = new AgentUser
        {
            UserName = $"b18-{tag}"[..20], Email = $"b18-{tag}"[..14] + "@example.test",
            FirstName = "Dana", LastName = "Rivers", CompanyName = "Rivers Financial",
            DomainName = $"b18-{tag}"[..24], Country = "Canada", Province = "Ontario"
        };
        var template = new WebsiteTemplate { TemplateKey = $"tk-{tag}"[..16], Name = "Test", BusinessType = "All" };
        db.AddRange(agent, template);
        await db.SaveChangesAsync();
        var website = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, IsPublished = true, CustomDomain = host };
        db.Add(website);
        await db.SaveChangesAsync();
        db.Add(new AgentDomain { AgentUserId = agent.Id, AgentWebsiteId = website.Id, DomainName = host, WwwDomain = host, RootDomain = host, IsPrimary = true, OwnershipVerifiedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new SeededSite(agent.Id, website.Id, host);
    }

    private static EmailConsentService Consent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static PublicWebsiteController Public(IPRODbContext db, Platform platform, string host, IBlobStorageService? blob = null)
    {
        db.ChangeTracker.Clear();   // another request
        var controller = new PublicWebsiteController(db, new Lock583.GrantAll(), platform.Email, NullLogger<PublicWebsiteController>.Instance,
            new ConfigurationBuilder().Build(), platform.Keys, blob!, platform.Cache, Consent(db));
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        http.Request.Headers.UserAgent = Browser;
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.30");
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    private static string Captcha(Platform platform, long drawn) =>
        platform.Keys.CreateProtector("IPRO.Web.PublicWebsite.Captcha.v1").Protect($"7|{drawn}|{Guid.NewGuid():N}");

    // One post of a website's lead form, the security question answered right. Answers where the visitor is sent.
    private static async Task<string> SubmitAsync(IPRODbContext db, Platform platform, string host, string type, string email, string page,
        int? leadMagnetBlockId = null, int? didYouKnowBlockId = null)
    {
        var controller = Public(db, platform, host);
        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
        var result = await controller.SubmitLead(new WebsiteLeadFormViewModel
        {
            SubmissionType = type, ReturnPath = page,
            FirstName = "Dana", LastName = "Rivers", Email = email, ConsentGiven = true,
            LeadMagnetBlockId = leadMagnetBlockId, DidYouKnowBlockId = didYouKnowBlockId,
            FormStartedAt = drawn, CaptchaToken = Captcha(platform, drawn), CaptchaAnswer = "7"
        });
        db.ChangeTracker.Clear();
        return Assert.IsType<LocalRedirectResult>(result).Url;
    }

    // One post of a custom form with one answer. Answers where the visitor is sent.
    private static async Task<string> SubmitFormAsync(IPRODbContext db, Platform platform, string host, int formId, int fieldId, string email, string answer)
    {
        var controller = Public(db, platform, host);
        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
        var result = await controller.SubmitCustomForm(new WebsiteCustomFormViewModel
        {
            WebsiteFormId = formId, ReturnPath = "/meet",
            FirstName = "Dana", LastName = "Rivers", Email = email, ConsentGiven = true,
            FormStartedAt = drawn, CaptchaToken = Captcha(platform, drawn), CaptchaAnswer = "7",
            Answers = new List<CustomAnswerInput> { new() { FieldId = fieldId, Values = new List<string> { answer } } }
        });
        db.ChangeTracker.Clear();
        return Assert.IsType<LocalRedirectResult>(result).Url;
    }

    private static MediaController Media(IBlobStorageService blobs) =>
        new(blobs, NullLogger<MediaController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(PublicSitePages.RepoRoot(), relative)).Replace("\r\n", "\n");

    // Storage that has no files: it throws, as the real one does for a missing blob.
    private sealed class MissingFiles : IBlobStorageService
    {
        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(false);
        public Task<Stream?> DownloadAsync(string blobUrl) => throw new InvalidOperationException("The specified blob does not exist.");
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://files.example.test/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    // Storage that keeps every address it was asked for and answers each with a small picture. Its addresses are
    // built as the real service builds them (GetPublicUrl puts the name in as it is given).
    private sealed class RecordingPictures : IBlobStorageService
    {
        public List<string> Asked { get; } = new();
        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(false);
        public Task<Stream?> DownloadAsync(string blobUrl)
        {
            Asked.Add(blobUrl);
            return Task.FromResult<Stream?>(new MemoryStream(new byte[] { 1, 2, 3 }));
        }
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://pictures.blob.core.windows.net/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
