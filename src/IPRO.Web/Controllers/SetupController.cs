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

    // 811: an account that keeps its own website (646) has no iPro website to set up. Every action here sends it to
    // My Website, which shows that account its own-website page.
    public override async Task OnActionExecutionAsync(Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext context,
        Microsoft.AspNetCore.Mvc.Filters.ActionExecutionDelegate next)
    {
        if (await OwnWebsitePreference.IsChosenAsync(_db, AgentId))
        {
            context.Result = Redirect("/portal/Website");
            return;
        }
        await next();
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
        public bool LookChosen { get; set; }                 // 814: step 1 opened again after the look was chosen
        public string SiteAddress { get; set; } = string.Empty;   // what See my website opens; "" when there is none
        public bool BuilderOn { get; set; }
        public string LogoUrl { get; set; } = string.Empty;
        public int HomePageId { get; set; }
        public string Domain { get; set; } = string.Empty;       // the address the site answers on now
        public bool OwnDomain { get; set; }
        // 811: the Dashboard still shows the Finish card for this account (the set-up is done and the card not hidden).
        public bool OnDashboard { get; set; }
        public List<Todo> Todos { get; set; } = new();
        // 815 (decision 88): the starter pages a business that is not an advice office may not need, and whether the
        // owner already said to keep them.
        public List<ExtraPage> Extras { get; set; } = new();
        public bool ExtrasKept { get; set; }
    }

    // One line of the finish list. Done is read from the website itself, never ticked by hand.
    public sealed record Todo(string Key, string Title, string Detail, bool Done);

    // ---- 815 (decision 88, the owner 2026-12-29: "Yes, add it"): pages you may not need
    //
    // Every account starts with the same pages, written for advice businesses: Free Newsletter, Request Meeting, and
    // Resources with its articles ("Questions Worth Asking Before You Choose an Advisor"). Staging walk 2 showed them on
    // a hair salon's and a plumber's website. The finish list offers to hide them: a hidden page is unpublished, so it
    // leaves the website and its menu and stays under Manage Pages; nothing is deleted. Offered on the Generic edition
    // to every kind of business but a professional office, whose website those pages suit.
    public sealed record ExtraPage(string Slug, string Title, int Pages, bool Shown);

    public const string MeetingSlug = "request-meeting", ContactSlug = "contact";
    public static readonly IReadOnlyList<string> ExtraSlugs = new[] { "free-newsletter", MeetingSlug, "resources" };

    private static List<WebsitePage> WithPagesBeneath(List<WebsitePage> all, WebsitePage top)
    {
        var family = new List<WebsitePage> { top };
        for (var i = 0; i < family.Count; i++)
            family.AddRange(all.Where(p => p.ParentPageId == family[i].Id && !family.Contains(p)).ToList());
        return family;
    }

    public static async Task<List<ExtraPage>> ExtrasAsync(IPRODbContext db, int agentId)
    {
        var list = new List<ExtraPage>();
        var agent = await db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId);
        if (agent == null || !string.Equals((agent.BusinessType ?? string.Empty).Trim(), Professions.Generic, StringComparison.OrdinalIgnoreCase)) return list;
        if (DesignFamilies.For(agent.Profession, agent.BusinessType) == DesignFamilies.Offices) return list;
        var siteId = await db.AgentWebsites.AsNoTracking().Where(w => w.AgentUserId == agentId).Select(w => (int?)w.Id).FirstOrDefaultAsync();
        if (siteId == null) return list;
        var pages = await db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == siteId).ToListAsync();
        // 816: a website that started from its kind of business's own starter pack has none of the advice-firm pages;
        // its Tips page (addressed "resources" too) holds its own three articles and is not one to offer hiding.
        if (StarterPacks.For(agent) is { } pack && pages.Any(p => string.Equals(p.Slug, pack.RequestSlug, StringComparison.OrdinalIgnoreCase))
            && !pages.Any(p => string.Equals(p.Slug, MeetingSlug, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Slug, "free-newsletter", StringComparison.OrdinalIgnoreCase)))
            return list;
        foreach (var slug in ExtraSlugs)
        {
            var top = pages.FirstOrDefault(p => p.ParentPageId == null && !p.IsHomePage && string.Equals(p.Slug, slug, StringComparison.OrdinalIgnoreCase));
            if (top == null) continue;
            var family = WithPagesBeneath(pages, top);
            list.Add(new ExtraPage(slug, string.IsNullOrWhiteSpace(top.NavigationLabel) ? top.Title : top.NavigationLabel, family.Count, top.IsPublished));
        }
        return list;
    }

    private static bool OpensMeetingPage(string? address)
    {
        var path = (address ?? string.Empty).Trim().TrimEnd('/').TrimStart('/');
        return string.Equals(path, MeetingSlug, StringComparison.OrdinalIgnoreCase);
    }

    // Hides the chosen ones of the pages ExtrasAsync offers. What it did, in sentences for the owner; Hidden is empty
    // when nothing was hidden. Request Meeting is opened by buttons on the starter pages ("Request a meeting" on Home):
    // those are pointed at the Contact page first, and when that cannot be done the page stays.
    public static async Task<(List<string> Hidden, List<string> Notes)> HideExtrasAsync(IPRODbContext db, int agentId, IEnumerable<string>? slugs)
    {
        var hidden = new List<string>();
        var notes = new List<string>();
        var asked = new HashSet<string>((slugs ?? Array.Empty<string>()).Select(s => (s ?? string.Empty).Trim()), StringComparer.OrdinalIgnoreCase);
        var offered = (await ExtrasAsync(db, agentId)).Where(e => e.Shown && asked.Contains(e.Slug)).ToList();
        if (offered.Count == 0) return (hidden, notes);
        var site = await db.AgentWebsites.FirstAsync(w => w.AgentUserId == agentId);
        var pages = await db.WebsitePages.Where(p => p.AgentWebsiteId == site.Id).ToListAsync();
        var now = DateTime.UtcNow;
        foreach (var extra in offered)
        {
            var top = pages.First(p => p.ParentPageId == null && !p.IsHomePage && string.Equals(p.Slug, extra.Slug, StringComparison.OrdinalIgnoreCase));
            if (extra.Slug == MeetingSlug)
            {
                var pageIds = pages.Select(p => p.Id).ToList();
                var buttons = (await db.WebsiteContentBlocks.Where(b => pageIds.Contains(b.WebsitePageId) && b.ButtonUrl != "").ToListAsync())
                    .Where(b => b.WebsitePageId != top.Id && OpensMeetingPage(b.ButtonUrl)).ToList();
                var contact = pages.FirstOrDefault(p => p.IsPublished && string.Equals(p.Slug, ContactSlug, StringComparison.OrdinalIgnoreCase));
                var inHeader = (site.HeaderSettingsJson ?? string.Empty).Contains("/" + MeetingSlug, StringComparison.OrdinalIgnoreCase);
                if (inHeader || (buttons.Count > 0 && contact == null))
                {
                    notes.Add(inHeader
                        ? $"{extra.Title} stays: a button in your website's header opens it. Change that button under Header & Menu first."
                        : $"{extra.Title} stays: buttons on your pages open it, and there is no published Contact page to send them to.");
                    continue;
                }
                foreach (var button in buttons) button.ButtonUrl = "/" + ContactSlug;
                if (buttons.Count > 0)
                    notes.Add(buttons.Count == 1
                        ? $"1 button that opened {extra.Title} now opens your Contact page."
                        : $"{buttons.Count} buttons that opened {extra.Title} now open your Contact page.");
            }
            foreach (var page in WithPagesBeneath(pages, top).Where(p => p.IsPublished))
            {
                page.IsPublished = false;
                page.UpdatedAt = now;
            }
            hidden.Add(extra.Pages > 1 ? $"{extra.Title} and the {extra.Pages - 1} {(extra.Pages == 2 ? "page" : "pages")} under it" : extra.Title);
        }
        await db.SaveChangesAsync();
        return (hidden, notes);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Extras(string[]? hide, bool keep = false)
    {
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        if (draft == null || draft.Answers().Setup is not (SetupSteps.Done or SetupSteps.Closed)) return RedirectToAction(nameof(Index));
        if (keep)
        {
            var answers = draft.Answers();
            answers.ExtrasKept = true;
            draft.Set(answers);
            await _db.SaveChangesAsync();
            TempData["Success"] = "Kept. Those pages stay on your website; you can hide one here whenever you like.";
            return RedirectToAction(nameof(Done));
        }
        var (hidden, notes) = await HideExtrasAsync(_db, AgentId, hide);
        if (hidden.Count == 0 && notes.Count == 0) TempData["Error"] = "Tick the pages to hide first, or choose Keep them all.";
        else if (hidden.Count == 0) TempData["Error"] = string.Join(" ", notes);
        else TempData["Success"] = "Hidden: " + string.Join("; ", hidden) + ". "
            + (hidden.Count == 1 && !hidden[0].Contains(" under it", StringComparison.Ordinal) ? "It is" : "They are")
            + " off your website and its menu, and still under Manage Pages: open one there and switch Published on to show it again."
            + (notes.Count > 0 ? " " + string.Join(" ", notes) : string.Empty);
        return RedirectToAction(nameof(Done));
    }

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
        // 811: the banner a visitor sees is the first VISIBLE Hero block of the Home page in its order (as
        // FirstPagesController.Index reads it). A hidden banner's picture, or a later one's, does not tick the line.
        var bannerPicture = await db.WebsiteContentBlocks.AsNoTracking()
            .Where(b => b.IsVisible && b.BlockType == WebsiteBlockTypes.Hero
                && db.WebsitePages.Any(p => p.Id == b.WebsitePageId && p.AgentWebsiteId == site.Id && p.IsHomePage))
            .OrderBy(b => b.SortOrder).ThenBy(b => b.Id)
            .Select(b => b.ImageUrl ?? string.Empty).FirstOrDefaultAsync();   // null only when there is no such banner
        var banner = !string.IsNullOrWhiteSpace(bannerPicture);
        list.Add(new Todo("design", "Your design", site.Template?.Name ?? string.Empty, true));
        // 811: with no page counted as used, the list cannot tell whose wording the pages carry (an earlier draft's pages
        // may have been used, or the adviser wrote them by hand), so it no longer says "starter wording".
        list.Add(new Todo("pages", "Your first pages",
            used == 1 ? "1 of your pages has the wording written from your answers." : used > 0 ? $"{used} of your pages have the wording written from your answers." : "Your first pages are in place. You can change any of it.", true));
        list.Add(new Todo("logo", "Your logo",
            string.IsNullOrWhiteSpace(site.LogoUrl) ? "Without one, your business name is shown in its place." : "Your logo is on your website.", !string.IsNullOrWhiteSpace(site.LogoUrl)));
        // 811 (the second read): only when the Home page HAS a banner a visitor sees. With none (hidden or removed)
        // there is no placeholder to speak of, and a line that could never be ticked kept the list open for good.
        if (bannerPicture != null)
        {
            list.Add(new Todo("banner", "A picture on your Home page",
                banner ? "Your Home page's banner has a picture." : "The banner at the top of your Home page shows a placeholder until it has a picture.", banner));
        }
        return list;
    }

    // The Dashboard's "Finish your website" card: how many of the list are done, or null when there is no card to show
    // (the set-up is not finished, everything is done, the adviser hid it, or the account keeps its own website: 811).
    public static async Task<(int Done, int Count)?> FinishCardAsync(IPRODbContext db, int agentId)
    {
        if (await OwnWebsitePreference.IsChosenAsync(db, agentId)) return null;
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
        // 811: an account that keeps its own website (646) has no iPro website to set up.
        if (await OwnWebsitePreference.IsChosenAsync(db, agentId)) return 0;
        var draft = await db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == agentId);
        if (draft == null)
        {
            // 811: a new account is offered the set-up whether AI is on or off. Steps 1 and 3 say what an account with
            // AI off gets, and it still chooses its look. (FirstPagesController.OfferedAsync, the older screen's offer,
            // asks for AI on; with it a new account with AI off never saw the card.)
            var since = nowUtc.AddDays(-FirstPagesController.OfferedForDays);
            return await db.AgentUsers.AsNoTracking().AnyAsync(a => a.Id == agentId && a.CreatedAt > since) ? 1 : 0;
        }
        return draft.Answers().Setup switch { SetupSteps.Look => 2, SetupSteps.Pages => 3, _ => 0 };
    }

    // 811: FirstPagesController.WritingLimit counts from the draft's UpdatedAt. While the pages are being written
    // nothing else may move that time, or the wait starts again and a lost job is never called failed.
    private static void Touch(FirstPagesDraft draft)
    {
        if (draft.Status != FirstPagesStatus.Writing) draft.UpdatedAt = DateTime.UtcNow;
    }

    // The set-up moves on: kept with the answers, on the account's one draft row. 811: only an account in the set-up
    // (at its look or its pages) is moved; a finished or hidden set-up is never taken back to a step.
    public static async Task MarkAsync(IPRODbContext db, int agentId, string step)
    {
        var draft = await db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == agentId);
        if (draft == null) return;
        var answers = draft.Answers();
        if (answers.Setup is not (SetupSteps.Look or SetupSteps.Pages)) return;   // not in the guided set-up, or finished
        answers.Setup = step;
        draft.Set(answers);
        Touch(draft);
        await db.SaveChangesAsync();
    }

    public static async Task<bool> InSetupAsync(IPRODbContext db, int agentId) =>
        (await db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == agentId))?.Answers().Setup is SetupSteps.Look or SetupSteps.Pages;

    // The front door: the welcome, or straight to the step the adviser left at. 811: a set-up that is finished (or
    // finished and hidden) opens its finish list; the welcome is for an account that has not begun.
    [HttpGet]
    public async Task<IActionResult> Index()
    {
        var draft = await _db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        switch (draft?.Answers().Setup)
        {
            case SetupSteps.Look: return RedirectToAction(nameof(Look));
            case SetupSteps.Pages: return RedirectToAction(nameof(Pages));
            case SetupSteps.Done:
            case SetupSteps.Closed: return RedirectToAction(nameof(Done));
        }
        var aiOff = await _db.AgentUsers.AsNoTracking().Where(a => a.Id == AgentId).Select(a => a.AiDisabled).FirstOrDefaultAsync();
        return View(new Screen { Step = 0, AiOff = aiOff });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Later()
    {
        // "Not now": as the first-pages Skip did. The card goes; Write my pages with AI and Design stay under My Website.
        // 811: only an account that has not begun has anything to put off. One with a draft row is midway, finished,
        // or was never offered the card: nothing of it is changed (the old code took a finished set-up back to "not
        // in the set-up", which removed its finish list from the Dashboard).
        if (!await _db.FirstPagesDrafts.AsNoTracking().AnyAsync(d => d.AgentUserId == AgentId))
        {
            _db.FirstPagesDrafts.Add(new FirstPagesDraft { AgentUserId = AgentId, Status = FirstPagesStatus.Skipped });
            try { await _db.SaveChangesAsync(); } catch (DbUpdateException) { }
        }
        return Redirect("/portal/Dashboard");
    }

    // ---- step 1: Your business

    // 811: a set-up that is finished (or finished and hidden) is not started again by opening or posting step 1.
    private async Task<bool> FinishedAsync() =>
        (await _db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == AgentId))?.Answers().Setup is SetupSteps.Done or SetupSteps.Closed;

    // Step 1's screen: the answers given earlier, or (811) the ones just typed when the form is shown again.
    private async Task<Screen> BusinessScreenAsync(FirstPagesAnswers? typed = null)
    {
        var agent = await _db.AgentUsers.AsNoTracking().FirstAsync(a => a.Id == AgentId);
        var saved = (await _db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == AgentId))?.Answers();
        var earlier = typed ?? saved ?? new FirstPagesAnswers();
        return new Screen
        {
            Step = 1, Edition = agent.BusinessType, AiOff = agent.AiDisabled,
            LookChosen = saved?.Setup == SetupSteps.Pages,   // 814: the button then says where it leads, the pages
            LogoUrl = await _db.AgentWebsites.AsNoTracking().Where(w => w.AgentUserId == AgentId).Select(w => w.LogoUrl).FirstOrDefaultAsync() ?? string.Empty,
            Form = new FirstPagesController.AnswersForm
            {
                // What was just typed is shown as typed, an emptied line of work included.
                Profession = typed != null || earlier.Profession.Length > 0 ? earlier.Profession : agent.Profession,
                Services = earlier.Services, Area = earlier.Area, YearsInBusiness = earlier.YearsInBusiness,
                WhoYouHelp = earlier.WhoYouHelp, SetsYouApart = earlier.SetsYouApart,
            }
        };
    }

    [HttpGet]
    public async Task<IActionResult> Business()
    {
        if (await FinishedAsync()) return RedirectToAction(nameof(Done));
        return View(await BusinessScreenAsync());
    }

    // 811: a logo far above the 8 MB it may be still reaches the action, which refuses it in a sentence; without these
    // the server turned the whole request away (above about 28 MB) and the typed answers were lost.
    [HttpPost, ValidateAntiForgeryToken]
    [RequestSizeLimit(60_000_000)]
    [RequestFormLimits(MultipartBodyLengthLimit = 60_000_000)]
    public async Task<IActionResult> Business(FirstPagesController.AnswersForm form, IFormFile? logo = null)
    {
        if (await FinishedAsync()) return RedirectToAction(nameof(Done));
        var answers = FirstPagesController.Clean(form);
        if (answers.Profession.Length == 0)
        {
            // 811: the form is shown again with the other answers as typed (it used to come back empty). Nothing is
            // stored and the set-up is not started.
            TempData["Error"] = "Tell us your line of work first. It is the one answer the set-up needs."
                + (logo is { Length: > 0 } ? " Please choose your logo again." : string.Empty);
            return View(await BusinessScreenAsync(answers));
        }
        var agent = await _db.AgentUsers.FirstAsync(a => a.Id == AgentId);
        agent.Profession = answers.Profession;

        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        // 814 (staging walk 2): someone who came back from step 3 to add detail had chosen their look already; they
        // go on to their pages, where they used to be shown "Your look" a second time with nothing marked as chosen.
        var lookChosen = draft?.Answers().Setup == SetupSteps.Pages;
        answers.Setup = lookChosen ? SetupSteps.Pages : SetupSteps.Look;
        if (draft == null) _db.FirstPagesDrafts.Add(draft = new FirstPagesDraft { AgentUserId = AgentId });
        // With nothing but the line of work there is nothing to write from, and an account with AI off sends nothing:
        // the starter pages stay, and step 3 says so. A draft already being written is left to finish.
        var write = !answers.IsEmpty && !agent.AiDisabled;
        if (draft.Status != FirstPagesStatus.Writing || draft.Id == 0)
        {
            draft.Status = write ? FirstPagesStatus.Writing : FirstPagesStatus.Skipped;
            draft.Set(new List<FirstPagesProposedPage>());
            draft.UpdatedAt = DateTime.UtcNow;   // the wait for the pages (WritingLimit) starts here
        }
        else write = false;   // 811: and its UpdatedAt is left alone, so the wait is not started again
        draft.Set(answers);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return RedirectToAction(nameof(Index));   // a double-pressed button: the other request made the draft
        }
        if (write)
        {
            // 811: when the job cannot be queued the draft would stay "Writing" with nobody writing it, and the adviser
            // met an error page. It is marked failed (step 3 says so and the starter pages stay) and the set-up goes on.
            try
            {
                _jobs?.Enqueue<IPRO.Scheduler.FirstPagesJob>(job => job.WriteAsync(draft.Id));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                HttpContext.RequestServices?.GetService<ILogger<SetupController>>()?.LogError(ex, "The set-up could not queue the first pages for agent {AgentId}", AgentId);
                draft.Status = FirstPagesStatus.Failed;
                draft.UpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
            }
        }
        // The logo, when one was chosen, is on the website before the look step draws it. A refused file does not hold
        // the set-up back: the answers are saved, and the finish list offers the logo again.
        var refused = await StoreLogoAsync(logo);
        if (refused != null) TempData["Error"] = refused + " Your answers are saved; you can add your logo at the end.";
        return RedirectToAction(lookChosen ? nameof(Pages) : nameof(Look));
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
        // 811: only inside the set-up, as WebsiteController.DesignApply asks; the front door sends anyone else on.
        if (!await InSetupAsync(_db, AgentId)) return RedirectToAction(nameof(Index));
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
        // 811: a page the adviser changed by hand after its new wording was written is not swept up by "Use all": it
        // keeps what they wrote (Finish keeps it, as it keeps any page not decided) and they are told which and why.
        // Use this on the page itself still takes the new wording: there the warning was in front of them.
        var changed = draft == null
            ? new HashSet<int>()
            : (await FirstPagesController.ReviewAsync(_db, AgentId, draft)).Where(p => p.ChangedSince).Select(p => p.Proposed.PageId).ToHashSet();
        var left = new List<string>();
        foreach (var page in draft?.Proposal().Where(p => p.Decision.Length == 0).ToList() ?? new())
        {
            if (changed.Contains(page.PageId))
            {
                left.Add(page.Title);
                continue;
            }
            _db.ChangeTracker.Clear();
            await FirstPagesController.DecideAsync(_db, AgentId, page.PageId, FirstPagesProposedPage.Used);
        }
        // 811 (the second read): with a page left, the step is not ended for the adviser. Finish would mark that page
        // kept and its new wording would no longer be offered; they are shown it again and decide it themselves.
        if (left.Count > 0)
        {
            TempData["Warning"] = left.Count == 1
                ? $"Your other pages have their new wording. Your {left[0]} page was left as it is, because you changed it after its new wording was written. It is below: choose for it, or press Finish to keep it as it is."
                : $"Your other pages have their new wording. Your {string.Join(", ", left.Take(left.Count - 1))} and {left[^1]} pages were left as they are, because you changed them after their new wording was written. They are below: choose for each, or press Finish to keep them as they are.";
            return RedirectToAction(nameof(Pages));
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
    // 811: also "Go on without waiting" while the pages are still being written: the set-up is done, the draft is left
    // to its job, and the pages, when written, wait under My Website, Write my pages with AI.
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Finish() => FinishAsync();

    private async Task<IActionResult> FinishAsync()
    {
        _db.ChangeTracker.Clear();
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        // 811: Finish ends a set-up that is under way. It does not start one for an account that never began, and it
        // leaves a finished or hidden one as it is (a hidden card stays hidden).
        if (draft != null && draft.Answers().Setup is SetupSteps.Look or SetupSteps.Pages)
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
            Touch(draft);
            await _db.SaveChangesAsync();
        }
        return RedirectToAction(nameof(Done));
    }

    // "Your website is ready": the finished site and what can be done next, each with its own button.
    [HttpGet]
    public async Task<IActionResult> Done()
    {
        // 811 (the second read): the finish list is for a finished set-up. Anyone else (a typed address, a stale
        // form) goes to the front door, which knows where they are.
        var state = (await _db.FirstPagesDrafts.AsNoTracking().FirstOrDefaultAsync(d => d.AgentUserId == AgentId))?.Answers().Setup;
        if (state is not (SetupSteps.Done or SetupSteps.Closed)) return RedirectToAction(nameof(Index));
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
            OnDashboard = draft?.Answers().Setup == SetupSteps.Done,
            Todos = await TodosAsync(_db, AgentId),
            Extras = await ExtrasAsync(_db, AgentId),
            ExtrasKept = draft?.Answers().ExtrasKept == true
        });
    }

    // The logo from the finish list: stored at once, and the list is shown again with it ticked. 811: the same room
    // as step 1, so a file that is far too large is refused in a sentence and not by the server.
    [HttpPost, ValidateAntiForgeryToken]
    [RequestSizeLimit(60_000_000)]
    [RequestFormLimits(MultipartBodyLengthLimit = 60_000_000)]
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

    // "Hide this" on the Dashboard's Finish card. The card goes from the Dashboard for good. The list itself is not
    // removed: it is still at /portal/Setup/Done, which My Website links to while something on it is left (811), and
    // the list says so itself.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Hide()
    {
        var draft = await _db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == AgentId);
        if (draft != null && draft.Answers().Setup == SetupSteps.Done)
        {
            var answers = draft.Answers();
            answers.Setup = SetupSteps.Closed;
            draft.Set(answers);
            Touch(draft);
            await _db.SaveChangesAsync();
        }
        return Redirect("/portal/Dashboard");
    }

    private async Task<string> DesignNameAsync() =>
        await _db.AgentWebsites.AsNoTracking().Where(w => w.AgentUserId == AgentId).Select(w => w.Template!.Name).FirstOrDefaultAsync() ?? string.Empty;
}
