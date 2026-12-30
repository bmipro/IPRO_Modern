using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 811: what a read of the guided set-up (810) found, one or more tests a finding (F1 to F10). The set-up is not
// offered to an account that keeps its own website and is offered with AI off; a finished set-up is never started
// again; step 3 says a true sentence for every state of the draft and never waits without a way on; wording the
// adviser wrote by hand after a draft was written is warned about and left alone by "Use all"; the finish list says
// where it can be found and reads the banner a visitor sees; a logo that is far too large and an empty line of work no
// longer lose the typed answers.
public class SetupFixes811Tests
{
    // A real, tiny PNG (1 x 1): UploadedPicture judges a file by what it is.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private const string Picture = "/images/stock/open-plan-office.jpg";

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
        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) =>
            Task.FromResult($"https://blob.example.test/{containerName}/{fileName}");
        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(true);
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

    // A job store that does not answer: queueing a job throws.
    private sealed class DownJobs : Hangfire.IBackgroundJobClient
    {
        public string Create(Hangfire.Common.Job job, Hangfire.States.IState state) => throw new InvalidOperationException("the job store does not answer");
        public bool ChangeState(string jobId, Hangfire.States.IState state, string expectedState) => false;
    }

    // An AI that answers with what the test gives it.
    private sealed class PagesAi : IAiSuggestionService
    {
        public string? Answer { get; init; }
        public Task<AiActionReasonResult> DraftFirstPagesAsync(string systemPrompt, string userMessage, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiActionReasonResult(Answer, 900, 600));
        public Task<AiActionReasonResult> GenerateActionReasonAsync(string situation, CancellationToken cancellationToken = default) => Task.FromResult(AiActionReasonResult.Empty);
        public Task<AiActionReasonResult> DraftSocialPostAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default) => Task.FromResult(AiActionReasonResult.Empty);
        public Task<AiNewsletterDraftResult> DraftNewsletterAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default) => Task.FromResult(AiNewsletterDraftResult.Empty);
        public Task<AiBlogPostDraftResult> DraftBlogPostAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default) => Task.FromResult(AiBlogPostDraftResult.Empty);
    }

    private static ClaimsPrincipal Adviser(int agentId) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString(CultureInfo.InvariantCulture)) }, "test"));

    private static SetupController Setup(IPRODbContext db, int agentId, Hangfire.IBackgroundJobClient? jobs = null)
    {
        db.ChangeTracker.Clear();   // another request
        var controller = new SetupController(db, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build(), new Blob(), jobs);
        var context = new DefaultHttpContext { User = Adviser(agentId) };
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new TempDataDictionary(context, new NoTempData());
        return controller;
    }

    private static IFormFile Upload(byte[] bytes, string name) => new FormFile(new MemoryStream(bytes), 0, bytes.Length, "logo", name);

    // What the controller's own gate (OnActionExecutionAsync) answers before any action runs: null when the action runs.
    private static async Task<IActionResult?> GateAsync(IPRODbContext db, int agentId)
    {
        var controller = Setup(db, agentId);
        var actionContext = new ActionContext(controller.HttpContext, new RouteData(), new ActionDescriptor());
        var executing = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), controller);
        var ran = false;
        await controller.OnActionExecutionAsync(executing, () =>
        {
            ran = true;
            return Task.FromResult(new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), controller));
        });
        Assert.Equal(ran, executing.Result == null);
        return executing.Result;
    }

    // A site with a Home page (banner and a services list) and an About page, last saved three days ago.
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

    // The account's one draft row, as the test needs it: its status, where the set-up stands, when it was last touched.
    private static async Task DraftAsync(IPRODbContext db, int agentId, string status, string setup, DateTime? updatedAt = null, params FirstPagesProposedPage[] pages)
    {
        db.ChangeTracker.Clear();
        var draft = await db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == agentId);
        if (draft == null) db.FirstPagesDrafts.Add(draft = new FirstPagesDraft { AgentUserId = agentId });
        draft.Status = status;
        draft.Set(new FirstPagesAnswers { Profession = "Plumber", Area = "Toronto and the GTA", Setup = setup });
        draft.Set(pages.ToList());
        draft.UpdatedAt = updatedAt ?? DateTime.UtcNow;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static Task<FirstPagesDraft> RowAsync(IPRODbContext db, int agentId)
    {
        db.ChangeTracker.Clear();
        return db.FirstPagesDrafts.AsNoTracking().SingleAsync(d => d.AgentUserId == agentId);
    }

    private static FirstPagesProposedPage Proposed(int pageId, string title, DateTime? writtenAt, params (int BlockId, string Heading)[] blocks) => new()
    {
        PageId = pageId, Title = title, WrittenAt = writtenAt,
        Blocks = blocks.Select(b => new FirstPagesProposedBlock { BlockId = b.BlockId, Heading = b.Heading, Subheading = "From your answers.", Body = "Toronto and the GTA." }).ToList()
    };

    private static Task<string> StepThreeAsync(string status, bool aiOff) =>
        BuilderBeta585Tests.RenderPortalAsync("~/Views/Setup/Pages.cshtml", new SetupController.Screen { Step = 3, Status = status, AiOff = aiOff, DesignName = "Modern" });

    // ---------------------------------------------------------------- F1: an account that keeps its own website

    [Fact]
    public async Task F1_An_account_that_keeps_its_own_website_is_not_offered_the_set_up_and_every_action_sends_it_to_My_Website()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var now = DateTime.UtcNow;

        // With iPro's website: offered, and the controller's actions run.
        Assert.Equal(1, await SetupController.ResumeStepAsync(db, agentId, now));
        Assert.Null(await GateAsync(db, agentId));

        // It keeps its own website (646): nothing is offered and every action goes to My Website.
        await OwnWebsitePreference.ChooseAsync(db, agentId, "www.own-811.example.test");
        Assert.Equal(0, await SetupController.ResumeStepAsync(db, agentId, now));
        Assert.Equal("/portal/Website", Assert.IsType<RedirectResult>(await GateAsync(db, agentId)).Url);

        // Midway or finished makes no difference while it keeps its own website.
        await DraftAsync(db, agentId, FirstPagesStatus.Skipped, SetupSteps.Pages);
        Assert.Equal(0, await SetupController.ResumeStepAsync(db, agentId, now));
        await DraftAsync(db, agentId, FirstPagesStatus.Skipped, SetupSteps.Done);
        Assert.Null(await SetupController.FinishCardAsync(db, agentId));

        // Back on iPro's website the finish list is on the Dashboard again (no logo yet; this site's Home page has no
        // banner a visitor sees, so the list has no banner line: the second read of the batch).
        await OwnWebsitePreference.ClearAsync(db, agentId);
        Assert.Equal((2, 3), await SetupController.FinishCardAsync(db, agentId));
        await DraftAsync(db, agentId, FirstPagesStatus.Skipped, SetupSteps.Pages);
        Assert.Equal(3, await SetupController.ResumeStepAsync(db, agentId, now));
        Assert.Null(await GateAsync(db, agentId));

        // The Dashboard does not put the older "We can write your first pages" card in the set-up card's place.
        Assert.Contains("ViewBag.FirstPagesOffered = ownWebsite == null && !(bool)ViewBag.FirstPagesWaiting && await FirstPagesController.OfferedAsync(_db, agentId, DateTime.UtcNow);",
            Read("src", "IPRO.Web", "Controllers", "DashboardController.cs"));
    }

    // ---------------------------------------------------------------- F2: step 3 says a true sentence for every state

    [Fact]
    public async Task F2_Step_three_says_what_is_true_for_each_state_of_the_draft_and_never_sends_an_account_with_AI_off_to_the_AI_screen()
    {
        const string noDetail = "You gave your line of work and no other detail";
        const string aiScreen = "Write my pages with AI";
        const string addDetail = "Add detail about my business";

        // Nothing to write from (what step 1 stores as Skipped): the one state the sentence was written for.
        var skipped = await StepThreeAsync(FirstPagesStatus.Skipped, aiOff: false);
        Assert.Contains(noDetail, skipped);
        Assert.Contains(addDetail, skipped);
        Assert.Contains("action=\"/portal/Setup/Finish\"", skipped);

        // Pages already decided, here or on the older screen.
        var done = await StepThreeAsync(FirstPagesStatus.Done, aiOff: false);
        Assert.Contains("The wording of your pages has been decided.", done);
        Assert.DoesNotContain(noDetail, done);
        Assert.DoesNotContain(addDetail, done);
        Assert.Contains("action=\"/portal/Setup/Finish\"", done);

        // The questions are open on the older screen (Start again was pressed there).
        var asking = await StepThreeAsync(FirstPagesStatus.Asking, aiOff: false);
        Assert.Contains("Your pages are being looked after under <strong>My Website</strong>, <strong>Write my pages with AI</strong>.", asking);
        Assert.DoesNotContain(noDetail, asking);
        Assert.Contains("action=\"/portal/Setup/Finish\"", asking);

        var failed = await StepThreeAsync(FirstPagesStatus.Failed, aiOff: false);
        Assert.Contains("We could not write your pages this time", failed);
        Assert.Contains(aiScreen, failed);
        Assert.DoesNotContain(addDetail, failed);

        // AI switched off: never advised to use the AI screen, whatever the draft's state.
        foreach (var status in new[] { FirstPagesStatus.Failed, FirstPagesStatus.Skipped, FirstPagesStatus.Asking })
        {
            var off = await StepThreeAsync(status, aiOff: true);
            Assert.Contains("AI is switched off for this account", off);
            Assert.DoesNotContain(aiScreen, off);
            Assert.DoesNotContain(addDetail, off);
            Assert.DoesNotContain(noDetail, off);
            Assert.Contains("action=\"/portal/Setup/Finish\"", off);
        }
        var doneOff = await StepThreeAsync(FirstPagesStatus.Done, aiOff: true);
        Assert.Contains("The wording of your pages has been decided.", doneOff);
        Assert.DoesNotContain(aiScreen, doneOff);

        // In the source: decided first, then AI off, then "could not write", then "no other detail".
        var page = Read("src", "IPRO.Web", "Views", "Setup", "Pages.cshtml");
        var order = new[]
        {
            "@if (Model.Status == FirstPagesStatus.Done)", "else if (Model.AiOff)",
            "else if (Model.Status == FirstPagesStatus.Failed)", "else if (Model.Status == FirstPagesStatus.Skipped)",
        }.Select(line => page.IndexOf(line, StringComparison.Ordinal)).ToArray();
        Assert.All(order, at => Assert.True(at >= 0));
        Assert.Equal(order.OrderBy(at => at).ToArray(), order);
        Assert.Contains("@if (!Model.AiOff && Model.Status == FirstPagesStatus.Skipped)", page);
    }

    // ---------------------------------------------------------------- F3: who is offered the set-up

    [Fact]
    public async Task F3_A_new_account_with_AI_switched_off_is_offered_the_set_up_too()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (aiOff, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (aiOn, _) = await Batch21WebsiteTests.AdviserAsync(db);
        // The switch is SuperAdmin's (the account's own saves never write it), so it is set as SuperAdmin sets it.
        await db.AgentUsers.Where(a => a.Id == aiOff).ExecuteUpdateAsync(s => s.SetProperty(a => a.AiDisabled, true));
        var now = DateTime.UtcNow;

        // The older screen's offer still asks for AI on; the set-up's card does not.
        Assert.False(await FirstPagesController.OfferedAsync(db, aiOff, now));
        Assert.Equal(1, await SetupController.ResumeStepAsync(db, aiOff, now));
        Assert.Equal(1, await SetupController.ResumeStepAsync(db, aiOn, now));

        // Only while the account is new, AI on or off.
        var later = now.AddDays(FirstPagesController.OfferedForDays + 1);
        Assert.Equal(0, await SetupController.ResumeStepAsync(db, aiOff, later));
        Assert.Equal(0, await SetupController.ResumeStepAsync(db, aiOn, later));

        // The welcome tells an account with AI off what it gets.
        Assert.True(Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, aiOff).Index()).Model).AiOff);
        Assert.False(Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, aiOn).Index()).Model).AiOff);
        var welcome = Read("src", "IPRO.Web", "Views", "Setup", "Index.cshtml");
        Assert.Contains("@if (Model.AiOff)", welcome);
        Assert.Contains("<strong>Your pages.</strong> Your website keeps the pages it has. You can change every word.", welcome);

        // "Not now" ends the offer for it as for anyone.
        Assert.IsType<RedirectResult>(await Setup(db, aiOff).Later());
        Assert.Equal(0, await SetupController.ResumeStepAsync(db, aiOff, now));
    }

    // ---------------------------------------------------------------- F4: a finished set-up is not started again

    [Fact]
    public async Task F4_A_finished_set_up_opens_its_finish_list_and_Not_now_or_step_one_never_takes_it_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (finished, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (hidden, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (midway, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (fresh, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (elsewhere, _) = await Batch21WebsiteTests.AdviserAsync(db);
        await DraftAsync(db, finished, FirstPagesStatus.Done, SetupSteps.Done);
        await DraftAsync(db, hidden, FirstPagesStatus.Done, SetupSteps.Closed);
        await DraftAsync(db, midway, FirstPagesStatus.Skipped, SetupSteps.Pages);
        await DraftAsync(db, elsewhere, FirstPagesStatus.Ready, string.Empty);   // the older screen's draft; never in the set-up

        foreach (var (id, setup) in new[] { (finished, SetupSteps.Done), (hidden, SetupSteps.Closed) })
        {
            // The front door and step 1 lead to the finish list, never to the welcome or the questions.
            Assert.Equal("Done", Assert.IsType<RedirectToActionResult>(await Setup(db, id).Index()).ActionName);
            Assert.Equal("Done", Assert.IsType<RedirectToActionResult>(await Setup(db, id).Business()).ActionName);
            Assert.Equal("Done", Assert.IsType<RedirectToActionResult>(await Setup(db, id).Business(
                new FirstPagesController.AnswersForm { Profession = "Electrician", Area = "Ottawa", Services = "Wiring" })).ActionName);
            // "Not now" and Finish change nothing of it (a hidden card stays hidden).
            Assert.Equal("/portal/Dashboard", Assert.IsType<RedirectResult>(await Setup(db, id).Later()).Url);
            Assert.Equal("Done", Assert.IsType<RedirectToActionResult>(await Setup(db, id).Finish()).ActionName);
            var row = await RowAsync(db, id);
            Assert.Equal(setup, row.Answers().Setup);
            Assert.Equal(FirstPagesStatus.Done, row.Status);
            Assert.Equal("Toronto and the GTA", row.Answers().Area);
            Assert.Equal(string.Empty, (await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == id)).Profession ?? string.Empty);
        }
        Assert.NotNull(await SetupController.FinishCardAsync(db, finished));   // still on the Dashboard

        // Midway: "Not now" changes nothing, and "Add detail about my business" from step 3 still works.
        Assert.IsType<RedirectResult>(await Setup(db, midway).Later());
        Assert.Equal(SetupSteps.Pages, (await RowAsync(db, midway)).Answers().Setup);
        Assert.Equal(3, await SetupController.ResumeStepAsync(db, midway, DateTime.UtcNow));
        Assert.Equal(1, Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, midway).Business()).Model).Step);
        Assert.True(Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, midway).Business()).Model).LookChosen);   // 814
        // 814: their look is chosen already, so they go on to their pages (they were shown "Your look" again).
        Assert.Equal("Pages", Assert.IsType<RedirectToActionResult>(await Setup(db, midway).Business(
            new FirstPagesController.AnswersForm { Profession = "Plumber", Area = "Ottawa" })).ActionName);
        Assert.Equal(SetupSteps.Pages, (await RowAsync(db, midway)).Answers().Setup);
        Assert.Equal("Ottawa", (await RowAsync(db, midway)).Answers().Area);

        // An account that has not begun: "Not now" is remembered, as before.
        Assert.IsType<RedirectResult>(await Setup(db, fresh).Later());
        var put = await RowAsync(db, fresh);
        Assert.Equal(FirstPagesStatus.Skipped, put.Status);
        Assert.Equal(string.Empty, put.Answers().Setup);

        // A draft of the older screen is left alone by "Not now" and by Finish; neither starts or ends a set-up for it.
        Assert.IsType<RedirectResult>(await Setup(db, elsewhere).Later());
        await Setup(db, elsewhere).Finish();
        var theirs = await RowAsync(db, elsewhere);
        Assert.Equal(FirstPagesStatus.Ready, theirs.Status);
        Assert.Equal(string.Empty, theirs.Answers().Setup);
        Assert.Null(await SetupController.FinishCardAsync(db, elsewhere));
    }

    // ---------------------------------------------------------------- F5: the look step's back door

    [Fact]
    public async Task F5_Keep_the_design_I_have_and_the_step_marker_only_move_an_account_that_is_in_the_set_up()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (outside, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (finished, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (hidden, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (never, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (inside, _) = await Batch21WebsiteTests.AdviserAsync(db);
        await DraftAsync(db, finished, FirstPagesStatus.Done, SetupSteps.Done);
        await DraftAsync(db, hidden, FirstPagesStatus.Done, SetupSteps.Closed);
        await DraftAsync(db, never, FirstPagesStatus.Skipped, string.Empty);
        await DraftAsync(db, inside, FirstPagesStatus.Skipped, SetupSteps.Look);

        // Posted from outside the set-up, KeepLook goes to the front door and stores nothing.
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await Setup(db, outside).KeepLook()).ActionName);
        Assert.False(await db.FirstPagesDrafts.AnyAsync(d => d.AgentUserId == outside));
        foreach (var (id, setup) in new[] { (finished, SetupSteps.Done), (hidden, SetupSteps.Closed), (never, string.Empty) })
        {
            Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await Setup(db, id).KeepLook()).ActionName);
            Assert.Equal(setup, (await RowAsync(db, id)).Answers().Setup);
            // The marker itself refuses too (WebsiteController.DesignApply calls it): done and closed are never moved back.
            db.ChangeTracker.Clear();
            await SetupController.MarkAsync(db, id, SetupSteps.Pages);
            Assert.Equal(setup, (await RowAsync(db, id)).Answers().Setup);
        }

        // Inside the set-up it moves on as before.
        Assert.Equal("Pages", Assert.IsType<RedirectToActionResult>(await Setup(db, inside).KeepLook()).ActionName);
        Assert.Equal(SetupSteps.Pages, (await RowAsync(db, inside)).Answers().Setup);
    }

    // ---------------------------------------------------------------- F6: wording written by hand after the draft

    [Fact]
    public async Task F6_A_page_changed_by_hand_after_its_wording_was_written_is_warned_about_and_left_alone_by_Use_all()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var (otherAgent, otherSite) = await Batch21WebsiteTests.AdviserAsync(db);
        var site = await PagesAsync(db, websiteId);
        var theirs = await PagesAsync(db, otherSite);
        var written = DateTime.UtcNow.AddHours(-1);
        foreach (var (id, pages) in new[] { (agentId, site), (otherAgent, theirs) })
            await DraftAsync(db, id, FirstPagesStatus.Ready, SetupSteps.Pages, null,
                Proposed(pages.HomeId, "Home", written, (pages.HeroId, "Plumbing for Toronto and the GTA")),
                Proposed(pages.AboutId, "About", written, (pages.AboutBlockId, "About our plumbers")));

        // Nothing was saved on either page since the wording was written: no warning.
        var before = Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, agentId).Pages()).Model);
        Assert.All(before.Pages, p => Assert.False(p.ChangedSince));

        // The adviser rewrites the About page by hand, as the page editor saves it (the section is stamped).
        foreach (var blockId in new[] { site.AboutBlockId, theirs.AboutBlockId })
        {
            var block = await db.WebsiteContentBlocks.SingleAsync(b => b.Id == blockId);
            block.Heading = "My own words";
            block.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync();

        var screen = Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, agentId).Pages()).Model);
        Assert.False(screen.Pages.Single(p => p.Proposed.PageId == site.HomeId).ChangedSince);
        Assert.True(screen.Pages.Single(p => p.Proposed.PageId == site.AboutId).ChangedSince);
        var html = await BuilderBeta585Tests.RenderPortalAsync("~/Views/Setup/Pages.cshtml", screen);
        Assert.Single(Regex.Matches(html, "data-changed-since"));
        Assert.Contains("You changed this page after its new wording was written. <strong>Use this</strong> replaces what you wrote.", html);
        Assert.Contains("Use all leaves the page you changed as it is.", html);
        Assert.Contains("action=\"/portal/Setup/UseAll\"", html);

        // A proposal written before 811 carries no time: it says nothing, and behaves as it did.
        var untimed = new FirstPagesDraft { AgentUserId = agentId };
        untimed.Set(new List<FirstPagesProposedPage> { Proposed(site.AboutId, "About", null, (site.AboutBlockId, "About our plumbers")) });
        Assert.False(Assert.Single(await FirstPagesController.ReviewAsync(db, agentId, untimed)).ChangedSince);
        Assert.Null(new FirstPagesDraft { ProposalJson = "[{\"PageId\":1,\"Title\":\"Home\",\"Decision\":\"\",\"Blocks\":[]}]" }.Proposal().Single().WrittenAt);

        // "Use all pages and finish" takes Home and leaves About as the adviser wrote it, and says so.
        var all = Setup(db, agentId);
        // The second read of the batch: with a page left, Use all does not end the step. The adviser is shown that
        // page again and decides it; its new wording stays on offer until they do.
        Assert.Equal("Pages", Assert.IsType<RedirectToActionResult>(await all.UseAll()).ActionName);
        var told = (string)all.TempData["Warning"]!;
        Assert.Contains("Your About page was left as it is", told);
        Assert.Contains("because you changed it after its new wording was written", told);
        db.ChangeTracker.Clear();
        Assert.Equal("Plumbing for Toronto and the GTA", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == site.HeroId)).Heading);
        Assert.Equal("My own words", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == site.AboutBlockId)).Heading);
        var draft = await RowAsync(db, agentId);
        Assert.Equal(FirstPagesStatus.Ready, draft.Status);
        Assert.Equal(SetupSteps.Pages, draft.Answers().Setup);
        Assert.Equal(FirstPagesProposedPage.Used, draft.Proposal().Single(p => p.PageId == site.HomeId).Decision);
        Assert.Equal(string.Empty, draft.Proposal().Single(p => p.PageId == site.AboutId).Decision);
        // Finish then keeps the page as the adviser wrote it.
        db.ChangeTracker.Clear();
        Assert.Equal("Done", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId).Finish()).ActionName);
        db.ChangeTracker.Clear();
        draft = await RowAsync(db, agentId);
        Assert.Equal(FirstPagesStatus.Done, draft.Status);
        Assert.Equal(SetupSteps.Done, draft.Answers().Setup);
        Assert.Equal(FirstPagesProposedPage.Kept, draft.Proposal().Single(p => p.PageId == site.AboutId).Decision);

        // Use this on the page itself still takes the new wording: the warning was in front of the adviser.
        Assert.IsType<RedirectToActionResult>(await Setup(db, otherAgent).Use(theirs.AboutId));
        db.ChangeTracker.Clear();
        Assert.Equal("About our plumbers", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == theirs.AboutBlockId)).Heading);

        // When every waiting page was changed by hand there is no "Use all" to press.
        var onlyChanged = new SetupController.Screen
        {
            Step = 3, Status = FirstPagesStatus.Ready,
            Pages = screen.Pages.Where(p => p.ChangedSince).ToList()
        };
        Assert.DoesNotContain("action=\"/portal/Setup/UseAll\"", await BuilderBeta585Tests.RenderPortalAsync("~/Views/Setup/Pages.cshtml", onlyChanged));

        // The older screen shows the same warning.
        var older = Read("src", "IPRO.Web", "Views", "FirstPages", "Index.cshtml");
        Assert.Contains("@if (sitePage.ChangedSince)", older);
        Assert.Contains("You changed this page after its new wording was written. <strong>Use this</strong> replaces what you wrote.", older);
    }

    [Fact]
    public async Task F6_The_job_that_writes_the_pages_stamps_the_proposal_with_the_time_the_pages_were_read()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var site = await PagesAsync(db, websiteId);
        await DraftAsync(db, agentId, FirstPagesStatus.Writing, SetupSteps.Look);
        var draftId = (await RowAsync(db, agentId)).Id;
        var ai = new PagesAi { Answer = "[{\"id\":" + site.HeroId + ",\"heading\":\"Plumbing for Toronto and the GTA\",\"subheading\":\"Tell us what you need done\",\"body\":\"\"}]" };

        var started = DateTime.UtcNow.AddSeconds(-5);
        db.ChangeTracker.Clear();
        await new IPRO.Scheduler.FirstPagesJob(db, ai, NullLogger<IPRO.Scheduler.FirstPagesJob>.Instance).WriteAsync(draftId);
        var ended = DateTime.UtcNow.AddSeconds(5);

        var draft = await RowAsync(db, agentId);
        Assert.Equal(FirstPagesStatus.Ready, draft.Status);
        var page = Assert.Single(draft.Proposal());
        Assert.Equal(site.HomeId, page.PageId);
        Assert.NotNull(page.WrittenAt);
        Assert.InRange(page.WrittenAt!.Value, started, ended);

        // The pages were last saved three days ago: nothing to warn about. A section saved after the job read them is.
        Assert.False(Assert.Single(await FirstPagesController.ReviewAsync(db, agentId, draft)).ChangedSince);
        var hero = await db.WebsiteContentBlocks.SingleAsync(b => b.Id == site.HeroId);
        hero.Heading = "My own banner";
        hero.UpdatedAt = DateTime.UtcNow.AddMinutes(1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.True(Assert.Single(await FirstPagesController.ReviewAsync(db, agentId, draft)).ChangedSince);
    }

    // ---------------------------------------------------------------- F7: the writing wait

    [Fact]
    public async Task F7a_The_wait_for_the_pages_is_not_started_again_by_moving_on_or_by_posting_step_one_again()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await Batch21WebsiteTests.AdviserAsync(db);
        // Being written for longer than the limit: the job was lost.
        var stale = DateTime.UtcNow - FirstPagesController.WritingLimit - TimeSpan.FromMinutes(1);
        await DraftAsync(db, agentId, FirstPagesStatus.Writing, SetupSteps.Look, stale);

        // "Keep the design I have" moves the set-up on (MarkAsync) and leaves the wait's clock alone.
        Assert.Equal("Pages", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId).KeepLook()).ActionName);
        var row = await RowAsync(db, agentId);
        Assert.Equal(SetupSteps.Pages, row.Answers().Setup);
        Assert.Equal(FirstPagesStatus.Writing, row.Status);
        Assert.True(row.UpdatedAt < DateTime.UtcNow - FirstPagesController.WritingLimit, "moving to step 3 restarted the wait for the pages");

        // Step 1 posted again while the pages are being written: the answers are kept, no second job, the same clock.
        var jobs = new RecordingJobClient();
        // 814: the look was kept a moment ago, so step 1 posted again goes on to the pages.
        Assert.Equal("Pages", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId, jobs).Business(
            new FirstPagesController.AnswersForm { Profession = "Plumber", Area = "Ottawa", Services = "Drains" })).ActionName);
        Assert.Empty(jobs.Created);
        row = await RowAsync(db, agentId);
        Assert.Equal("Ottawa", row.Answers().Area);
        Assert.Equal(FirstPagesStatus.Writing, row.Status);
        Assert.True(row.UpdatedAt < DateTime.UtcNow - FirstPagesController.WritingLimit, "posting step 1 again restarted the wait for the pages");

        // So step 3 can call the lost draft failed, where it used to show the spinner again.
        await Setup(db, agentId).KeepLook();
        var screen = Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, agentId).Pages()).Model);
        Assert.Equal(FirstPagesStatus.Failed, screen.Status);
    }

    [Fact]
    public async Task F7b_When_the_job_cannot_be_queued_the_draft_is_marked_failed_and_the_set_up_goes_on()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (queued, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var answers = new FirstPagesController.AnswersForm { Profession = "Plumber", Services = "Drains, water heaters", Area = "Toronto and the GTA" };

        // The job store does not answer: no error page, no draft left "Writing" with nobody writing it.
        Assert.Equal("Look", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId, new DownJobs()).Business(answers)).ActionName);
        var row = await RowAsync(db, agentId);
        Assert.Equal(FirstPagesStatus.Failed, row.Status);
        Assert.Equal(SetupSteps.Look, row.Answers().Setup);
        Assert.Equal("Toronto and the GTA", row.Answers().Area);
        Assert.Equal(2, await SetupController.ResumeStepAsync(db, agentId, DateTime.UtcNow));

        // With the job store answering, one job is queued and the draft waits for it.
        var jobs = new RecordingJobClient();
        Assert.Equal("Look", Assert.IsType<RedirectToActionResult>(await Setup(db, queued, jobs).Business(answers)).ActionName);
        Assert.Single(jobs.Created);
        Assert.Equal(FirstPagesStatus.Writing, (await RowAsync(db, queued)).Status);
    }

    [Fact]
    public async Task F7c_Step_three_offers_a_way_on_while_the_pages_are_being_written_and_Finish_leaves_the_draft_to_its_job()
    {
        var html = await StepThreeAsync(FirstPagesStatus.Writing, aiOff: false);
        Assert.Contains("Writing your pages...", html);
        Assert.Contains("action=\"/portal/Setup/Finish\"", html);
        Assert.Contains(">Go on without waiting</button>", html);
        Assert.Contains("Your pages, when written, will wait for you under <strong>My Website</strong>, <strong>Write my pages with AI</strong>.", html);

        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var began = DateTime.UtcNow.AddMinutes(-2);
        await DraftAsync(db, agentId, FirstPagesStatus.Writing, SetupSteps.Pages, began);

        Assert.Equal("Done", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId).Finish()).ActionName);
        var row = await RowAsync(db, agentId);
        Assert.Equal(SetupSteps.Done, row.Answers().Setup);
        Assert.Equal(FirstPagesStatus.Writing, row.Status);       // the job still owns the draft
        Assert.True(row.UpdatedAt < DateTime.UtcNow.AddMinutes(-1), "finishing restarted the wait for the pages");
        Assert.Equal(0, await SetupController.ResumeStepAsync(db, agentId, DateTime.UtcNow));
        // The front door now opens the finish list.
        Assert.Equal("Done", Assert.IsType<RedirectToActionResult>(await Setup(db, agentId).Index()).ActionName);
    }

    // ---------------------------------------------------------------- F8: the finish list

    [Fact]
    public async Task F8a_The_finish_list_says_where_it_can_be_found_while_its_card_shows_after_it_is_hidden_and_when_all_is_done()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var site = await PagesAsync(db, websiteId);
        await DraftAsync(db, agentId, FirstPagesStatus.Done, SetupSteps.Done);
        const string card = "choose <strong>Finish your website</strong> on your <a href=\"/portal/Dashboard\">Dashboard</a>";
        // My Website's own link to the list, as that page names it (shown there while something on the list is left).
        const string myWebsite = "<strong>Your website's finish list</strong> under <a href=\"/portal/Website\">My Website</a>";
        Assert.Contains("Your website's finish list (@setupFinish[0] of @setupFinish[1] done)</a>", Read("src", "IPRO.Web", "Views", "Website", "Index.cshtml"));

        // The card is on the Dashboard: the page names both ways back, and says the card can be hidden.
        var shown = Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, agentId).Done()).Model);
        Assert.True(shown.OnDashboard);
        var html = await BuilderBeta585Tests.RenderPortalAsync("~/Views/Setup/Done.cshtml", shown);
        Assert.Contains("This list stays on your Dashboard, under <strong>Finish your website</strong>, until it is done or you hide it there.", html);
        Assert.Contains("Until it is done it is also under <a href=\"/portal/Website\">My Website</a>, as <strong>Your website's finish list</strong>.", html);
        Assert.Contains(card + ", or " + myWebsite + ".", html);

        // "Hide this": the Dashboard is no longer promised; My Website is the way back.
        Assert.IsType<RedirectResult>(await Setup(db, agentId).Hide());
        var hidden = Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, agentId).Done()).Model);
        Assert.False(hidden.OnDashboard);
        html = await BuilderBeta585Tests.RenderPortalAsync("~/Views/Setup/Done.cshtml", hidden);
        Assert.DoesNotContain("stays on your Dashboard", html);
        Assert.DoesNotContain(card, html);
        Assert.Contains("Until it is done, this list is under <a href=\"/portal/Website\">My Website</a>, as <strong>Your website's finish list</strong>.", html);
        Assert.Contains("To come back, choose " + myWebsite + ".", html);

        // Everything done: neither the Dashboard (FinishCardAsync) nor My Website shows a way to the list, so the page
        // promises none.
        await DraftAsync(db, agentId, FirstPagesStatus.Done, SetupSteps.Done);
        var stored = await db.AgentWebsites.SingleAsync(w => w.Id == websiteId);
        stored.LogoUrl = "https://blob.example.test/agent-logos/logo.png";
        var hero = await db.WebsiteContentBlocks.SingleAsync(b => b.Id == site.HeroId);
        hero.ImageUrl = Picture;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Null(await SetupController.FinishCardAsync(db, agentId));
        var ready = Assert.IsType<SetupController.Screen>(Assert.IsType<ViewResult>(await Setup(db, agentId).Done()).Model);
        html = await BuilderBeta585Tests.RenderPortalAsync("~/Views/Setup/Done.cshtml", ready);
        Assert.Contains("Your website is ready", html);
        Assert.DoesNotContain("To come back", html);
        Assert.DoesNotContain("finish list", html);
        Assert.Contains("Opening one of these takes you to its own page.", html);

        // The comment on Hide no longer says the list "stays under My Website" as if nothing were needed for that.
        Assert.DoesNotContain("The list itself stays where it is, under My Website.", Read("src", "IPRO.Web", "Controllers", "SetupController.cs"));
    }

    [Fact]
    public async Task F8b_The_banner_line_reads_the_first_visible_banner_of_the_Home_page()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        // A hidden banner that has a picture, the banner a visitor sees (no picture yet), and a later one with a picture.
        var hiddenBanner = new WebsiteContentBlock { BlockType = WebsiteBlockTypes.Hero, Heading = "An old banner", ImageUrl = Picture, IsVisible = false, SortOrder = 0 };
        var seen = new WebsiteContentBlock { BlockType = WebsiteBlockTypes.Hero, Heading = "Good work starts with a conversation.", SortOrder = 1 };
        var further = new WebsiteContentBlock { BlockType = WebsiteBlockTypes.Hero, Heading = "Further down", ImageUrl = Picture, SortOrder = 2 };
        db.WebsitePages.Add(new WebsitePage { AgentWebsiteId = websiteId, Title = "Home", Slug = "home", NavigationLabel = "Home", IsHomePage = true, IsPublished = true, SortOrder = 0, Blocks = { hiddenBanner, seen, further } });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var banner = (await SetupController.TodosAsync(db, agentId)).Single(t => t.Key == "banner");
        Assert.False(banner.Done, "a hidden banner's picture, or a later banner's, ticked the line");
        Assert.Equal("The banner at the top of your Home page shows a placeholder until it has a picture.", banner.Detail);

        var block = await db.WebsiteContentBlocks.SingleAsync(b => b.Id == seen.Id);
        block.ImageUrl = Picture;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.True((await SetupController.TodosAsync(db, agentId)).Single(t => t.Key == "banner").Done);
    }

    [Fact]
    public async Task F8c_The_pages_line_does_not_claim_starter_wording_it_cannot_know_about()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var site = await PagesAsync(db, websiteId);

        // Decided, none counted as used (kept here; or used from an earlier draft whose proposal a new one replaced).
        var kept = Proposed(site.HomeId, "Home", null, (site.HeroId, "Plumbing for Toronto and the GTA"));
        kept.Decision = FirstPagesProposedPage.Kept;
        await DraftAsync(db, agentId, FirstPagesStatus.Done, SetupSteps.Done, null, kept);
        var line = (await SetupController.TodosAsync(db, agentId)).Single(t => t.Key == "pages");
        Assert.True(line.Done);
        Assert.Equal("Your first pages are in place. You can change any of it.", line.Detail);
        Assert.DoesNotContain("starter wording", Read("src", "IPRO.Web", "Controllers", "SetupController.cs").Split('\n').Single(l => l.Contains("of your pages have the wording written from your answers.")));

        // A page that was used is still counted.
        var used = Proposed(site.HomeId, "Home", null, (site.HeroId, "Plumbing for Toronto and the GTA"));
        used.Decision = FirstPagesProposedPage.Used;
        await DraftAsync(db, agentId, FirstPagesStatus.Done, SetupSteps.Done, null, used);
        Assert.Equal("1 of your pages has the wording written from your answers.", (await SetupController.TodosAsync(db, agentId)).Single(t => t.Key == "pages").Detail);
    }

    // ---------------------------------------------------------------- F9: a logo that is far too large

    [Fact]
    public void F9_A_logo_far_above_the_limit_reaches_the_action_that_refuses_it_in_a_sentence()
    {
        var business = typeof(SetupController).GetMethod(nameof(SetupController.Business), new[] { typeof(FirstPagesController.AnswersForm), typeof(IFormFile) });
        var logo = typeof(SetupController).GetMethod(nameof(SetupController.Logo), new[] { typeof(IFormFile) });
        Assert.NotNull(business);
        Assert.NotNull(logo);
        foreach (var action in new[] { business!, logo! })
        {
            Assert.NotNull(action.GetCustomAttribute<HttpPostAttribute>());
            Assert.NotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
            Assert.NotNull(action.GetCustomAttribute<RequestSizeLimitAttribute>());
            Assert.Equal(60_000_000L, action.GetCustomAttribute<RequestFormLimitsAttribute>()!.MultipartBodyLengthLimit);
        }
        var controller = Read("src", "IPRO.Web", "Controllers", "SetupController.cs");
        Assert.Equal(2, Regex.Matches(controller, Regex.Escape("[RequestSizeLimit(60_000_000)]\n    [RequestFormLimits(MultipartBodyLengthLimit = 60_000_000)]")).Count);
        // The sentence such a file now reaches.
        Assert.Contains("if (logo.Length > 8 * 1024 * 1024) return \"Logo images must be 8 MB or smaller.\";", controller);
    }

    // ---------------------------------------------------------------- F10: an empty line of work

    [Fact]
    public async Task F10_Step_one_without_a_line_of_work_comes_back_with_the_other_answers_and_stores_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (elsewhere, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var typed = new FirstPagesController.AnswersForm
        {
            Profession = "   ", Services = "Drains\nWater heaters", Area = "Toronto and the GTA", YearsInBusiness = 12,
            WhoYouHelp = "Homeowners", SetsYouApart = "A quote before any work"
        };

        var first = Setup(db, agentId);
        var view = Assert.IsType<ViewResult>(await first.Business(typed, Upload(Png, "logo.png")));
        var screen = Assert.IsType<SetupController.Screen>(view.Model);
        Assert.Equal(1, screen.Step);
        Assert.Equal(string.Empty, screen.Form.Profession ?? string.Empty);
        Assert.Equal("Drains\nWater heaters", screen.Form.Services);
        Assert.Equal("Toronto and the GTA", screen.Form.Area);
        Assert.Equal(12, screen.Form.YearsInBusiness);
        Assert.Equal("Homeowners", screen.Form.WhoYouHelp);
        Assert.Equal("A quote before any work", screen.Form.SetsYouApart);
        var error = (string)first.TempData["Error"]!;
        Assert.Contains("Tell us your line of work first.", error);
        Assert.Contains("Please choose your logo again.", error);
        // Nothing is stored and the set-up is not started.
        db.ChangeTracker.Clear();
        Assert.False(await db.FirstPagesDrafts.AnyAsync(d => d.AgentUserId == agentId));
        Assert.Equal(string.Empty, (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.AgentUserId == agentId)).LogoUrl ?? string.Empty);
        Assert.Equal(1, await SetupController.ResumeStepAsync(db, agentId, DateTime.UtcNow));

        // Without a file the sentence does not speak of a logo.
        var plain = Setup(db, agentId);
        Assert.IsType<ViewResult>(await plain.Business(typed));
        Assert.DoesNotContain("logo", (string)plain.TempData["Error"]!);

        // An account with a draft of the older screen: its row is not touched either.
        await DraftAsync(db, elsewhere, FirstPagesStatus.Ready, string.Empty);
        Assert.IsType<ViewResult>(await Setup(db, elsewhere).Business(typed));
        var row = await RowAsync(db, elsewhere);
        Assert.Equal(FirstPagesStatus.Ready, row.Status);
        Assert.Equal(string.Empty, row.Answers().Setup);
        Assert.Equal(string.Empty, row.Answers().Services);

        // The form the answers come back into.
        var form = Read("src", "IPRO.Web", "Views", "Setup", "Business.cshtml");
        Assert.Contains("placeholder=\"One a line, in your own words\">@Model.Form.Services</textarea>", form);
        Assert.Contains("value=\"@Model.Form.Area\"", form);
    }
}
