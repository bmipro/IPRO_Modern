using System.Security.Claims;
using Hangfire;
using IPRO.Utility;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

// 810 (decision 84, the owner 2026-12-28 after his local test of 808: "It is still many duplicates and confusing and i
// do nt see the smooth transition from start to the end"; then, after the research into how Wix, Squarespace, GoDaddy,
// Odoo, Zoho and Hostinger do it: "build the three steps"). ONE guided set-up from a new account to a finished website:
//   1. Your business  the questions "Write my first pages" asked (730); the line of work is the only one required
//   2. Your look      three designs recommended for that line of work, on the adviser's own pages; chosen ONCE
//   3. Your pages     the drafted wording, page by page; nothing changes before Use this
// then "Your website is ready". Each step leads straight to the next; none returns to My Website. Where the set-up
// stands is kept with the answers (FirstPagesAnswers.Setup), so the Dashboard's one card resumes it. It joins what
// exists (FirstPagesController's draft and decisions, WebsiteController's Design page); it writes no pages itself.
[Authorize]
public class SetupController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IConfiguration _configuration;
    private readonly Hangfire.IBackgroundJobClient? _jobs;
    private readonly IBlobStorageService _blob;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public SetupController(IPRODbContext db, IConfiguration configuration, IBlobStorageService blob, Hangfire.IBackgroundJobClient? jobs = null)
    {
        _db = db;
        _blob = blob;
        _configuration = configuration;
        _jobs = jobs;
    }

    public sealed class Screen
    {
        public int Step { get; set; }                       // 0 welcome, 1 to 3, 4 finished
        public FirstPagesController.AnswersForm Form { get; set; } = new();
        public string Edition { get; set; } = string.Empty;
        public bool AiOff { get; set; }
        public string Status { get; set; } = string.Empty;  // the draft's status on step 3
        public List<FirstPagesController.ReviewPage> Pages { get; set; } = new();
        public int Used { get; set; }
        public string DesignName { get; set; } = string.Empty;
        public string SiteAddress { get; set; } = string.Empty;   // what See my website opens; "" when there is none
        public bool BuilderOn { get; set; }
        public string LogoUrl { get; set; } = string.Empty;
        public int HomePageId { get; set; }
        public string Domain { get; set; } = string.Empty;       // the address the site answers on now
        public bool OwnDomain { get; set; }
        public List<Todo> Todos { get; set; } = new();
    }

    // One line of the finish list. Done is read from the website itself, never ticked by hand.
    public sealed record Todo(string Key, string Title, string Detail, bool Done);

    // The finish list (the owner's local test, 2026-12-28: "from the page that says your website is ready it is not
    // ready", and leaving it for the logo lost the other choices). What a new site still lacks is read from the site,
    // so the same list can be shown on the finish page and counted on the Dashboard, and coming back loses nothing.
    public static async Task<List<Todo>> TodosAsync(IPRODbContext db, int agentId)
    {
        var list = new List<Todo>();
        var site = await db.AgentWebsites.AsNoTracking().Include(w => w.Template).FirstOrDefaultAsync(w => w.AgentUserId == agentId);
        if (site == null) return list;
        var draft = await db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == agentId);
        var used = draft?.Proposal().Count(p => p.Decision == FirstPagesProposedPage.Used) ?? 0;
        var banner = await db.WebsiteContentBlocks.AsNoTracking()
            .AnyAsync(b => b.BlockType == WebsiteBlockTypes.Hero && b.ImageUrl != null && b.ImageUrl != ""
                && db.WebsitePages.Any(p => p.Id == b.WebsitePageId && p.AgentWebsiteId == site.Id && p.IsHomePage));
        list.Add(new Todo("design", "Your design", site.Template?.Name ?? string.Empty, true));
        list.Add(new Todo("pages", "Your first pages",
            used > 0 ? $"{used} of your pages have the wording written from your answers." : "Your pages have their starter wording. You can change any of it.", true));
        list.Add(new Todo("logo", "Your logo",
            string.IsNullOrWhiteSpace(site.LogoUrl) ? "Without one, your business name is shown in its place." : "Your logo is on your website.", !string.IsNullOrWhiteSpace(site.LogoUrl)));
        list.Add(new Todo("banner", "A picture on your Home page",
            banner ? "Your Home page's banner has a picture." : "The banner at the top of your Home page shows a placeholder until it has a picture.", banner));
        return list;
    }

    // The Dashboard's "Finish your website" card: how many of the list are done, or null when there is no card to show
    // (the set-up is not finished, everything is done, or the adviser hid it).
    public static async Task<(int Done, int Count)?> FinishCardAsync(IPRODbContext db, int agentId)
    {
        var draft = await db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == agentId);
        if (draft?.Answers().Setup != SetupSteps.Done) return null;
        var todos = await TodosAsync(db, agentId);
        var done = todos.Count(t => t.Done);
        return todos.Count > 0 && done < todos.Count ? (done, todos.Count) : null;
    }

    // The look step shows the adviser's own words: the drafted wording laid over the preview's copy of the pages. The
    // pages given are untracked copies; nothing is stored. A page already decided is shown as the website has it.
    public static async Task ShowDraftAsync(IPRODbContext db, int agentId, IEnumerable<WebsitePage> pages)
    {
        var draft = await db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == agentId && d.Status == FirstPagesStatus.Ready);
        if (draft == null) return;
        var words = draft.Proposal().Where(p => p.Decision.Length == 0).SelectMany(p => p.Blocks)
            .GroupBy(b => b.BlockId).ToDictionary(g => g.Key, g => g.First());
        foreach (var block in pages.SelectMany(p => p.Blocks))
        {
            if (!words.TryGetValue(block.Id, out var proposed)) continue;
            block.Heading = proposed.Heading;
            block.Subheading = proposed.Subheading;
            block.Body = proposed.Body;
            block.LayoutVariant = FirstPagesController.LayoutAfterUse(block.BlockType, block.LayoutVariant);
        }
    }

    // A logo is stored the moment it is sent (on My Website it is kept only by Save, further down the page). Returns
    // what to tell the adviser when it is refused, or null.
    private async Task<string?> StoreLogoAsync(IFormFile? logo)
    {
        if (logo == null || logo.Length == 0) return null;
        if (logo.Length > 8 * 1024 * 1024) return "Logo images must be 8 MB or smaller.";
        var site = await _db.AgentWebsites.FirstOrDefaultAsync(w => w.AgentUserId == AgentId);
        if (site == null) return "Your website could not be found.";
        // 585: judged by what it is, not by its name (UploadedPicture), as My Website does.
        await using var stream = logo.OpenReadStream();
        var header = await IPRO.Utility.UploadedPicture.HeaderAsync(stream);
        var picture = IPRO.Utility.UploadedPicture.Of(header);
        if (picture == null) return IPRO.Utility.UploadedPicture.Refusal(header);
        var replaced = site.LogoUrl;
        // The owner's local test, 2026-12-28: with the picture store not answering, the step hung on its retries and then
        // showed an error page. A logo that cannot be stored never holds the set-up back: say so and go on.
        try
        {
            site.LogoUrl = await _blob.UploadAsync(stream, IPRO.Utility.UploadedPicture.StoredName(logo.FileName, picture), "agent-logos", picture.ContentType, isPrivate: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HttpContext.RequestServices?.GetService<ILogger<SetupController>>()?.LogError(ex, "The set-up could not store a logo for agent {AgentId}", AgentId);
            return "Your logo could not be stored just now.";
        }
        site.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        // Only after the new address is stored, and only when nothing else still uses the old file (as My Website does).
        if (!string.IsNullOrWhiteSpace(replaced) && replaced != site.LogoUrl && !await BlobReferences.IsReferencedAsync(_db, replaced))
        {
            try { await _blob.DeleteAsync(replaced); } catch (Exception) { /* the old file stays; the new logo is in place */ }
        }
        return null;
    }

    // The step the Dashboard's card resumes at: 1 for a new account that has not begun (the card then says Set up your
    // website), 2 or 3 for one that left midway, 0 when there is nothing to offer.
    public static async Task<int> ResumeStepAsync(IPRODbContext db, int agentId, DateTime nowUtc)
    {
        var draft = await db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == agentId);
        if (draft == null) return await FirstPagesController.OfferedAsync(db, agentId, nowUtc) ? 1 : 0;
        return draft.Answers().Setup switch { SetupSteps.Look => 2, SetupSteps.Pages => 3, _ => 0 };
    }

    // The set-up moves on: kept with the answers, on the account's one draft row.
    public static async Task MarkAsync(IPRODbContext db, int agentId, string step)
    {
        var draft = await db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == agentId);
        if (draft == null) return;
        var answers = draft.Answers();
        if (answers.Setup.Length == 0) return;              // the account is not in the guided set-up
        answers.Setup = step;
        draft.Set(answers);
        draft.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    public static async Task<bool> InSetupAsync(IPRODbContext db, int agentId) =>
        (await db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == agentId))?.Answers().Setup is SetupSteps.Look or SetupSteps.Pages;

    // The front door: the welcome, or straight to the step the adviser left at.
    [HttpGet]
    public async Task<IActionResult> Index()
    {
        var draft = await _db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        return draft?.Answers().Setup switch
        {
            SetupSteps.Look => RedirectToAction(nameof(Look)),
            SetupSteps.Pages => RedirectToAction(nameof(Pages)),
            _ => View(new Screen { Step = 0 })
        };
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Later()
    {
        // "Not now": as the first-pages Skip did. The card goes; Write my pages with AI and Design stay under My Website.
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        if (draft == null) _db.FirstPagesDrafts.Add(new FirstPagesDraft { AgentUserId = AgentId, Status = FirstPagesStatus.Skipped });
        else
        {
            var answers = draft.Answers();
            answers.Setup = string.Empty;
            draft.Set(answers);
            draft.UpdatedAt = DateTime.UtcNow;
        }
        try { await _db.SaveChangesAsync(); } catch (DbUpdateException) { }
        return Redirect("/portal/Dashboard");
    }

    // ---- step 1: Your business

    [HttpGet]
    public async Task<IActionResult> Business()
    {
        var agent = await _db.AgentUsers.AsNoTracking().FirstAsync(a => a.Id == AgentId);
        var earlier = (await _db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == AgentId))?.Answers() ?? new FirstPagesAnswers();
        return View(new Screen
        {
            Step = 1, Edition = agent.BusinessType, AiOff = agent.AiDisabled,
            LogoUrl = await _db.AgentWebsites.AsNoTracking().Where(w => w.AgentUserId == AgentId).Select(w => w.LogoUrl).FirstOrDefaultAsync() ?? string.Empty,
            Form = new FirstPagesController.AnswersForm
            {
                Profession = earlier.Profession.Length > 0 ? earlier.Profession : agent.Profession,
                Services = earlier.Services, Area = earlier.Area, YearsInBusiness = earlier.YearsInBusiness,
                WhoYouHelp = earlier.WhoYouHelp, SetsYouApart = earlier.SetsYouApart,
            }
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Business(FirstPagesController.AnswersForm form, IFormFile? logo = null)
    {
        var answers = FirstPagesController.Clean(form);
        if (answers.Profession.Length == 0)
        {
            TempData["Error"] = "Tell us your line of work first. It is the one answer the set-up needs.";
            return RedirectToAction(nameof(Business));
        }
        var agent = await _db.AgentUsers.FirstAsync(a => a.Id == AgentId);
        agent.Profession = answers.Profession;
        answers.Setup = SetupSteps.Look;

        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        if (draft == null) _db.FirstPagesDrafts.Add(draft = new FirstPagesDraft { AgentUserId = AgentId });
        // With nothing but the line of work there is nothing to write from, and an account with AI off sends nothing:
        // the starter pages stay, and step 3 says so. A draft already being written is left to finish.
        var write = !answers.IsEmpty && !agent.AiDisabled;
        if (draft.Status != FirstPagesStatus.Writing || draft.Id == 0)
        {
            draft.Status = write ? FirstPagesStatus.Writing : FirstPagesStatus.Skipped;
            draft.Set(new List<FirstPagesProposedPage>());
        }
        else write = false;
        draft.Set(answers);
        draft.UpdatedAt = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return RedirectToAction(nameof(Index));   // a double-pressed button: the other request made the draft
        }
        if (write) _jobs?.Enqueue<IPRO.Scheduler.FirstPagesJob>(job => job.WriteAsync(draft.Id));
        // The logo, when one was chosen, is on the website before the look step draws it. A refused file does not hold
        // the set-up back: the answers are saved, and the finish list offers the logo again.
        var refused = await StoreLogoAsync(logo);
        if (refused != null) TempData["Error"] = refused + " Your answers are saved; you can add your logo at the end.";
        return RedirectToAction(nameof(Look));
    }

    // ---- step 2: Your look (the Design page in its set-up dress)

    [HttpGet]
    public async Task<IActionResult> Look()
    {
        if (!await InSetupAsync(_db, AgentId)) return RedirectToAction(nameof(Index));
        return RedirectToAction("Design", "Website", new { setup = true });
    }

    // "Keep the design I have": the look is not changed, and the set-up moves on.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> KeepLook()
    {
        await MarkAsync(_db, AgentId, SetupSteps.Pages);
        return RedirectToAction(nameof(Pages));
    }

    // ---- step 3: Your pages

    [HttpGet]
    public async Task<IActionResult> Pages()
    {
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        var setup = draft?.Answers().Setup;
        if (draft == null || setup is not (SetupSteps.Look or SetupSteps.Pages)) return RedirectToAction(nameof(Index));
        if (setup == SetupSteps.Look) return RedirectToAction(nameof(Look));
        if (draft is { Status: FirstPagesStatus.Writing } && draft.UpdatedAt < DateTime.UtcNow - FirstPagesController.WritingLimit)
        {
            draft.Status = FirstPagesStatus.Failed;
            draft.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }
        var agent = await _db.AgentUsers.AsNoTracking().FirstAsync(a => a.Id == AgentId);
        var model = new Screen { Step = 3, Status = draft.Status, AiOff = agent.AiDisabled, DesignName = await DesignNameAsync() };
        if (draft.Status == FirstPagesStatus.Ready)
        {
            model.Pages = await FirstPagesController.ReviewAsync(_db, AgentId, draft);
            model.Used = draft.Proposal().Count(p => p.Decision == FirstPagesProposedPage.Used);
        }
        return View(model);
    }

    // What step 3 asks while the pages are being written: only the status, so the page can go on by itself.
    [HttpGet]
    public async Task<IActionResult> Writing()
    {
        var status = await _db.FirstPagesDrafts.AsNoTracking().Where(d => d.AgentUserId == AgentId).Select(d => d.Status).FirstOrDefaultAsync();
        Response.Headers.CacheControl = "no-store";
        return Json(new { writing = status == FirstPagesStatus.Writing });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Use(int pageId)
    {
        await FirstPagesController.DecideAsync(_db, AgentId, pageId, FirstPagesProposedPage.Used);
        return await AfterDecisionAsync();
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Keep(int pageId)
    {
        await FirstPagesController.DecideAsync(_db, AgentId, pageId, FirstPagesProposedPage.Kept);
        return await AfterDecisionAsync();
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UseAll()
    {
        var draft = await _db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == AgentId && d.Status == FirstPagesStatus.Ready);
        foreach (var page in draft?.Proposal().Where(p => p.Decision.Length == 0).ToList() ?? new())
        {
            _db.ChangeTracker.Clear();
            await FirstPagesController.DecideAsync(_db, AgentId, page.PageId, FirstPagesProposedPage.Used);
        }
        return await FinishAsync();
    }

    // The last page decided ends the step by itself: no button to hunt for.
    private async Task<IActionResult> AfterDecisionAsync()
    {
        var status = await _db.FirstPagesDrafts.AsNoTracking().Where(d => d.AgentUserId == AgentId).Select(d => d.Status).FirstOrDefaultAsync();
        return status == FirstPagesStatus.Ready ? RedirectToAction(nameof(Pages)) : await FinishAsync();
    }

    // Finish: a page not decided keeps the wording it has (its proposal is no longer offered), and the set-up is done.
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Finish() => FinishAsync();

    private async Task<IActionResult> FinishAsync()
    {
        _db.ChangeTracker.Clear();
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        if (draft != null)
        {
            if (draft.Status == FirstPagesStatus.Ready)
            {
                var proposal = draft.Proposal();
                foreach (var page in proposal.Where(p => p.Decision.Length == 0)) page.Decision = FirstPagesProposedPage.Kept;
                draft.Set(proposal);
                draft.Status = FirstPagesStatus.Done;
            }
            var answers = draft.Answers();
            answers.Setup = SetupSteps.Done;
            draft.Set(answers);
            draft.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }
        return RedirectToAction(nameof(Done));
    }

    // "Your website is ready": the finished site and what can be done next, each with its own button.
    [HttpGet]
    public async Task<IActionResult> Done()
    {
        var agent = await _db.AgentUsers.AsNoTracking().FirstAsync(a => a.Id == AgentId);
        var site = await _db.AgentWebsites.AsNoTracking().FirstOrDefaultAsync(w => w.AgentUserId == AgentId);
        var address = string.Empty;
        if (site != null)
        {
            if (StagingGuard.IsStaging(_configuration))
            {
                // 611: on staging the public address belongs to the live server; the portal's preview shows this copy.
                var home = await _db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == site.Id && p.IsHomePage).Select(p => (int?)p.Id).FirstOrDefaultAsync();
                if (home != null) address = "/portal/WebsitePages/Preview/" + home;
            }
            else
            {
                var host = string.IsNullOrWhiteSpace(site.CustomDomain) ? agent.DomainName : site.CustomDomain;
                if (!string.IsNullOrWhiteSpace(host)) address = "https://" + host;
            }
        }
        var beta = site == null ? null : await IPRO.Business.SiteImport.BuilderBeta.FindAsync(_db, AgentId);
        var draft = await _db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        return View(new Screen
        {
            Step = 4, DesignName = await DesignNameAsync(), SiteAddress = address,
            Used = draft?.Proposal().Count(p => p.Decision == FirstPagesProposedPage.Used) ?? 0,
            BuilderOn = beta?.Enabled == true && WebsiteBuilderController.BuilderBaseUrl(_configuration) != null,
            LogoUrl = site?.LogoUrl ?? string.Empty,
            HomePageId = site == null ? 0 : await _db.WebsitePages.AsNoTracking().Where(x => x.AgentWebsiteId == site.Id && x.IsHomePage).Select(x => x.Id).FirstOrDefaultAsync(),
            Domain = string.IsNullOrWhiteSpace(site?.CustomDomain) ? agent.DomainName ?? string.Empty : site!.CustomDomain,
            OwnDomain = !string.IsNullOrWhiteSpace(site?.CustomDomain),
            Todos = await TodosAsync(_db, AgentId)
        });
    }

    // The logo from the finish list: stored at once, and the list is shown again with it ticked.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Logo(IFormFile? logo)
    {
        if (logo == null || logo.Length == 0) TempData["Error"] = "Choose your logo's file first.";
        else
        {
            var refused = await StoreLogoAsync(logo);
            if (refused != null) TempData["Error"] = refused;
            else TempData["Success"] = "Your logo is on your website.";
        }
        return RedirectToAction(nameof(Done));
    }

    // "Hide this" on the Dashboard's Finish card. The list itself stays where it is, under My Website.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Hide()
    {
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        if (draft != null && draft.Answers().Setup == SetupSteps.Done)
        {
            var answers = draft.Answers();
            answers.Setup = SetupSteps.Closed;
            draft.Set(answers);
            draft.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }
        return Redirect("/portal/Dashboard");
    }

    private async Task<string> DesignNameAsync() =>
        await _db.AgentWebsites.AsNoTracking().Where(w => w.AgentUserId == AgentId).Select(w => w.Template!.Name).FirstOrDefaultAsync() ?? string.Empty;
}
