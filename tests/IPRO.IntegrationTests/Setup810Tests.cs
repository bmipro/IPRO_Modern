using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;
using H = IPRO.IntegrationTests.SiteHandoverReturn572Tests;

namespace IPRO.IntegrationTests;

// TODO 810, decisions 84 and 85 (the owner, 2026-12-28). ONE guided set-up from a new account to a website with its
// look and its first pages: Your business, Your look, Your pages, then a finish list read from the website itself.
// It needs no builder; afterwards the builder has one door, Edit my pages. And what his local tests of that day found:
// the look step shows his own words, Modern designs can look different (two banner styles), the logo is asked in step 1
// and stored at once, a preview's menu opens the previewed pages, the builder card knows when the website changed after
// builder work was started, and a stock picture that ships with the portal can be handed to the builder.
public class Setup810Tests
{
    // A real, tiny PNG (1 x 1): UploadedPicture judges a file by what it is.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray())).Replace("\r\n", "\n");

    private sealed class Blob : IBlobStorageService
    {
        public bool Down { get; set; }
        public List<(string Container, string File)> Uploads { get; } = new();
        public List<string> Deleted { get; } = new();
        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate)
        {
            if (Down) throw new InvalidOperationException("the picture store does not answer");
            Uploads.Add((containerName, fileName));
            return Task.FromResult($"https://blob.example.test/{containerName}/{Uploads.Count}-{fileName}");
        }
        public Task<bool> DeleteAsync(string blobUrl) { Deleted.Add(blobUrl); return Task.FromResult(true); }
        public Task<Stream?> DownloadAsync(string blobUrl) => Task.FromResult<Stream?>(null);
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://blob.example.test/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static SetupController Setup(IPRODbContext db, int agentId, Blob? blob = null)
    {
        db.ChangeTracker.Clear();   // another request
        var controller = new SetupController(db, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build(), blob ?? new Blob());
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString(CultureInfo.InvariantCulture)) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new TempDataDictionary(context, new NoTempData());
        return controller;
    }

    private static IFormFile Upload(byte[] bytes, string name) => new FormFile(new MemoryStream(bytes), 0, bytes.Length, "logo", name);

    // A site with a Home page (banner and a services list) and an About page.
    private static async Task<(int HomeId, int AboutId, int HeroId, int ServicesId, int AboutBlockId)> PagesAsync(IPRODbContext db, int websiteId)
    {
        var old = DateTime.UtcNow.AddDays(-3);
        var hero = new WebsiteContentBlock { BlockType = WebsiteBlockTypes.Hero, Heading = "Good work starts with a conversation.", Subheading = "Tell us what you need.", SortOrder = 0, UpdatedAt = old, CreatedAt = old };
        var services = new WebsiteContentBlock { BlockType = WebsiteBlockTypes.Services, Heading = "What we do", Body = "One\nTwo", SortOrder = 1, UpdatedAt = old, CreatedAt = old };
        var about = new WebsiteContentBlock { BlockType = WebsiteBlockTypes.Text, Heading = "About us", Body = "We take pride in doing careful work.", SortOrder = 0, UpdatedAt = old, CreatedAt = old };
        var home = new WebsitePage { AgentWebsiteId = websiteId, Title = "Home", Slug = "home", NavigationLabel = "Home", IsHomePage = true, IsPublished = true, SortOrder = 0, Blocks = { hero, services }, UpdatedAt = old, CreatedAt = old };
        var aboutPage = new WebsitePage { AgentWebsiteId = websiteId, Title = "About", Slug = "about", NavigationLabel = "About", IsPublished = true, SortOrder = 1, Blocks = { about }, UpdatedAt = old, CreatedAt = old };
        db.WebsitePages.AddRange(home, aboutPage);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (home.Id, aboutPage.Id, hero.Id, services.Id, about.Id);
    }

    private static async Task ReadyDraftAsync(IPRODbContext db, int agentId, string setup, params FirstPagesProposedPage[] pages)
    {
        var draft = await db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == agentId);
        if (draft == null) db.FirstPagesDrafts.Add(draft = new FirstPagesDraft { AgentUserId = agentId });
        draft.Status = FirstPagesStatus.Ready;
        draft.Set(new FirstPagesAnswers { Profession = "Plumber", Area = "Toronto and the GTA", Setup = setup });
        draft.Set(pages.ToList());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static FirstPagesProposedPage Proposed(int pageId, string title, params (int BlockId, string Heading)[] blocks) => new()
    {
        PageId = pageId, Title = title,
        Blocks = blocks.Select(b => new FirstPagesProposedBlock { BlockId = b.BlockId, Heading = b.Heading, Subheading = "From your answers.", Body = "Toronto and the GTA." }).ToList()
    };

    // ---------------------------------------------------------------- the three steps (decision 84)

    [Fact]
    public async Task The_set_up_goes_business_look_pages_and_finish_and_the_Dashboard_resumes_it_where_it_was_left()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var now = DateTime.UtcNow;

        // A new account that has not begun: the one card says Set up your website.
        Assert.Equal(1, await SetupController.ResumeStepAsync(db, agentId, now));
        Assert.False(await SetupController.InSetupAsync(db, agentId));
        Assert.IsType<ViewResult>(await Setup(db, agentId).Index());

        // Step 1 needs the line of work, and nothing else.
        var missing = Setup(db, agentId);
        // 811: the form comes back with what was typed (it used to redirect, and the other answers were lost).
        var back = Assert.IsType<ViewResult>(await missing.Business(new FirstPagesController.AnswersForm { Profession = "  ", Area = "Toronto" }));
        Assert.Equal("Toronto", Assert.IsType<SetupController.Screen>(back.Model).Form.Area);
        Assert.Contains("line of work", (string)missing.TempData["Error"]!);
        Assert.False(await db.FirstPagesDrafts.AnyAsync(d => d.AgentUserId == agentId));

        // With answers the pages are written while the adviser picks a look: straight to step 2.
        var next = Assert.IsType<RedirectToActionResult>(await Setup(db, agentId).Business(new FirstPagesController.AnswersForm
        {
            Profession = "Plumber", Services = "Drains, water heaters", Area = "Toronto and the GTA", SetsYouApart = "A quote before any work"
        }));
        Assert.Equal("Look", next.ActionName);
        db.ChangeTracker.Clear();
        var draft = await db.FirstPagesDrafts.AsNoTracking().SingleAsync(d => d.AgentUserId == agentId);
        Assert.Equal(FirstPagesStatus.Writing, draft.Status);
        Assert.Equal(SetupSteps.Look, draft.Answers().Setup);
        Assert.Equal("Toronto and the GTA", draft.Answers().Area);
        Assert.Equal("Plumber", (await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId)).Profession);
        Assert.Equal(2, await SetupController.ResumeStepAsync(db, agentId, now));
        Assert.True(await SetupController.InSetupAsync(db, agentId));
        // The front door takes the adviser back to the step they left at, and step 2 is the Design page in its set-up dress.
        Assert.Equal("Look", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId).Index()).ActionName);
        var look = Assert.IsType<RedirectToActionResult>(await Setup(db, agentId).Look());
        Assert.Equal("Design", look.ActionName);
        Assert.Equal("Website", look.ControllerName);

        // "Keep the design I have and go on": step 3.
        Assert.Equal("Pages", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId).KeepLook()).ActionName);
        Assert.Equal(3, await SetupController.ResumeStepAsync(db, agentId, now));
        Assert.Equal("Pages", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId).Index()).ActionName);

        // Finish: the set-up is done and the card no longer resumes a step.
        Assert.Equal("Done", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId).Finish()).ActionName);
        db.ChangeTracker.Clear();
        Assert.Equal(SetupSteps.Done, (await db.FirstPagesDrafts.AsNoTracking().SingleAsync(d => d.AgentUserId == agentId)).Answers().Setup);
        Assert.Equal(0, await SetupController.ResumeStepAsync(db, agentId, now));
        Assert.False(await SetupController.InSetupAsync(db, agentId));
    }

    [Fact]
    public async Task Only_a_line_of_work_or_AI_switched_off_keeps_the_starter_wording_and_Not_now_ends_the_offer()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (bare, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (aiOff, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (later, _) = await Batch21WebsiteTests.AdviserAsync(db);
        // The switch is SuperAdmin's (the account's own saves never write it), so it is set as SuperAdmin sets it.
        await db.AgentUsers.Where(a => a.Id == aiOff).ExecuteUpdateAsync(s => s.SetProperty(a => a.AiDisabled, true));

        await Setup(db, bare).Business(new FirstPagesController.AnswersForm { Profession = "Electrician" });
        await Setup(db, aiOff).Business(new FirstPagesController.AnswersForm { Profession = "Lawyer", Area = "Ottawa", Services = "Wills" });
        db.ChangeTracker.Clear();
        foreach (var id in new[] { bare, aiOff })
        {
            var draft = await db.FirstPagesDrafts.AsNoTracking().SingleAsync(d => d.AgentUserId == id);
            Assert.Equal(FirstPagesStatus.Skipped, draft.Status);       // nothing is sent to the AI
            Assert.Equal(SetupSteps.Look, draft.Answers().Setup);       // the look is still chosen
        }

        // "Not now": the card goes and nothing is asked again.
        Assert.IsType<RedirectResult>(await Setup(db, later).Later());
        Assert.Equal(0, await SetupController.ResumeStepAsync(db, later, DateTime.UtcNow));
        Assert.False(await SetupController.InSetupAsync(db, later));
    }

    [Fact]
    public async Task Use_all_pages_writes_the_drafted_wording_stamps_the_sections_and_finishes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var (otherAgent, otherSite) = await Batch21WebsiteTests.AdviserAsync(db);
        var site = await PagesAsync(db, websiteId);
        var theirs = await PagesAsync(db, otherSite);
        await ReadyDraftAsync(db, agentId, SetupSteps.Pages,
            Proposed(site.HomeId, "Home", (site.HeroId, "Plumbing for Toronto and the GTA"), (site.ServicesId, "What we do")),
            // A block of another adviser's page named in my draft is never written.
            Proposed(site.AboutId, "About", (site.AboutBlockId, "About our plumbers"), (theirs.AboutBlockId, "Not mine")));
        var before = DateTime.UtcNow.AddSeconds(-2);

        var view = Assert.IsType<ViewResult>(await Setup(db, agentId).Pages());
        var screen = Assert.IsType<SetupController.Screen>(view.Model);
        Assert.Equal(FirstPagesStatus.Ready, screen.Status);
        Assert.Equal(2, screen.Pages.Count);

        Assert.Equal("Done", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId).UseAll()).ActionName);
        db.ChangeTracker.Clear();
        var hero = await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == site.HeroId);
        Assert.Equal("Plumbing for Toronto and the GTA", hero.Heading);
        Assert.True(hero.UpdatedAt >= before, "a section the wording was used on is stamped, as the page editor stamps one");
        Assert.Equal("list", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == site.ServicesId)).LayoutVariant);   // 792
        Assert.Equal("About our plumbers", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == site.AboutBlockId)).Heading);
        Assert.Equal("About us", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == theirs.AboutBlockId)).Heading);
        var draft = await db.FirstPagesDrafts.AsNoTracking().SingleAsync(d => d.AgentUserId == agentId);
        Assert.Equal(FirstPagesStatus.Done, draft.Status);
        Assert.Equal(SetupSteps.Done, draft.Answers().Setup);
        Assert.All(draft.Proposal(), p => Assert.Equal(FirstPagesProposedPage.Used, p.Decision));
        Assert.False(await db.FirstPagesDrafts.AnyAsync(d => d.AgentUserId == otherAgent));
    }

    // ---------------------------------------------------------------- his own words in the look step

    [Fact]
    public async Task The_look_step_shows_the_drafted_words_on_its_own_copy_and_the_views_menu_opens_the_other_pages()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var site = await PagesAsync(db, websiteId);
        await ReadyDraftAsync(db, agentId, SetupSteps.Look,
            Proposed(site.HomeId, "Home", (site.HeroId, "Plumbing for Toronto and the GTA")),
            new FirstPagesProposedPage
            {
                PageId = site.AboutId, Title = "About", Decision = FirstPagesProposedPage.Kept,
                Blocks = { new FirstPagesProposedBlock { BlockId = site.AboutBlockId, Heading = "A page already decided" } }
            });

        var design = Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).Design(setup: true));
        var model = Assert.IsType<IPRO.Web.Models.WebsiteDesignViewModel>(design.Model);
        Assert.True(model.Setup);
        Assert.True(model.Written);          // the views are drawn with the wording at once
        Assert.False(model.Writing);

        // The view: the drafted wording over this copy only.
        db.ChangeTracker.Clear();
        var plain = Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).DesignPreview(model.CurrentJson));
        var asStored = Assert.IsType<IPRO.Web.Models.PublicWebsiteViewModel>(plain.Model);
        Assert.Equal("Good work starts with a conversation.", asStored.CurrentPage!.Blocks.Single(b => b.Id == site.HeroId).Heading);

        db.ChangeTracker.Clear();
        var drafted = Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).DesignPreview(model.CurrentJson, draft: true));
        var shown = Assert.IsType<IPRO.Web.Models.PublicWebsiteViewModel>(drafted.Model);
        Assert.True(shown.CurrentPage!.IsHomePage);
        Assert.Equal("Plumbing for Toronto and the GTA", shown.CurrentPage.Blocks.Single(b => b.Id == site.HeroId).Heading);
        Assert.Equal("About us", shown.Pages.Single(p => p.Id == site.AboutId).Blocks.Single().Heading);   // decided: as the website has it

        // Nothing was stored by looking.
        db.ChangeTracker.Clear();
        Assert.Equal("Good work starts with a conversation.", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == site.HeroId)).Heading);

        // The view's own menu: another page of the site, by its number; a number that is not the site's stays on Home.
        db.ChangeTracker.Clear();
        var about = Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).DesignPreview(model.CurrentJson, draft: true, page: site.AboutId));
        Assert.Equal(site.AboutId, Assert.IsType<IPRO.Web.Models.PublicWebsiteViewModel>(about.Model).CurrentPage!.Id);
        db.ChangeTracker.Clear();
        var stray = Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).DesignPreview(model.CurrentJson, page: 987654));
        Assert.True(Assert.IsType<IPRO.Web.Models.PublicWebsiteViewModel>(stray.Model).CurrentPage!.IsHomePage);

        // While the AI still writes, the page says so and asks until it is done.
        var row = await db.FirstPagesDrafts.SingleAsync(d => d.AgentUserId == agentId);
        row.Status = FirstPagesStatus.Writing;
        await db.SaveChangesAsync();
        var waiting = Assert.IsType<IPRO.Web.Models.WebsiteDesignViewModel>(Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).Design(setup: true)).Model);
        Assert.True(waiting.Writing);
        Assert.False(waiting.Written);

        var page = Read("src", "IPRO.Web", "Views", "Website", "Design.cshtml");
        Assert.Contains("data-writing=\"@(Model.Writing ? \"1\" : \"0\")\"", page);
        Assert.Contains("data-writing-url=\"@Url.Action(\"Writing\", \"Setup\")\"", page);
        Assert.Contains("We are writing your pages from your answers. In a moment each design shows your own words.", page);
        var script = Read("src", "IPRO.Web", "wwwroot", "js", "design-page.js");
        Assert.Contains("const draftPart = setup ? \"&draft=true\" : \"\";", script);
        Assert.Contains("Your pages are written. Each design now shows your own words. Nothing is on your website yet.", script);
        Assert.Contains("tries > 60", script);   // three minutes, then it stops asking

        // A preview's menu (the owner: "when I clicked on About it gave a error 404").
        var links = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_PreviewLinks.cshtml");
        Assert.Contains("requestPath.EndsWith(\"/website/designpreview\")", links);
        Assert.Contains("requestPath.Contains(\"/websitepages/preview/\")", links);
        Assert.Contains("here.searchParams.set(\"page\", id);", links);
        Assert.Contains("window.location.pathname.replace(/\\/[^\\/]*$/, \"/\" + id)", links);
        Assert.Contains("nonce=\"@Context.GetCspNonce()\"", links);
        foreach (var layout in new[] { "_ModernProfessional.cshtml", "_ClassicSidebar.cshtml", "_EditorialVisual.cshtml" })
            Assert.Contains("<partial name=\"~/Views/PublicWebsite/_PreviewLinks.cshtml\" />", Read("src", "IPRO.Web", "Views", "PublicWebsite", layout));
    }

    // ---------------------------------------------------------------- the logo, and the finish list

    [Fact]
    public async Task A_logo_is_stored_the_moment_it_is_sent_and_one_that_cannot_be_stored_never_stops_the_set_up()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var (otherAgent, otherSite) = await Batch21WebsiteTests.AdviserAsync(db);
        var blob = new Blob();

        // Step 1 with a logo: on the website before the look step draws it.
        Assert.Equal("Look", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId, blob).Business(
            new FirstPagesController.AnswersForm { Profession = "Plumber" }, Upload(Png, "logo.png"))).ActionName);
        db.ChangeTracker.Clear();
        var first = (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId)).LogoUrl;
        Assert.StartsWith("https://blob.example.test/agent-logos/", first);
        Assert.Equal("agent-logos", Assert.Single(blob.Uploads).Container);
        Assert.Equal(string.Empty, (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == otherSite)).LogoUrl ?? string.Empty);

        // From the finish list: replaced at once, the old file let go.
        var replace = Setup(db, agentId, blob);
        Assert.Equal("Done", Assert.IsType<RedirectToActionResult>(await replace.Logo(Upload(Png, "new.png"))).ActionName);
        Assert.Equal("Your logo is on your website.", (string)replace.TempData["Success"]!);
        db.ChangeTracker.Clear();
        var second = (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId)).LogoUrl;
        Assert.NotEqual(first, second);
        Assert.Contains(first, blob.Deleted);

        // A file that is not a picture is refused by what it is, whatever its name.
        var refused = Setup(db, agentId, blob);
        await refused.Logo(Upload(System.Text.Encoding.UTF8.GetBytes("<html>not a picture</html>"), "logo.png"));
        Assert.False(string.IsNullOrWhiteSpace((string?)refused.TempData["Error"]));
        var none = Setup(db, agentId, blob);
        await none.Logo(null);
        Assert.Equal("Choose your logo's file first.", (string)none.TempData["Error"]!);
        db.ChangeTracker.Clear();
        Assert.Equal(second, (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId)).LogoUrl);

        // The owner's local test: the picture store was down, the step hung and showed an error page. Now the answers
        // are saved, the adviser is told, and the set-up goes on.
        var down = Setup(db, otherAgent, new Blob { Down = true });
        Assert.Equal("Look", Assert.IsType<RedirectToActionResult>(await down.Business(
            new FirstPagesController.AnswersForm { Profession = "Electrician", Area = "Ottawa" }, Upload(Png, "logo.png"))).ActionName);
        Assert.Equal("Your logo could not be stored just now. Your answers are saved; you can add your logo at the end.", (string)down.TempData["Error"]!);
        db.ChangeTracker.Clear();
        Assert.Equal("Ottawa", (await db.FirstPagesDrafts.AsNoTracking().SingleAsync(d => d.AgentUserId == otherAgent)).Answers().Area);
        Assert.Equal(string.Empty, (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == otherSite)).LogoUrl ?? string.Empty);

        var form = Read("src", "IPRO.Web", "Views", "Setup", "Business.cshtml");
        Assert.Contains("enctype=\"multipart/form-data\"", form);
        Assert.Contains("<input id=\"suLogo\" type=\"file\" name=\"logo\"", form);
    }

    [Fact]
    public async Task The_finish_is_a_list_read_from_the_website_and_the_Dashboard_keeps_it_until_done_or_hidden()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var site = await PagesAsync(db, websiteId);
        await ReadyDraftAsync(db, agentId, SetupSteps.Pages, Proposed(site.HomeId, "Home", (site.HeroId, "Plumbing for Toronto and the GTA")));

        // Before the set-up is finished there is no Finish card.
        Assert.Null(await SetupController.FinishCardAsync(db, agentId));
        await Setup(db, agentId).UseAll();
        db.ChangeTracker.Clear();

        var todos = await SetupController.TodosAsync(db, agentId);
        Assert.Equal(new[] { "design", "pages", "logo", "banner" }, todos.Select(t => t.Key).ToArray());
        Assert.True(todos.Single(t => t.Key == "design").Done);
        Assert.Equal("Modern", todos.Single(t => t.Key == "design").Detail);
        Assert.Equal("1 of your pages has the wording written from your answers.", todos.Single(t => t.Key == "pages").Detail);
        Assert.False(todos.Single(t => t.Key == "logo").Done);
        Assert.False(todos.Single(t => t.Key == "banner").Done);
        Assert.Equal((2, 4), await SetupController.FinishCardAsync(db, agentId));

        var done = Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, agentId).Done()).Model);
        Assert.Equal(site.HomeId, done.HomePageId);
        Assert.Equal(1, done.Used);
        Assert.False(done.OwnDomain);
        var html = await BuilderBeta585Tests.RenderPortalAsync("~/Views/Setup/Done.cshtml", done);
        Assert.Contains("Your design and your first pages are in place", html);
        Assert.DoesNotContain("Your website is ready", html);        // the owner: "it is not ready"
        Assert.Contains("2 more things make it yours.", html);
        Assert.Contains("Add my logo", html);
        Assert.Contains($"/portal/WebsitePages/Edit/{site.HomeId}#image-library", html);
        Assert.Contains("Choose a picture", html);
        Assert.Contains("Use my own domain", html);
        Assert.Contains("choose <strong>Finish your website</strong> on your", html);

        // The list is read from the website: a logo and a banner picture tick themselves.
        var stored = await db.AgentWebsites.SingleAsync(w => w.Id == websiteId);
        stored.LogoUrl = "https://blob.example.test/agent-logos/logo.png";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal((3, 4), await SetupController.FinishCardAsync(db, agentId));

        // "Hide this": the card goes, the list stays reachable.
        Assert.IsType<RedirectResult>(await Setup(db, agentId).Hide());
        db.ChangeTracker.Clear();
        Assert.Equal(SetupSteps.Closed, (await db.FirstPagesDrafts.AsNoTracking().SingleAsync(d => d.AgentUserId == agentId)).Answers().Setup);
        Assert.Null(await SetupController.FinishCardAsync(db, agentId));
        Assert.Equal(0, await SetupController.ResumeStepAsync(db, agentId, DateTime.UtcNow));

        // With everything in place the page says ready, and a finished set-up shows no card.
        var hero = await db.WebsiteContentBlocks.SingleAsync(b => b.Id == site.HeroId);
        hero.ImageUrl = "/images/stock/open-plan-office.jpg";
        var draft = await db.FirstPagesDrafts.SingleAsync(d => d.AgentUserId == agentId);
        var answers = draft.Answers();
        answers.Setup = SetupSteps.Done;
        draft.Set(answers);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.All(await SetupController.TodosAsync(db, agentId), t => Assert.True(t.Done));
        Assert.Null(await SetupController.FinishCardAsync(db, agentId));
        var ready = Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, agentId).Done()).Model);
        Assert.Contains("Your website is ready", await BuilderBeta585Tests.RenderPortalAsync("~/Views/Setup/Done.cshtml", ready));

        var dashboard = Read("src", "IPRO.Web", "Views", "Dashboard", "Index.cshtml");
        Assert.Contains("<strong>Finish your website: @finishDone of @finishCount done.</strong>", dashboard);
        Assert.Contains("action=\"/portal/Setup/Hide\"", dashboard);
        Assert.Contains("<strong>Set up your website.</strong> 3 steps, about 5 minutes", dashboard);
        Assert.Contains("SetupController.FinishCardAsync(_db, agentId)", Read("src", "IPRO.Web", "Controllers", "DashboardController.cs"));
        Assert.Contains("[\"Setup\"] = ", Read("src", "IPRO.Web", "Infrastructure", "HelpLinks.cs"));   // every portal controller has a Help link
    }

    // ---------------------------------------------------------------- one door to the builder (decision 85)

    [Fact]
    public async Task Edit_my_pages_is_the_one_door_and_it_opens_the_website_as_it_is_now_when_it_changed_since()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var pages = await PagesAsync(db, websiteId);
        var started = DateTime.UtcNow.AddHours(-1);
        var draft = new WebsiteBuilderHandover
        {
            AgentUserId = agentId, AgentWebsiteId = websiteId, HandoverId = "h_810810810810810a", IssuedAt = started,
            IssuedBy = BuilderBeta.CustomerIssuer, SessionExpiresAt = started.AddHours(1), LogoUrl = string.Empty
        };
        db.WebsiteBuilderHandovers.Add(draft);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var site = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId);

        // Nothing changed since the builder work was started.
        Assert.Empty(await BuilderBeta.ChangedSinceDraftAsync(db, site, draft));

        // A logo added since, and wording used on a page since.
        var stored = await db.AgentWebsites.SingleAsync(w => w.Id == websiteId);
        stored.LogoUrl = "https://blob.example.test/agent-logos/logo.png";
        await ReadyDraftAsync(db, agentId, SetupSteps.Pages, Proposed(pages.AboutId, "About", (pages.AboutBlockId, "About our plumbers")));
        await Setup(db, agentId).UseAll();
        db.ChangeTracker.Clear();
        site = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId);
        Assert.Equal(new[] { "your logo", "About" }, (await BuilderBeta.ChangedSinceDraftAsync(db, site, draft)).ToArray());

        // The door decides: it never withdraws something that waits, and "Start over" stays the adviser's own choice.
        var open = Read("src", "IPRO.Web", "Controllers", "WebsiteBuilderController.cs");
        Assert.Contains("public async Task<IActionResult> Open(bool startFresh = false, bool auto = false)", open);
        Assert.Contains("startFresh = state.Waiting == null && state.OpenDraft != null", open);
        Assert.Contains("(state.PutBackSinceDraft != null || (await BuilderBeta.ChangedSinceDraftAsync(_db, gate.Site!, state.OpenDraft)).Count > 0)", open);
        var finish = Read("src", "IPRO.Web", "Views", "Setup", "Done.cshtml");
        Assert.Contains("<input type=\"hidden\" name=\"auto\" value=\"true\" />", finish);
        Assert.DoesNotContain("name=\"startFresh\"", finish);
        var card = Read("src", "IPRO.Web", "Views", "Website", "_BuilderBetaCard.cshtml");
        Assert.DoesNotContain(">Continue my draft<", card);
        Assert.DoesNotContain(">Start again from my live site<", card);
        Assert.DoesNotContain("Try the new builder", card);
    }

    // ---------------------------------------------------------------- designs that look different

    [Fact]
    public void A_Modern_design_can_wear_its_own_colour_or_a_light_banner_and_the_three_for_a_family_look_different()
    {
        Assert.Contains("bright", SiteDesigns.HeroStyles);
        Assert.Contains("light", SiteDesigns.HeroStyles);
        foreach (var style in new[] { "bright", "light", "gradient", "clean", "classic" })
        {
            var template = new WebsiteTemplate { TemplateKey = "t-" + style, Name = "T", LayoutJson = "{ \"renderer\": \"modern-professional\", \"heroStyle\": \"" + style + "\" }" };
            Assert.Equal(style, WebsiteTemplateDesign.FromTemplate(template).HeroStyle);
        }

        var shipped = WebsiteTemplateSeeder.ShippedDesigns808.ToDictionary(d => d.Key);
        Assert.Equal("bright", shipped["trades-bold"].Hero);
        Assert.Equal("light", shipped["service-blue"].Hero);
        // The owner: "the service blue and trade bold are almost or maybe identical". The first three designs made for
        // a family (the three the set-up shows) never share both their layout and their banner style.
        foreach (var family in DesignFamilies.All.Select(f => f.Key))
        {
            var looks = WebsiteTemplateSeeder.ShippedDesigns808.Where(d => d.Families.Contains(family)).Take(3)
                .Select(d => d.Renderer + "/" + d.Hero).ToList();
            Assert.True(looks.Count == looks.Distinct().Count(), family + ": two of its first three designs share a layout and a banner style: " + string.Join(", ", looks));
        }
        var homeTrades = WebsiteTemplateSeeder.ShippedDesigns808.Where(d => d.Families.Contains(DesignFamilies.HomeTrades)).Select(d => d.Key).ToArray();
        Assert.Equal(new[] { "trades-bold", "service-blue", "on-call" }, homeTrades);

        var css = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_ModernManagedPage.cshtml");
        // 811: neither style reaches a full-picture banner, which keeps white words on dark navy.
        Assert.Contains("body.hero-style-bright .modern-page .mp-hero:not(.layout-full-image) { background:linear-gradient(115deg, rgba(0,0,0,0) 45%, rgba(0,0,0,.16) 100%), var(--site-theme); color:var(--site-theme-on); }", css);
        Assert.Contains("body.hero-style-light .modern-page .mp-hero:not(.layout-full-image) { background:var(--site-theme-soft); color:#0c1933; border-bottom:1px solid #e3eaf3; }", css);
        Assert.Contains("body.hero-style-light .modern-page .mp-hero:not(.layout-full-image) .mp-button { background:var(--site-theme); color:var(--site-theme-on); }", css);
        // The small drawings show what the layout really draws.
        var picture = Read("src", "IPRO.Web", "wwwroot", "js", "design-picture.js");
        Assert.Contains("const banner = style === \"bright\" ? accent : style === \"light\" ? mix(background, accent, 0.1) : navy;", picture);
        // Offered beside the live view on the Modern layout only (the other layouts draw their default for them).
        Assert.Contains("item.layout !== \"classic\" && item.layout !== \"editorial\" ? [[\"bright\", \"Bright: your main colour\"], [\"light\", \"Light: dark words on a light banner\"]] : []", Read("src", "IPRO.Web", "wwwroot", "js", "design-page.js"));
        Assert.Contains("`\"gradient\"`, `\"clean\"`, `\"classic\"`, `\"bright\"` or `\"light\"`", Read("DOCS", "TEMPLATE_BUILDER_CONTRACT.md"));
    }

    // ---------------------------------------------------------------- a stock picture reaches the builder

    [Fact]
    public async Task A_stock_picture_that_ships_with_the_portal_is_handed_to_the_builder()
    {
        Assert.Equal("stock/open-plan-office.jpg", SiteHandoverService.StockPictureFile("/images/stock/open-plan-office.jpg"));
        Assert.Equal("stock/banner/open-plan-office.jpg", SiteHandoverService.StockPictureFile(" /images/stock/banner/open-plan-office.jpg "));
        foreach (var refused in new[]
                 {
                     null, "", "/images/stock/", "/images/stock/../secrets.jpg", "/images/stock/sub/x.jpg", "/images/stock/x.exe", "/images/stock/.hidden.jpg",
                     "/images/starter-banners/x.jpg", "https://elsewhere.example/images/stock/x.jpg", "/images/stock/x.jpg?size=1", "/images/stock/a b.jpg",
                 })
            Assert.Null(SiteHandoverService.StockPictureFile(refused));

        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new BuilderImport571Tests.MemoryBlob();
        var seeded = await H.SeedFittingSiteAsync(db, blob);
        var allowed = SiteHandoverService.AllowedBlockTypes(true, true, true);
        var hero = await db.WebsiteContentBlocks.FirstAsync(b => b.BlockType == WebsiteBlockTypes.Hero && b.WebsitePage.AgentWebsiteId == seeded.Site.Id);
        hero.ImageUrl = "/images/stock/open-plan-office.jpg";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var bytes = await System.IO.File.ReadAllBytesAsync(Path.Combine(RepoRoot(), "src", "IPRO.Web", "wwwroot", "images", "stock", "open-plan-office.jpg"));

        // With nobody to read the portal's own file the site is not handed over (what the owner met on 2026-12-28).
        var unread = await SiteHandoverService.BuildAsync(db, blob, seeded.Site, allowed, 0);
        Assert.False(unread.CanHandOver);
        Assert.Contains(unread.Blockers, b => b.Contains("could not be read from iPro's storage (open-plan-office.jpg)"));

        // With the reader both apps now pass, it is.
        var asked = new List<string>();
        db.ChangeTracker.Clear();
        var handed = await SiteHandoverService.BuildAsync(db, blob, seeded.Site, allowed, 0, null, relative =>
        {
            asked.Add(relative);
            return Task.FromResult<byte[]?>(bytes);
        });
        Assert.True(handed.CanHandOver, string.Join(" | ", handed.Blockers));
        Assert.Equal(new[] { "stock/open-plan-office.jpg" }, asked.Distinct().ToArray());

        Assert.Contains("ReadStarterBannerAsync, ReadPortalImageAsync, hostWords, businessKinds);", Read("src", "IPRO.Web", "Controllers", "BuilderApiController.cs"));   // 818: and what the builder asked for
        Assert.Contains("if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;", Read("src", "IPRO.Web", "Controllers", "BuilderApiController.cs"));
        Assert.Contains("ReadStarterBannerAsync, ReadPortalImageAsync);", Read("src", "IPRO.Admin", "Controllers", "BuilderImportsController.cs"));
    }

    // ---------------------------------------------------------------- the guide

    [Fact]
    public void The_guide_teaches_the_set_up_the_finish_list_and_the_one_door()
    {
        var guide = Read("DOCS", "04_WEBSITE_BUILDER.md");
        Assert.Contains("\n## Set Up Your Website\n", guide);
        Assert.Contains("Your logo", guide);
        Assert.Contains("**Finish your website**", guide);
        Assert.Contains("**Edit my pages**", guide);
        Assert.DoesNotContain("Continue my draft", guide);
        Assert.DoesNotContain("Start again from my live site", guide);
        Assert.DoesNotContain("Try the new builder (Beta)", guide);
    }
}
