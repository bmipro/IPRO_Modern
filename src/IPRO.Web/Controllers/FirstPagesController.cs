using System.Security.Claims;
using Hangfire;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

// 730 (decision 74, 2026-12-20): "Write my first pages". A new adviser answers a few optional questions about their
// own business; the AI drafts the wording of Home, About, Services and Contact from those answers only; the adviser
// reads each page's proposed text beside what the page says now and presses Use this or Keep what I have. Nothing on
// the website changes before that. One draft an account, on every package. An account with AI switched off, or whose
// draft fails, keeps its pages and is told so in one sentence.
[Authorize]
public class FirstPagesController : Controller
{
    private readonly IPRODbContext _db;
    private readonly Hangfire.IBackgroundJobClient? _jobs;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    // A draft still "Writing" after this long is treated as failed: the job was lost or the AI never answered.
    public static readonly TimeSpan WritingLimit = TimeSpan.FromMinutes(5);
    // The Dashboard offers it to an account this new that has not answered or skipped.
    public const int OfferedForDays = 30;

    public FirstPagesController(IPRODbContext db, Hangfire.IBackgroundJobClient? jobs = null)
    {
        _db = db;
        _jobs = jobs;
    }

    public sealed class AnswersForm
    {
        public string? Profession { get; set; }
        public string? Services { get; set; }
        public string? Area { get; set; }
        public int? YearsInBusiness { get; set; }
        public string? WhoYouHelp { get; set; }
        public string? SetsYouApart { get; set; }
    }

    public sealed class ScreenModel
    {
        public FirstPagesDraft? Draft { get; set; }
        public AnswersForm Form { get; set; } = new();
        public string Edition { get; set; } = string.Empty;
        public bool AiOff { get; set; }
        public List<ReviewPage> Pages { get; set; } = new();
        // 792: the pages this site has that a draft covers, a builder draft that would replace them, and the Home
        // page when its banner has no picture yet.
        public List<string> PageTitles { get; set; } = new();
        public bool BuilderDraft { get; set; }
        public int? BannerWithoutPicturePageId { get; set; }
    }

    public sealed record ReviewPage(FirstPagesProposedPage Proposed, List<ReviewBlock> Blocks)
    {
        // 811: a section of this page was saved after its new wording was written, so Use this would replace what the
        // adviser wrote since. Only for a page still waiting, and only when the proposal carries its time.
        public bool ChangedSince { get; init; }
    }
    public sealed record ReviewBlock(WebsiteContentBlock Now, FirstPagesProposedBlock Proposed);

    public static async Task<bool> OfferedAsync(IPRODbContext db, int agentId, DateTime nowUtc) =>
        await db.AgentUsers.AsNoTracking().AnyAsync(a => a.Id == agentId && !a.AiDisabled && a.CreatedAt > nowUtc.AddDays(-OfferedForDays))
        && !await db.FirstPagesDrafts.AsNoTracking().AnyAsync(d => d.AgentUserId == agentId);

    public static async Task<bool> WaitingAsync(IPRODbContext db, int agentId) =>
        await db.FirstPagesDrafts.AsNoTracking().AnyAsync(d => d.AgentUserId == agentId && d.Status == FirstPagesStatus.Ready);

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        var agent = await _db.AgentUsers.AsNoTracking().FirstAsync(a => a.Id == AgentId);
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        if (draft is { Status: FirstPagesStatus.Writing } && draft.UpdatedAt < DateTime.UtcNow - WritingLimit)
        {
            draft.Status = FirstPagesStatus.Failed;
            draft.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }
        var model = new ScreenModel
        {
            Draft = draft,
            Edition = agent.BusinessType,
            AiOff = agent.AiDisabled,
            Form = new AnswersForm { Profession = agent.Profession },
        };
        if (draft != null)
        {
            // Start again (the owner, 2026-12-20): the questions come back with what was answered before.
            var earlier = draft.Answers();
            model.Form = new AnswersForm
            {
                Profession = earlier.Profession.Length > 0 ? earlier.Profession : agent.Profession,
                Services = earlier.Services, Area = earlier.Area, YearsInBusiness = earlier.YearsInBusiness,
                WhoYouHelp = earlier.WhoYouHelp, SetsYouApart = earlier.SetsYouApart,
            };
        }
        if (draft?.Status == FirstPagesStatus.Ready) model.Pages = await ReviewAsync(draft);
        var website = await _db.AgentWebsites.AsNoTracking().FirstOrDefaultAsync(w => w.AgentUserId == AgentId);
        if (website != null)
        {
            var sitePages = await _db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == website.Id).Include(p => p.Blocks).OrderBy(p => p.SortOrder).ToListAsync();
            var covered = FirstPagesWriter.BlocksOf(sitePages);
            model.PageTitles = sitePages.Where(p => covered.Any(b => b.PageId == p.Id)).Select(p => p.Title).ToList();
            model.BuilderDraft = (await IPRO.Business.SiteImport.BuilderBeta.StateAsync(_db, website, DateTime.UtcNow)).OpenDraft != null;
            var home = sitePages.FirstOrDefault(p => p.IsHomePage);
            var banner = home?.Blocks.Where(b => b.IsVisible && b.BlockType == WebsiteBlockTypes.Hero).OrderBy(b => b.SortOrder).FirstOrDefault();
            if (banner != null && string.IsNullOrWhiteSpace(banner.ImageUrl)) model.BannerWithoutPicturePageId = home!.Id;
        }
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Answers(AnswersForm form)
    {
        // One draft an account at a time: a first one, or one the adviser asked to start again.
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        if (draft != null && draft.Status != FirstPagesStatus.Asking) return RedirectToAction(nameof(Index));
        var agent = await _db.AgentUsers.FirstAsync(a => a.Id == AgentId);
        if (agent.AiDisabled)
        {
            TempData["Error"] = AiDraftAllowance.AiOffMessage;
            return RedirectToAction(nameof(Index));
        }
        var answers = Clean(form);
        if (answers.IsEmpty)
        {
            TempData["Error"] = "Answer at least one of the questions so there is something to write from, or choose Skip.";
            return RedirectToAction(nameof(Index));
        }
        if (answers.Profession.Length > 0) agent.Profession = answers.Profession;

        if (draft == null) _db.FirstPagesDrafts.Add(draft = new FirstPagesDraft { AgentUserId = AgentId });
        draft.Status = FirstPagesStatus.Writing;
        answers.Setup = draft.Answers().Setup;   // 810: where the guided set-up stands is kept
        draft.Set(answers);
        draft.Set(new List<FirstPagesProposedPage>());   // an earlier draft's wording is not offered again
        draft.UpdatedAt = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // A double-pressed button: the other request made the account's one draft.
            return RedirectToAction(nameof(Index));
        }
        _jobs?.Enqueue<IPRO.Scheduler.FirstPagesJob>(job => job.WriteAsync(draft.Id));
        return RedirectToAction(nameof(Index));
    }

    // What a posted form says, held to the limits (shared with the guided set-up, 810).
    public static FirstPagesAnswers Clean(AnswersForm form) => new()
    {
        Profession = Professions.Clean(form.Profession),
        Services = Cut(form.Services, FirstPagesAnswers.ServicesMax, keepLines: true),
        Area = Cut(form.Area, FirstPagesAnswers.AreaMax),
        YearsInBusiness = form.YearsInBusiness is > 0 and <= FirstPagesAnswers.YearsMax ? form.YearsInBusiness : null,
        WhoYouHelp = Cut(form.WhoYouHelp, FirstPagesAnswers.TextMax),
        SetsYouApart = Cut(form.SetsYouApart, FirstPagesAnswers.TextMax),
    };

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Skip()
    {
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        if (draft == null) _db.FirstPagesDrafts.Add(new FirstPagesDraft { AgentUserId = AgentId, Status = FirstPagesStatus.Skipped });
        else if (draft.Status == FirstPagesStatus.Asking) { draft.Status = FirstPagesStatus.Skipped; draft.UpdatedAt = DateTime.UtcNow; }
        try { await _db.SaveChangesAsync(); } catch (DbUpdateException) { }
        return Redirect("/portal/Dashboard");
    }

    // Start again (the owner, 2026-12-20: "is there a redo button ... what happens if I opted out the first day and
    // want to revisit"): from a skipped, finished, failed or waiting draft back to the questions, earlier answers
    // filled in. Nothing on the site changes; pages already taken with Use this stay as they are. Each new draft
    // counts against the day's AI allowance like any other.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> StartAgain()
    {
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        if (draft != null && draft.Status != FirstPagesStatus.Writing && draft.Status != FirstPagesStatus.Asking)
        {
            draft.Status = FirstPagesStatus.Asking;
            draft.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }
        return RedirectToAction(nameof(Index));
    }

    // Use this: the page's blocks take the proposed wording. Only blocks that are still on that page of this adviser's
    // own site are written; a block removed since the draft was made is passed over.
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Use(int pageId) => DecideAsync(pageId, FirstPagesProposedPage.Used);

    // The layout a block has once its drafted wording is taken: services become the check list unless the adviser
    // picked a layout other than the cards; every other block keeps its own.
    public static string LayoutAfterUse(string blockType, string? layout) =>
        blockType == WebsiteBlockTypes.Services && (string.IsNullOrEmpty(layout) || layout == "cards") ? "list" : layout ?? string.Empty;

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Keep(int pageId) => DecideAsync(pageId, FirstPagesProposedPage.Kept);

    private async Task<IActionResult> DecideAsync(int pageId, string decision)
    {
        var title = await DecideAsync(_db, AgentId, pageId, decision);
        if (title != null && decision == FirstPagesProposedPage.Used)
            TempData["Success"] = $"Your {title} page now uses the new wording. You can change any of it under Pages.";
        return RedirectToAction(nameof(Index));
    }

    // One page of the waiting draft is used or kept; the page's title when that happened, null when there was nothing to
    // decide (shared with the guided set-up, 810).
    public static async Task<string?> DecideAsync(IPRODbContext _db, int AgentId, int pageId, string decision)
    {
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId && d.Status == FirstPagesStatus.Ready);
        if (draft == null) return null;
        var proposal = draft.Proposal();
        var page = proposal.FirstOrDefault(p => p.PageId == pageId && p.Decision.Length == 0);
        if (page == null) return null;

        if (decision == FirstPagesProposedPage.Used)
        {
            var ids = page.Blocks.Select(b => b.BlockId).ToList();
            var blocks = await _db.WebsiteContentBlocks
                .Where(b => ids.Contains(b.Id) && b.WebsitePageId == pageId
                    && _db.WebsitePages.Any(p => p.Id == pageId && _db.AgentWebsites.Any(w => w.Id == p.AgentWebsiteId && w.AgentUserId == AgentId)))
                .ToListAsync();
            foreach (var block in blocks)
            {
                var proposed = page.Blocks.First(b => b.BlockId == block.Id);
                block.Heading = proposed.Heading;
                block.Subheading = proposed.Subheading;
                block.Body = proposed.Body;
                // 792 (the owner's choice, 2026-12-22: "Compact check list"): the drafted services are names only, and as
                // cards each name sat alone in a tall empty box. The check list is a layout the page editor already has;
                // a layout the adviser picked there other than the cards is left alone.
                block.LayoutVariant = LayoutAfterUse(block.BlockType, block.LayoutVariant);
                // 810: stamped as the page editor stamps a section it saves, so the builder card can tell that the
                // website changed after a draft was started (BuilderBeta.ChangedSinceDraftAsync).
                block.UpdatedAt = DateTime.UtcNow;
            }
        }
        page.Decision = decision;
        draft.Set(proposal);
        if (proposal.All(p => p.Decision.Length > 0)) draft.Status = FirstPagesStatus.Done;
        draft.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return page.Title;
    }

    private Task<List<ReviewPage>> ReviewAsync(FirstPagesDraft draft) => ReviewAsync(_db, AgentId, draft);

    public static async Task<List<ReviewPage>> ReviewAsync(IPRODbContext _db, int AgentId, FirstPagesDraft draft)
    {
        var proposal = draft.Proposal();
        var ids = proposal.SelectMany(p => p.Blocks).Select(b => b.BlockId).ToList();
        var now = await _db.WebsiteContentBlocks.AsNoTracking()
            .Where(b => ids.Contains(b.Id)
                && _db.WebsitePages.Any(p => p.Id == b.WebsitePageId && _db.AgentWebsites.Any(w => w.Id == p.AgentWebsiteId && w.AgentUserId == AgentId)))
            .ToDictionaryAsync(b => b.Id);
        return proposal.Select(p => new ReviewPage(p,
                p.Blocks.Where(b => now.ContainsKey(b.BlockId)).Select(b => new ReviewBlock(now[b.BlockId], b)).ToList())
            {
                // 811: the page editor stamps a section it saves (UpdatedAt); one stamped after the wording was written
                // was changed by hand since. A proposal from before 811 has no time, and says nothing.
                ChangedSince = ChangedByHand(p, now)
            })
            .Where(p => p.Blocks.Count > 0).ToList();
    }

    // 811 (the second read of the batch): by the WORDS. A section whose wording was kept when the pages were read
    // (FirstPagesProposedBlock.Was) counts when it now says something else; a new picture alone does not, though the
    // page editor stamps the section's time for it. A proposal without the kept wording goes by the time, as before.
    public static bool ChangedByHand(FirstPagesProposedPage page, IReadOnlyDictionary<int, WebsiteContentBlock> now)
    {
        if (page.Decision.Length > 0) return false;
        foreach (var proposed in page.Blocks)
        {
            if (!now.TryGetValue(proposed.BlockId, out var block)) continue;
            if (proposed.Was.Length > 0)
            {
                if (FirstPagesProposedBlock.Wording(block.Heading, block.Subheading, block.Body) != proposed.Was) return true;
            }
            else if (page.WrittenAt is DateTime written && block.UpdatedAt > written) return true;
        }
        return false;
    }

    private static string Cut(string? typed, int max, bool keepLines = false)
    {
        if (string.IsNullOrWhiteSpace(typed)) return string.Empty;
        var text = typed.Replace("\r", "");
        text = new string(text.Where(c => (keepLines && c == '\n') || !char.IsControl(c)).ToArray()).Trim();
        return text.Length > max ? text[..max].TrimEnd() : text;
    }
}
