using System.Security.Claims;
using Hangfire;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class CampaignsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IEmailConsentService _consent;
    private readonly Hangfire.IBackgroundJobClient _jobs;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    // 683 (audit 2026-11-26, W05-21): enrollments shown on a page of a campaign's Details.
    public const int EnrollmentsAPage = 50;

    public CampaignsController(IPRODbContext db, IPackageEntitlementService entitlements, IEmailConsentService consent, Hangfire.IBackgroundJobClient jobs)
    {
        _db = db;
        _entitlements = entitlements;
        _consent = consent; _jobs = jobs;
    }

    public async Task<IActionResult> Index()
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        // 652 (634's third): the list shows two numbers per campaign. It used to load every step joined to every
        // enrollment for them (8 steps x 3,000 enrollments = 24,000 rows a campaign, and enrollments are never
        // deleted); now each is counted in the database.
        var campaigns = await _db.DripCampaigns
            .AsNoTracking()
            .Where(c => c.AgentUserId == AgentId)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();
        var campaignIds = campaigns.Select(c => c.Id).ToList();
        var businessType = await AdviserBusinessTypeAsync();
        return View(new CampaignIndexViewModel
        {
            Library = CampaignLibrary.For(businessType),
            Words = BusinessWords.For(businessType),
            DatesIncluded = (await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.LifeEventReminders)).IsIncluded,
            ClientPortalIncluded = (await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal)).IsIncluded,
            Groups = await LoadGroupsAsync(),
            Campaigns = campaigns,
            StepCounts = await _db.DripCampaignSteps
                .Where(s => campaignIds.Contains(s.DripCampaignId))
                .GroupBy(s => s.DripCampaignId)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count),
            ActiveEnrollmentCounts = await _db.DripCampaignEnrollments
                .Where(e => campaignIds.Contains(e.DripCampaignId) && e.Status == DripCampaignEnrollmentStatus.Active)
                .GroupBy(e => e.DripCampaignId)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count)
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(string name, string? description)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        if (string.IsNullOrWhiteSpace(name))
        {
            TempData["Error"] = "Campaign name is required.";
            return RedirectToAction(nameof(Index));
        }

        var campaign = new DripCampaign
        {
            AgentUserId = AgentId,
            Name = name.Trim(),
            Description = description?.Trim() ?? string.Empty,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        _db.DripCampaigns.Add(campaign);
        await _db.SaveChangesAsync();
        TempData["Success"] = "Campaign created. Add the email steps next.";
        return RedirectToAction(nameof(Details), new { id = campaign.Id });
    }

    // 764 (decision 76): a ready-made series becomes a campaign of the adviser's own. It arrives switched OFF, so
    // taking one sends nothing; the adviser reads it, changes what they like and activates it. The copy is
    // theirs: CampaignLibrary is not read again for it. Only a series offered to their own profession can be taken.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> StartFromLibrary(string key)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var series = CampaignLibrary.For(await AdviserBusinessTypeAsync())
            .FirstOrDefault(s => string.Equals(s.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (series == null)
        {
            TempData["Error"] = "That ready-made series was not found.";
            return RedirectToAction(nameof(Index));
        }

        var campaign = new DripCampaign
        {
            AgentUserId = AgentId,
            Name = series.Name,
            Description = series.Description,
            IsActive = false,
            CreatedAt = DateTime.UtcNow,
            LibraryKey = series.Key,
            AutoStartEventType = series.StartsFrom,
            AutoStartDaysBefore = series.StartsFrom == null ? 0 : Math.Clamp(series.DaysBefore, 0, DripCampaign.MaxAutoStartDaysBefore),
            AutoStartOn = false
        };
        // An email that asks for papers is copied in the wording for this adviser's package: the client portal
        // where they have it, the office where they do not. Never ordinary email.
        var clientPortal = (await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal)).IsIncluded;
        // 797: a series whose emails promise a document request arrives with the list that fits it filled in, and
        // the switch off: the adviser reads the list before anything is sent.
        if (clientPortal && DocumentListForSeries(series.Key) is { } fitting)
        {
            campaign.DocumentRequestTitle = fitting.Name;
            campaign.DocumentRequestItems = string.Join("\n", fitting.Items);
        }
        var order = 0;
        foreach (var step in series.Steps)
        {
            order += 10;
            campaign.Steps.Add(new DripCampaignStep
            {
                Subject = step.Subject,
                HtmlBody = HtmlContentSanitizer.Sanitize(step.HtmlFor(clientPortal)),
                DelayDays = Math.Max(0, step.DelayDays),
                SortOrder = order
            });
        }

        _db.DripCampaigns.Add(campaign);
        await _db.SaveChangesAsync();
        TempData["Success"] = "The series is now one of your campaigns, switched off. Read each email, change what you like, then press Activate.";
        return RedirectToAction(nameof(Details), new { id = campaign.Id });
    }

    // 797: the list a ready-made series asks for, by the series' key.
    internal static DocumentRequestLists.ReadyList? DocumentListForSeries(string? seriesKey) => seriesKey switch
    {
        "tax-season-documents" => DocumentRequestLists.All.FirstOrDefault(l => l.Key == "personal-tax"),
        "year-end-incorporated" => DocumentRequestLists.All.FirstOrDefault(l => l.Key == "corporate-year-end"),
        _ => null
    };

    // 797 (the owner, 2026-12-24): the campaign's own document request: its name, its list and the switch. With
    // "fill" the chosen ready-made or saved list is copied in and nothing else changes. CampaignDocumentRequests
    // does the sending, a few minutes after a client is added; only clients added after the switch went on.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetDocumentRequest(int id, string? title, string? itemsText, bool on = false, string? list = null, bool fill = false)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var portal = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal);
        if (!portal.IsIncluded)
        {
            TempData["Error"] = portal.UpgradeMessage;
            return RedirectToAction(nameof(Details), new { id });
        }

        if (fill)
        {
            var key = list?.Trim() ?? string.Empty;
            string? name = null, text = null;
            if (key.StartsWith("ready:", StringComparison.Ordinal)
                && DocumentRequestLists.For(await AdviserBusinessTypeAsync()).FirstOrDefault(l => l.Key == key[6..]) is { } ready)
            {
                name = ready.Name;
                text = string.Join("\n", ready.Items);
            }
            else if (key.StartsWith("own:", StringComparison.Ordinal) && int.TryParse(key[4..], out var ownId)
                && await _db.DocumentRequestTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == ownId && t.AgentUserId == AgentId) is { } saved)
            {
                name = saved.Name;
                text = saved.ItemsText;
            }
            if (name == null)
            {
                TempData["Error"] = "Choose a list first.";
                return RedirectToAction(nameof(Details), new { id });
            }
            campaign.DocumentRequestTitle = name.Length <= ClientDocumentRequest.MaxTitle ? name : name[..ClientDocumentRequest.MaxTitle].TrimEnd();
            campaign.DocumentRequestItems = text;
            await _db.SaveChangesAsync();
            TempData["Success"] = "The list is filled in. Change any line, then save.";
            return RedirectToAction(nameof(Details), new { id });
        }

        var name2 = title?.Trim() ?? string.Empty;
        var items = DocumentRequestLists.ParseItems((itemsText ?? string.Empty).Replace("\r\n", "\n"));
        string? problem = null;
        if (name2.Length > ClientDocumentRequest.MaxTitle) problem = $"The name can be at most {ClientDocumentRequest.MaxTitle} characters.";
        else if (items.Count > ClientDocumentRequest.MaxItems) problem = $"A request can list at most {ClientDocumentRequest.MaxItems} documents.";
        else if (on && name2.Length == 0) problem = "Give the request a name, for example \"Personal tax return\", before switching it on.";
        else if (on && items.Count == 0) problem = "List at least one document before switching it on.";
        if (problem != null)
        {
            TempData["Error"] = problem;
            return RedirectToAction(nameof(Details), new { id });
        }

        campaign.DocumentRequestTitle = name2;
        campaign.DocumentRequestItems = items.Count == 0 ? null : string.Join("\n", items);
        // Only clients added from now on: the moment the switch goes on is kept, and kept again each time it does.
        if (on && !campaign.DocumentRequestOn) campaign.DocumentRequestOnSince = DateTime.UtcNow;
        campaign.DocumentRequestOn = on;
        await _db.SaveChangesAsync();

        TempData["Success"] = !on
            ? "Saved. This campaign sends no document request by itself."
            : campaign.IsActive
                ? "Saved. Each client added to this campaign from now on is sent this document request a few minutes later."
                : "Saved. The campaign is still paused: press Activate, and each client added from then on is sent this document request.";
        return RedirectToAction(nameof(Details), new { id });
    }
    // 784 (decision 76): the adviser's switch for a campaign that starts by itself from a client's date: which kind
    // of date, how many days before it, and on or off. CampaignAutoStartJob does the adding, each morning.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetAutoStart(int id, int? eventType, int daysBefore, bool on = false)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var dates = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.LifeEventReminders);
        if (!dates.IsIncluded)
        {
            TempData["Error"] = dates.UpgradeMessage;
            return RedirectToAction(nameof(Details), new { id });
        }

        ClientLifeEventType? kind = eventType switch
        {
            (int)ClientLifeEventType.PolicyRenewal => ClientLifeEventType.PolicyRenewal,
            (int)ClientLifeEventType.Anniversary => ClientLifeEventType.Anniversary,
            _ => null
        };
        campaign.AutoStartEventType = kind;
        campaign.AutoStartDaysBefore = kind == null ? 0 : Math.Clamp(daysBefore, 0, DripCampaign.MaxAutoStartDaysBefore);
        campaign.AutoStartOn = kind != null && on;
        await _db.SaveChangesAsync();

        TempData["Success"] = campaign.AutoStartOn
            ? (campaign.IsActive
                ? "Saved. This campaign now starts by itself from your clients' dates."
                : "Saved. The campaign is still paused: press Activate and it will start by itself from your clients' dates.")
            : "Saved. This campaign starts only for the clients you add.";
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task<string?> AdviserBusinessTypeAsync() =>
        await _db.AgentUsers.AsNoTracking().Where(a => a.Id == AgentId).Select(a => a.BusinessType).FirstOrDefaultAsync();

    // 784: who a campaign with a start date will add in the coming weeks, for the campaign's page.
    public const int ComingStartsDays = 60;
    public const int ComingStartsShown = 8;

    private async Task FillComingStartsAsync(CampaignDetailsViewModel model)
    {
        var campaign = model.Campaign;
        if (campaign.AutoStartEventType is not { } kind || !model.DatesIncluded) return;
        var today = DateTime.UtcNow.Date;
        var dates = await _db.ClientLifeEvents.AsNoTracking()
            .Where(e => e.IsActive && e.EventType == kind && e.Client != null && e.Client.AgentUserId == AgentId && e.Client.Email != null && e.Client.Email != "")
            .Select(e => new { e.ClientId, e.Client.FirstName, e.Client.LastName, e.EventDate, RepeatsYearly = !e.ComesOnce })
            .ToListAsync();
        var coming = new List<CampaignComingStart>();
        foreach (var date in dates)
        {
            if (ClientLifeEvent.ComingOccurrence(date.EventDate, date.RepeatsYearly, today) is not { } occurrence) continue;
            var startDay = occurrence.AddDays(-campaign.AutoStartDaysBefore);
            if (startDay < today && !IPRO.Scheduler.CampaignAutoStartJob.StartsNow(occurrence, campaign.AutoStartDaysBefore, today)) model.TooCloseCount++;
            else if (startDay <= today.AddDays(ComingStartsDays))
                coming.Add(new CampaignComingStart(date.ClientId, $"{date.FirstName} {date.LastName}".Trim(), startDay, occurrence));
        }
        model.ComingStartCount = coming.Count;
        model.ComingStarts = coming.OrderBy(c => c.StartDay).ThenBy(c => c.ClientName).Take(ComingStartsShown).ToList();
    }

    public async Task<IActionResult> Details(int id, int enrollmentPage = 1)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var steps = await _db.DripCampaignSteps
            .Where(s => s.DripCampaignId == id)
            .OrderBy(s => s.SortOrder)
            .ToListAsync();

        // 652: counted in the database, per step (every send of every step used to be loaded into memory, 3,000
        // more rows with each step sent to a 3,000-client book). Same four numbers as before.
        var stepIds = steps.Select(s => s.Id).ToList();
        var stepPerformance = await _db.DripCampaignStepSends
            .AsNoTracking()
            .Where(s => stepIds.Contains(s.DripCampaignStepId))
            .GroupBy(s => s.DripCampaignStepId)
            .Select(g => new
            {
                StepId = g.Key,
                Sent = g.Count(s => s.SentAt != null || s.DeliveredAt != null || s.OpenedAt != null || s.ClickedAt != null),
                Delivered = g.Count(s => s.DeliveredAt != null),
                Opened = g.Count(s => s.OpenedAt != null),
                Clicked = g.Count(s => s.ClickedAt != null)
            })
            .ToDictionaryAsync(p => p.StepId, p => new CampaignStepPerformance
            {
                Sent = p.Sent,
                Delivered = p.Delivered,
                Opened = p.Opened,
                Clicked = p.Clicked
            });

        // 683 (audit 2026-11-26, W05-21): only the 50 newest enrollments were listed, and the Stop button is on the
        // list, so a client enrolled with a large group could not be taken out of the series alone. The list now
        // pages, 50 at a time, with the active enrollments (the ones Stop applies to) first.
        var enrollmentCount = await _db.DripCampaignEnrollments
            .CountAsync(e => e.DripCampaignId == id && e.AgentUserId == AgentId);
        var enrollmentPages = Math.Max(1, (enrollmentCount + EnrollmentsAPage - 1) / EnrollmentsAPage);
        enrollmentPage = Math.Clamp(enrollmentPage, 1, enrollmentPages);
        ViewBag.EnrollmentPage = enrollmentPage;
        ViewBag.EnrollmentPages = enrollmentPages;
        ViewBag.EnrollmentCount = enrollmentCount;

        var datesAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.LifeEventReminders);
        // 797: the campaign's own document request: the lists to start from, how many went, and who got none and why.
        var portalAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal);
        var documentLists = new List<CampaignDocumentList>();
        var documentSkips = new List<CampaignDocumentSkip>();
        var documentRequestsMade = 0;
        if (portalAccess.IsIncluded)
        {
            documentLists.AddRange(DocumentRequestLists.For(await AdviserBusinessTypeAsync()).Select(l => new CampaignDocumentList("ready:" + l.Key, l.Name)));
            documentLists.AddRange((await _db.DocumentRequestTemplates.AsNoTracking().Where(t => t.AgentUserId == AgentId).OrderBy(t => t.Name)
                .Select(t => new { t.Id, t.Name }).ToListAsync()).Select(t => new CampaignDocumentList("own:" + t.Id, t.Name + " (your list)")));
            documentRequestsMade = await _db.DripCampaignEnrollments.CountAsync(e => e.DripCampaignId == id && e.AgentUserId == AgentId
                && e.DocumentRequestId != null && e.DocumentRequestNote == "");
            documentSkips = (await _db.DripCampaignEnrollments.AsNoTracking()
                .Where(e => e.DripCampaignId == id && e.AgentUserId == AgentId && e.DocumentRequestNote != "")
                .OrderByDescending(e => e.DocumentRequestCheckedAt).Take(5)
                .Select(e => new { e.ClientId, e.Client.FirstName, e.Client.LastName, e.DocumentRequestNote }).ToListAsync())
                .Select(e => new CampaignDocumentSkip(e.ClientId, $"{e.FirstName} {e.LastName}".Trim(), e.DocumentRequestNote)).ToList();
        }
        var model = new CampaignDetailsViewModel
        {
            ClientPortalIncluded = portalAccess.IsIncluded,
            ClientPortalUpgradeMessage = portalAccess.IsIncluded ? string.Empty : portalAccess.UpgradeMessage,
            DocumentLists = documentLists,
            DocumentRequestsMade = documentRequestsMade,
            DocumentRequestSkips = documentSkips,
            Words = BusinessWords.For(await AdviserBusinessTypeAsync()),
            DatesIncluded = datesAccess.IsIncluded,
            DatesUpgradeMessage = datesAccess.IsIncluded ? string.Empty : datesAccess.UpgradeMessage,
            Campaign = campaign,
            Steps = steps,
            StepPerformance = stepPerformance,
            FailedEnrollmentCount = await _db.DripCampaignEnrollments
                .CountAsync(e => e.DripCampaignId == id && e.AgentUserId == AgentId &&
                                 e.Status == DripCampaignEnrollmentStatus.Failed),
            Enrollments = await _db.DripCampaignEnrollments
                .Include(e => e.Client)
                .Include(e => e.ClientCategory)
                .Where(e => e.DripCampaignId == id && e.AgentUserId == AgentId)
                .OrderBy(e => e.Status == DripCampaignEnrollmentStatus.Active ? 0 : 1)
                .ThenByDescending(e => e.StartedAt)
                .ThenByDescending(e => e.Id)
                .Skip((enrollmentPage - 1) * EnrollmentsAPage)
                .Take(EnrollmentsAPage)
                .ToListAsync(),
            Groups = await LoadGroupsAsync(),
            // 652: no longer the whole book in a dropdown; the page asks ClientOptions as the adviser types.
            Newsletters = await _db.NewsLetters
                .Where(n => n.AgentUserId == AgentId)
                .OrderByDescending(n => n.CreatedAt)
                .ToListAsync(),
            Forms = await _db.WebsiteForms
                .Where(f => f.AgentUserId == AgentId && f.IsActive)
                .OrderByDescending(f => f.UpdatedAt)
                .ToListAsync(),
            Articles = await _db.Articles
                .Where(a => a.AgentUserId == AgentId)
                .OrderByDescending(a => a.UpdatedAt)
                .ToListAsync()
        };
        await FillComingStartsAsync(model);
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddStep(int id, string subject, string htmlBody, int delayDays)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(htmlBody))
        {
            TempData["Error"] = "Step subject and body are required.";
            return RedirectToAction(nameof(Details), new { id });
        }

        var nextOrder = await _db.DripCampaignSteps
            .Where(s => s.DripCampaignId == id)
            .Select(s => (int?)s.SortOrder)
            .MaxAsync() ?? 0;

        _db.DripCampaignSteps.Add(new DripCampaignStep
        {
            DripCampaignId = id,
            Subject = subject.Trim(),
            HtmlBody = HtmlContentSanitizer.Sanitize(htmlBody.Trim()),
            DelayDays = Math.Max(0, delayDays),
            SortOrder = nextOrder + 10
        });
        await _db.SaveChangesAsync();
        TempData["Success"] = "Campaign step added.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddStepFromNewsletter(int id, int newsletterId, int delayDays)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var newsletter = await _db.NewsLetters.FirstOrDefaultAsync(n => n.Id == newsletterId && n.AgentUserId == AgentId);
        if (newsletter == null) return NotFound();

        var body = !string.IsNullOrWhiteSpace(newsletter.HtmlBody)
            ? newsletter.HtmlBody
            : ConvertPlainTextToHtml(newsletter.TextBody);

        if (string.IsNullOrWhiteSpace(newsletter.Subject) || string.IsNullOrWhiteSpace(body))
        {
            TempData["Error"] = "That newsletter does not have enough content to use as a campaign step.";
            return RedirectToAction(nameof(Details), new { id });
        }

        var nextOrder = await _db.DripCampaignSteps
            .Where(s => s.DripCampaignId == id)
            .Select(s => (int?)s.SortOrder)
            .MaxAsync() ?? 0;

        _db.DripCampaignSteps.Add(new DripCampaignStep
        {
            DripCampaignId = id,
            Subject = newsletter.Subject.Trim(),
            HtmlBody = HtmlContentSanitizer.Sanitize(body.Trim()),
            DelayDays = Math.Max(0, delayDays),
            SortOrder = nextOrder + 10
        });

        await _db.SaveChangesAsync();
        TempData["Success"] = $"Newsletter \"{newsletter.Subject}\" added as a campaign step.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddStepFromArticle(int id, int articleId, int delayDays)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var article = await _db.Articles.FirstOrDefaultAsync(a => a.Id == articleId && a.AgentUserId == AgentId);
        if (article == null) return NotFound();

        if (string.IsNullOrWhiteSpace(article.Title) || string.IsNullOrWhiteSpace(article.Content))
        {
            TempData["Error"] = "That article does not have enough content to use as a campaign step.";
            return RedirectToAction(nameof(Details), new { id });
        }

        var nextOrder = await _db.DripCampaignSteps
            .Where(s => s.DripCampaignId == id)
            .Select(s => (int?)s.SortOrder)
            .MaxAsync() ?? 0;

        _db.DripCampaignSteps.Add(new DripCampaignStep
        {
            DripCampaignId = id,
            Subject = article.Title.Trim(),
            HtmlBody = HtmlContentSanitizer.Sanitize(article.Content.Trim()),
            DelayDays = Math.Max(0, delayDays),
            SortOrder = nextOrder + 10
        });

        await _db.SaveChangesAsync();
        TempData["Success"] = $"Article \"{article.Title}\" added as a campaign step.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ReplaceStepWithArticle(int id, int stepId, int articleId, int delayDays)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var step = await _db.DripCampaignSteps.FirstOrDefaultAsync(s => s.Id == stepId && s.DripCampaignId == id);
        var article = await _db.Articles.FirstOrDefaultAsync(a => a.Id == articleId && a.AgentUserId == AgentId);
        if (step == null || article == null) return NotFound();

        if (string.IsNullOrWhiteSpace(article.Title) || string.IsNullOrWhiteSpace(article.Content))
        {
            TempData["Error"] = "That article does not have enough content to use as a campaign step.";
            return RedirectToAction(nameof(Details), new { id });
        }

        step.Subject = article.Title.Trim();
        step.HtmlBody = HtmlContentSanitizer.Sanitize(article.Content.Trim());
        step.DelayDays = Math.Max(0, delayDays);
        await _db.SaveChangesAsync();

        TempData["Success"] = "Campaign step replaced with article content.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddStepFromForm(int id, int formId, int delayDays)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var form = await _db.WebsiteForms.FirstOrDefaultAsync(f => f.Id == formId && f.AgentUserId == AgentId && f.IsActive);
        if (form == null) return NotFound();

        var website = await _db.AgentWebsites.Include(w => w.AgentUser).FirstOrDefaultAsync(w => w.AgentUserId == AgentId);
        // 683 (W05-07): the custom domain only while it is proven theirs, bound and has its certificate; a domain
        // still waiting for DNS, mistyped or dropped since was frozen into the step's button, and every client's
        // click opened a dead page (or someone else's site). Otherwise the free address, which always serves.
        var domain = website == null ? null : (await AgentSiteAddress.ServingHostAsync(_db, AgentId, website.AgentUser.DomainName)).ToLowerInvariant();
        if (website == null || string.IsNullOrWhiteSpace(domain))
        {
            TempData["Error"] = "Set up your website domain before sending a form in a campaign.";
            return RedirectToAction(nameof(Details), new { id });
        }

        var formUrl = $"https://{domain}/PublicWebsite/Form/{form.Id}";
        var intro = string.IsNullOrWhiteSpace(form.Description) ? "Please take a moment to fill out this form." : form.Description;

        static string DescribeField(PublicFormField f)
        {
            var label = (f.Label ?? string.Empty).Trim();
            var suffix = f.IsRequired ? " (required)" : "";
            var supportsOptions = f.FieldType == WebsiteFormFieldTypes.CheckboxGroup || f.FieldType == WebsiteFormFieldTypes.Dropdown;
            return supportsOptions && f.Options.Count > 0
                ? $"{label}{suffix} — choose from: {string.Join(", ", f.Options)}"
                : $"{label}{suffix}";
        }

        var formData = await IPRO.Web.Infrastructure.PublicFormBuilder.BuildForFormAsync(_db, form.Id, AgentId);
        var fieldDescriptions = (formData?.Fields ?? new List<PublicFormField>())
            .Where(f => f.FieldType != WebsiteFormFieldTypes.Section && !string.IsNullOrWhiteSpace(f.Label))
            .Select(DescribeField)
            .ToList();
        var fieldListHtml = fieldDescriptions.Count == 0
            ? ""
            : "<ul style=\"margin:0 0 20px;padding-left:20px;color:#334155;font:400 14px/1.6 Arial,sans-serif;\">"
              + string.Join("", fieldDescriptions.Select(d => $"<li>{System.Net.WebUtility.HtmlEncode(d)}</li>"))
              + "</ul>";

        var htmlBody = $"""
            <div style="border:1px solid #e2e8f0;border-radius:10px;padding:24px;max-width:520px;font-family:Arial,sans-serif;">
              <h2 style="margin:0 0 8px;font-size:20px;color:#0f172a;">{System.Net.WebUtility.HtmlEncode(form.Title)}</h2>
              <p style="margin:0 0 16px;color:#475569;font-size:15px;line-height:1.5;">{System.Net.WebUtility.HtmlEncode(intro)}</p>
              {fieldListHtml}
              <a href="{formUrl}" style="display:inline-block;padding:12px 28px;background:#1457d9;color:#fff;text-decoration:none;border-radius:6px;font-weight:700;font-size:15px;">{System.Net.WebUtility.HtmlEncode(form.SubmitButtonText)}</a>
              <p style="margin:16px 0 0;color:#94a3b8;font-size:12px;">Takes less than a minute.</p>
            </div>
            """;

        var nextOrder = await _db.DripCampaignSteps
            .Where(s => s.DripCampaignId == id)
            .Select(s => (int?)s.SortOrder)
            .MaxAsync() ?? 0;

        _db.DripCampaignSteps.Add(new DripCampaignStep
        {
            DripCampaignId = id,
            Subject = form.Title.Trim(),
            HtmlBody = HtmlContentSanitizer.Sanitize(htmlBody),
            DelayDays = Math.Max(0, delayDays),
            SortOrder = nextOrder + 10
        });

        await _db.SaveChangesAsync();
        TempData["Success"] = $"Form \"{form.Title}\" added as a campaign step.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteStep(int id, int stepId)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var step = await _db.DripCampaignSteps.FirstOrDefaultAsync(s => s.Id == stepId && s.DripCampaignId == id);
        if (step != null)
        {
            // 683 (audit 2026-11-26, W05-06). A client's place in a series is a number: "the next step is the Nth in
            // order" (DripCampaignEnrollment.NextStepIndex). Taking a step out moved every later step up one, and
            // nobody's number moved with it: with A, B, C and clients waiting for B, deleting A sent them C on B's
            // date and they never got B. Everyone whose next step came after the deleted one now moves up with it,
            // in the same transaction as the delete. Someone waiting for the deleted step itself gets the one after
            // it; if it was the last, the job ends their series as complete.
            await using var change = await _db.Database.BeginTransactionAsync();
            var position = await _db.DripCampaignSteps.CountAsync(s => s.DripCampaignId == id && s.SortOrder < step.SortOrder);
            _db.DripCampaignSteps.Remove(step);
            await _db.SaveChangesAsync();
            var kept = await _db.DripCampaignEnrollments
                .Where(e => e.DripCampaignId == id && e.NextStepIndex > position
                            && (e.Status == DripCampaignEnrollmentStatus.Active || e.Status == DripCampaignEnrollmentStatus.Failed))
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.NextStepIndex, e => e.NextStepIndex - 1));
            await change.CommitAsync();
            TempData["Success"] = kept == 0
                ? "Campaign step removed."
                : $"Campaign step removed. {kept} client{(kept == 1 ? "" : "s")} part-way through this series keep{(kept == 1 ? "s" : "")} their place: the next email is the one they were waiting for.";
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ReplaceStepWithNewsletter(int id, int stepId, int newsletterId, int delayDays)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var step = await _db.DripCampaignSteps.FirstOrDefaultAsync(s => s.Id == stepId && s.DripCampaignId == id);
        var newsletter = await _db.NewsLetters.FirstOrDefaultAsync(n => n.Id == newsletterId && n.AgentUserId == AgentId);
        if (step == null || newsletter == null) return NotFound();

        var body = !string.IsNullOrWhiteSpace(newsletter.HtmlBody)
            ? newsletter.HtmlBody
            : ConvertPlainTextToHtml(newsletter.TextBody);

        if (string.IsNullOrWhiteSpace(newsletter.Subject) || string.IsNullOrWhiteSpace(body))
        {
            TempData["Error"] = "That newsletter does not have enough content to use as a campaign step.";
            return RedirectToAction(nameof(Details), new { id });
        }

        step.Subject = newsletter.Subject.Trim();
        step.HtmlBody = HtmlContentSanitizer.Sanitize(body.Trim());
        step.DelayDays = Math.Max(0, delayDays);
        await _db.SaveChangesAsync();

        TempData["Success"] = "Campaign step replaced with newsletter content.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateStep(int id, int stepId, string subject, string htmlBody, int delayDays)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var step = await _db.DripCampaignSteps.FirstOrDefaultAsync(s => s.Id == stepId && s.DripCampaignId == id);
        if (step == null) return NotFound();

        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(htmlBody))
        {
            TempData["Error"] = "Step subject and body are required.";
            return RedirectToAction(nameof(Details), new { id });
        }

        step.Subject = subject.Trim();
        step.HtmlBody = HtmlContentSanitizer.Sanitize(htmlBody.Trim());
        step.DelayDays = Math.Max(0, delayDays);
        await _db.SaveChangesAsync();

        TempData["Success"] = "Campaign step updated.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // TempData keys of the notice the campaign's page shows after Enroll Group left non-subscribers out (683, W05-08).
    public const string LeftOutNoticeKey = "EnrollLeftOut";
    public const string LeftOutGroupKey = "EnrollLeftOutGroupId";

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> EnrollGroup(int id, int clientCategoryId, bool includeNotSubscribed = false)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var clients = await _db.Clients
            .Include(c => c.Categories)
            .Where(c => c.AgentUserId == AgentId &&
                        !string.IsNullOrWhiteSpace(c.Email) &&
                        c.Categories.Any(cat => cat.Id == clientCategoryId))
            .ToListAsync();

        // 683 (audit 2026-11-26, W05-08): a group enrolment reached every member who had not opted out of all
        // email, including contacts who never subscribed to the adviser's mailings (a website lead who did not
        // tick the newsletter box). The owner's rule (2026-12-01): the group action enrols the subscribers,
        // says how many others it left out, and offers one way to enrol those too (this action again, with
        // includeNotSubscribed). Someone who opted out is never enrolled either way: EnrollClientsAsync asks
        // IsSuppressed, as before, and says how many. Enrolling one client by name (EnrollClient) is unchanged.
        var reachable = clients.Count(c => !GroupSendAudience.HasOptedOut(c));
        var notSubscribed = includeNotSubscribed ? new List<Client>() : clients.Where(GroupSendAudience.IsNotSubscribed).ToList();
        if (notSubscribed.Count > 0) clients = clients.Except(notSubscribed).ToList();

        var enrolled = await EnrollClientsAsync(campaign, clients, clientCategoryId);

        // Left out now: the non-subscribers who are not already running in this campaign (enrolled by name
        // earlier, say), so the number is the number "Enroll them too" would add.
        var leftOut = 0;
        if (notSubscribed.Count > 0 && !TempData.ContainsKey("Error"))
        {
            var notSubscribedIds = notSubscribed.Select(c => c.Id).ToList();
            var alreadyRunning = await _db.DripCampaignEnrollments
                .Where(e => e.DripCampaignId == campaign.Id && e.AgentUserId == AgentId &&
                            e.Status == DripCampaignEnrollmentStatus.Active &&
                            notSubscribedIds.Contains(e.ClientId))
                .Select(e => e.ClientId)
                .Distinct()
                .CountAsync();
            leftOut = notSubscribedIds.Count - alreadyRunning;
        }

        if (!TempData.ContainsKey("Error"))
        {
            if (enrolled > 0)
                TempData["Success"] = $"{enrolled} client{(enrolled == 1 ? "" : "s")} enrolled in {campaign.Name}.";
            else if (!TempData.ContainsKey("Warning"))
                TempData["Warning"] = leftOut > 0
                    ? "No new clients were enrolled."
                    : "No new clients were enrolled. They may already be active in this campaign.";
            if (leftOut > 0)
            {
                TempData[LeftOutNoticeKey] = GroupSendAudience.NotSubscribedSentence(leftOut, reachable) + ", so they were not enrolled.";
                TempData[LeftOutGroupKey] = clientCategoryId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> EnrollClient(int id, int clientId)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == clientId && c.AgentUserId == AgentId && !string.IsNullOrWhiteSpace(c.Email));
        var enrolled = client == null ? 0 : await EnrollClientsAsync(campaign, new[] { client }, null);
        if (enrolled > 0)
            TempData["Success"] = "Client enrolled in campaign.";
        else if (!TempData.ContainsKey("Warning") && !TempData.ContainsKey("Error"))
            TempData["Warning"] = "That client is already active in this campaign or has no email address.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // 652: the "Individual client" box on a campaign's page asks here as the adviser types (two letters or more):
    // at most 20 of their own clients with an email address whose name or email contains the words, by last
    // name. It used to be a dropdown of the whole book.
    [HttpGet]
    public async Task<IActionResult> ClientOptions(int id, string? q)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;
        if (!await _db.DripCampaigns.AnyAsync(c => c.Id == id && c.AgentUserId == AgentId)) return NotFound();

        var words = (q ?? string.Empty).Trim();
        if (words.Length < 2) return Json(Array.Empty<object>());
        if (words.Length > 100) words = words[..100];

        var found = await _db.Clients
            .AsNoTracking()
            .Where(c => c.AgentUserId == AgentId && c.Email != null && c.Email != ""
                && (c.FirstName.Contains(words) || c.LastName.Contains(words) || c.Email.Contains(words)
                    || (c.FirstName + " " + c.LastName).Contains(words)))
            .OrderBy(c => c.LastName)
            .ThenBy(c => c.FirstName)
            .Take(20)
            .Select(c => new { c.Id, c.FirstName, c.LastName, c.Email })
            .ToListAsync();
        return Json(found.Select(c => new { id = c.Id, label = $"{$"{c.LastName}, {c.FirstName}".Trim(' ', ',')} - {c.Email}" }));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelEnrollment(int id, int enrollmentId)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var enrollment = await _db.DripCampaignEnrollments
            .FirstOrDefaultAsync(e => e.Id == enrollmentId && e.DripCampaignId == id && e.AgentUserId == AgentId);
        if (enrollment != null)
        {
            enrollment.Status = DripCampaignEnrollmentStatus.Cancelled;
            enrollment.CancelledAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            TempData["Success"] = "Client removed from campaign.";
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResumeFailedEnrollments(int id)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        // H7: the resume path that never existed -- Active was only ever assigned at enrollment
        // creation, so once a row went Failed (a rotated API key, or the transient cap running
        // out during a longer outage) the only recovery was re-enrolling the client, which
        // re-sends every step they already received. Resuming instead reuses the row:
        // NextStepIndex is deliberately NOT touched -- a failed send never advanced it (JOBS-7),
        // so it still points at the exact step that never went out, and the campaign picks up
        // where it stopped with no replays.
        //
        // Resuming a client who unsubscribed in the meantime is safe: the job's consent sweep
        // runs before any send and cancels suppressed enrollments, and the dispatcher re-checks
        // suppression per send. A genuinely-bad recipient (SendGrid 400) re-fails on its first
        // attempt without mailing anyone. Cancelled and Completed rows are not touched --
        // Cancelled is a person's decision, not a failure.
        // 683 (D03-08): one RUNNING enrolment per client. A client whose enrolment failed can be enrolled again
        // (that makes a second row), and Resume then made the failed row run too: two rows, every remaining step
        // sent twice. A failed row is resumed only when its client has no running one; the rest are counted and
        // said. Under the campaign's lock, like enrolling, so the two cannot cross.
        await using var resumeLock = await _db.Database.BeginTransactionAsync();
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `DripCampaigns` WHERE `Id` = {id} FOR UPDATE");
        var failed = await _db.DripCampaignEnrollments
            .Where(e => e.DripCampaignId == id && e.AgentUserId == AgentId &&
                        e.Status == DripCampaignEnrollmentStatus.Failed)
            .OrderBy(e => e.Id)
            .ToListAsync();
        var failedClientIds = failed.Select(e => e.ClientId).Distinct().ToList();
        var running = (await _db.DripCampaignEnrollments
                .Where(e => e.DripCampaignId == id && e.Status == DripCampaignEnrollmentStatus.Active && failedClientIds.Contains(e.ClientId))
                .Select(e => e.ClientId)
                .ToListAsync())
            .ToHashSet();
        var resumed = 0;
        foreach (var enrollment in failed)
        {
            if (!running.Add(enrollment.ClientId)) continue;   // already running, or this client's earlier failed row was just resumed
            resumed++;
            enrollment.Status = DripCampaignEnrollmentStatus.Active;
            enrollment.SendAttempts = 0;
            enrollment.NextSendAt = DateTime.UtcNow;
            enrollment.ClaimedAt = null;      // a stopped enrollment gets a fresh claim slate
            enrollment.ClaimAttempts = 0;
        }
        await _db.SaveChangesAsync();
        await resumeLock.CommitAsync();

        var notResumed = failed.Count - resumed;
        var already = notResumed == 0 ? string.Empty
            : $" {notResumed} not resumed: the client is already enrolled in this campaign again.";
        TempData["Success"] = failed.Count == 0
            ? "No failed enrollments to resume."
            : $"{resumed} enrollment(s) resumed. Sends restart from the step that never went out; already-delivered steps are not repeated.{already}";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(int id)
    {
        var gate = await RequireCampaignAccessAsync();
        if (gate != null) return gate;

        var campaign = await _db.DripCampaigns.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (campaign == null) return NotFound();

        campaign.IsActive = !campaign.IsActive;
        await _db.SaveChangesAsync();
        TempData["Success"] = campaign.IsActive ? "Campaign activated." : "Campaign paused.";
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task<int> EnrollClientsAsync(DripCampaign campaign, IEnumerable<Client> clients, int? categoryId)
    {
        var firstStep = await _db.DripCampaignSteps
            .Where(s => s.DripCampaignId == campaign.Id)
            .OrderBy(s => s.SortOrder)
            .FirstOrDefaultAsync();
        if (firstStep == null)
        {
            TempData["Error"] = "Add at least one campaign step before enrolling clients.";
            return 0;
        }

        // JOBS-1: enrolling an opted-out client used to succeed -- the job would cancel it at the
        // first due send, so no mail went, but the screen showed a running campaign for someone who
        // asked to be left alone, and the agent was never told. Same decision point as everywhere
        // else (INVARIANTS rule 7): IsSuppressed, never a re-implemented test.
        var eligible = clients.Where(c => !_consent.IsSuppressed(c, EmailChannel.DripCampaign)).ToList();
        var skippedAsUnsubscribed = clients.Count() - eligible.Count;
        if (skippedAsUnsubscribed > 0)
        {
            TempData["Warning"] =
                $"{skippedAsUnsubscribed} client{(skippedAsUnsubscribed == 1 ? " was" : "s were")} not enrolled because they have unsubscribed from email.";
        }
        clients = eligible;

        // 683 (D03-08): "who is already enrolled" was read, and the new rows written, with nothing between the two
        // to stop a second request doing the same: a double click on Enroll, or the same group enrolled from two
        // tabs, gave a client two running enrolments, and every step was then sent to them twice (sends are told
        // apart per enrolment). The campaign's own row is locked first, so enrolments into one campaign go one
        // after another and the second one sees the first one's rows.
        await using var enrollLock = await _db.Database.BeginTransactionAsync();
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `DripCampaigns` WHERE `Id` = {campaign.Id} FOR UPDATE");

        var clientIds = clients.Select(c => c.Id).ToList();
        var existingIds = await _db.DripCampaignEnrollments
            .Where(e => e.DripCampaignId == campaign.Id &&
                        e.Status == DripCampaignEnrollmentStatus.Active &&
                        clientIds.Contains(e.ClientId))
            .Select(e => e.ClientId)
            .ToListAsync();

        var enrollments = clients
            .Where(c => !existingIds.Contains(c.Id))
            .DistinctBy(c => c.Id)
            .Select(c => new DripCampaignEnrollment
            {
                AgentUserId = AgentId,
                DripCampaignId = campaign.Id,
                ClientId = c.Id,
                ClientCategoryId = categoryId,
                Status = DripCampaignEnrollmentStatus.Active,
                NextStepIndex = 0,
                StartedAt = DateTime.UtcNow,
                NextSendAt = DateTime.UtcNow.AddDays(Math.Max(0, firstStep.DelayDays)),
                UnsubscribeToken = Guid.NewGuid().ToString("N")
            })
            .ToList();

        _db.DripCampaignEnrollments.AddRange(enrollments);
        await _db.SaveChangesAsync();
        await enrollLock.CommitAsync();   // before the immediate sends are queued: a queued job must find its row

        // TODO 448: "send immediately" means now, not on the next hourly tick. The one-off run
        // claims the enrollment, so it and the hourly job cannot both mail it.
        var dueNow = DateTime.UtcNow;
        foreach (var e in enrollments.Where(e => e.NextSendAt <= dueNow))
        {
            _jobs.Enqueue<IPRO.Scheduler.DripCampaignJob>(j => j.RunEnrollmentAsync(e.Id));
        }
        return enrollments.Count;
    }

    private async Task<List<CampaignGroupSummary>> LoadGroupsAsync()
    {
        return await _db.ClientCategories
            .Where(c => c.AgentUserId == AgentId)
            .Select(c => new CampaignGroupSummary
            {
                Id = c.Id,
                Name = c.Name,
                Description = c.Description,
                ClientCount = c.Clients.Count,
                // Same rule as ClientService.GetNewsletterSubscribersAsync: the number an agent is
                // shown has to be the number a send will actually reach.
                SubscriberCount = c.Clients.Count(client => client.IsNewsletterSubscribed && client.EmailOptOutAt == null)
            })
            .OrderBy(c => c.Name)
            .ToListAsync();
    }

    private static string ConvertPlainTextToHtml(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var paragraphs = text
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.TrimEntries);

        return string.Join(
            Environment.NewLine,
            paragraphs.Select(line =>
                string.IsNullOrWhiteSpace(line)
                    ? "<br>"
                    : $"<p>{System.Net.WebUtility.HtmlEncode(line)}</p>"));
    }

    private async Task<IActionResult?> RequireCampaignAccessAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.MarketingCampaign);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }
}
