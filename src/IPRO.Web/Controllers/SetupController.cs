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
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public SetupController(IPRODbContext db, IConfiguration configuration, Hangfire.IBackgroundJobClient? jobs = null)
    {
        _db = db;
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
            Form = new FirstPagesController.AnswersForm
            {
                Profession = earlier.Profession.Length > 0 ? earlier.Profession : agent.Profession,
                Services = earlier.Services, Area = earlier.Area, YearsInBusiness = earlier.YearsInBusiness,
                WhoYouHelp = earlier.WhoYouHelp, SetsYouApart = earlier.SetsYouApart,
            }
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Business(FirstPagesController.AnswersForm form)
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
            BuilderOn = beta?.Enabled == true && WebsiteBuilderController.BuilderBaseUrl(_configuration) != null
        });
    }

    private async Task<string> DesignNameAsync() =>
        await _db.AgentWebsites.AsNoTracking().Where(w => w.AgentUserId == AgentId).Select(w => w.Template!.Name).FirstOrDefaultAsync() ?? string.Empty;
}
