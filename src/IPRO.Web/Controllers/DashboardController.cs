using System.Security.Claims;
using IPRO.Billing;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class DashboardController : Controller
{
    private readonly IClientService _clients;
    private readonly INewsLetterService _newsletters;
    private readonly IWebsiteService _websites;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IPRODbContext _db;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public DashboardController(IClientService clients, INewsLetterService newsletters, IWebsiteService websites, IPackageEntitlementService entitlements, IPRODbContext db)
    { _clients = clients; _newsletters = newsletters; _websites = websites; _entitlements = entitlements; _db = db; }

    public async Task<IActionResult> Index()
    {
        var agentId = AgentId;
        await SignupWelcome.SendIfOwedAsync(HttpContext, agentId);   // 683 (W01-03): see BillingController.Index
        // 518: "today" is the agent's day (their time zone), not the server's UTC day (INVARIANTS rule 10).
        var agentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, agentId);
        var today = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, agentTimeZone).Date;
        ViewBag.ClientCount     = await _clients.GetCountAsync(agentId);
        ViewBag.NewsletterCount = await NewsletterCountAsync(_db, agentId);
        ViewBag.Website         = await _websites.GetByAgentIdAsync(agentId);
        var ownWebsite = await OwnWebsitePreference.GetAsync(_db, agentId);   // 646
        ViewBag.OwnWebsite      = ownWebsite;
        // 701 (6): only read. IBillingService's own read applies a due plan change first (a PayPal cancellation), and
        // opening the Dashboard must not start one; the hourly billing job does it.
        ViewBag.Subscription    = await _db.Billings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.AgentUserId == agentId && b.Status == BillingStatus.Active);
        // 791: the Status box says how long a free trial has left, where it used to say only "No active subscription".
        ViewBag.Trial = ViewBag.Subscription == null ? await TrialCountdown.ForAsync(_db, agentId, DateTime.UtcNow) : null;
        ViewBag.AgentName       = User.FindFirstValue("FullName");
        // 814 (staging walk 2): an account made in the last day is new here, so it is not welcomed "back".
        ViewBag.FirstDay = await _db.AgentUsers.AsNoTracking().AnyAsync(a => a.Id == agentId && a.CreatedAt > DateTime.UtcNow.AddDays(-1));
        // 593: everyone without two-step sign-in (the adviser, or the team member signed in) is asked to turn it on.
        ViewBag.TwoStepOff = TwoStepGate.AccountOf(User) is { } me && await TwoStepStore.FindAsync(_db, me) == null;
        // 730: a new account is offered its first pages; one whose draft is ready is told it waits.
        ViewBag.FirstPagesWaiting = await FirstPagesController.WaitingAsync(_db, agentId);
        // 811: not for an account that keeps its own website. The set-up card below is not offered to it either, and
        // without this the older card would take its place.
        ViewBag.FirstPagesOffered = ownWebsite == null && !(bool)ViewBag.FirstPagesWaiting && await FirstPagesController.OfferedAsync(_db, agentId, DateTime.UtcNow);
        // 810 (decision 84): the guided set-up's one card: 1 = a new account that has not begun, 2 or 3 = left midway.
        // 811: 0 for an account that keeps its own website; a new account is offered it with AI on or off.
        ViewBag.SetupStep = await SetupController.ResumeStepAsync(_db, agentId, DateTime.UtcNow);
        // 810: after the set-up, what the new website still lacks (a logo, a banner picture), counted from the site.
        var finish = await SetupController.FinishCardAsync(_db, agentId);
        ViewBag.SetupFinishDone = finish?.Done;
        ViewBag.SetupFinishCount = finish?.Count;
        ViewBag.FeatureAccess = await LoadFeatureAccessAsync(agentId);

        // 523: the adviser's money at a glance, only where the package includes client invoicing;
        // the card is absent otherwise, not an upsell.
        var featureAccess = (Dictionary<string, PackageFeatureAccess>)ViewBag.FeatureAccess;
        if (featureAccess.TryGetValue(PackageFeatureCodes.ClientInvoicing, out var invoicing) && invoicing.IsIncluded)
        {
            var glanceInvoices = await GlanceInvoicesAsync(_db, agentId);
            ViewBag.Glance = ClientInvoiceGlance.From(glanceInvoices, today, agentTimeZone);
        }
        var dailyInsight = await _db.AgentDailyInsights.AsNoTracking().FirstOrDefaultAsync(i => i.AgentUserId == agentId);
        if (dailyInsight != null && dailyInsight.SuggestedActionType != AgentDailyInsightActionTypes.None)
        {
            bool stillActionable;
            if (dailyInsight.RelatedEntityId.HasValue)
            {
                stillActionable = dailyInsight.SuggestedActionType switch
                {
                    AgentDailyInsightActionTypes.OverdueFollowUp => await _db.ClientFollowUps.AnyAsync(f =>
                        f.Id == dailyInsight.RelatedEntityId && f.Client.AgentUserId == agentId && !f.IsCompleted && f.DueAt.Date < today),
                    AgentDailyInsightActionTypes.StaleLead => await _db.WebsiteLeads.AnyAsync(l =>
                        l.Id == dailyInsight.RelatedEntityId && l.AgentUserId == agentId && l.Status == WebsiteLeadStatuses.New),
                    AgentDailyInsightActionTypes.NoFollowUp => await _db.Clients.AnyAsync(c =>
                        c.Id == dailyInsight.RelatedEntityId && c.AgentUserId == agentId && !_db.ClientFollowUps.Any(f => f.ClientId == c.Id && !f.IsCompleted)),
                    _ => true
                };
            }
            else
            {
                // Cached row predates RelatedEntityId (or the job hasn't repopulated it yet) - fall back to
                // a general "does this condition still apply at all for this agent" check.
                var staleCutoff = DateTime.UtcNow.AddHours(-24);
                stillActionable = dailyInsight.SuggestedActionType switch
                {
                    AgentDailyInsightActionTypes.OverdueFollowUp => await _db.ClientFollowUps.AnyAsync(f =>
                        f.Client.AgentUserId == agentId && !f.IsCompleted && f.DueAt.Date < today),
                    AgentDailyInsightActionTypes.StaleLead => await _db.WebsiteLeads.AnyAsync(l =>
                        l.AgentUserId == agentId && l.Status == WebsiteLeadStatuses.New && l.CreatedAt < staleCutoff),
                    AgentDailyInsightActionTypes.NoFollowUp => await _db.Clients.AnyAsync(c =>
                        c.AgentUserId == agentId && !_db.ClientFollowUps.Any(f => f.ClientId == c.Id && !f.IsCompleted)),
                    _ => true
                };
            }

            if (!stillActionable)
            {
                dailyInsight.SuggestedActionType = AgentDailyInsightActionTypes.None;
                dailyInsight.SuggestedActionText = "You're all caught up — no urgent actions today.";
                dailyInsight.SuggestedActionUrl = null;
                dailyInsight.SuggestedActionReason = null;
            }
        }
        // Rows written before TODO 446 carry a bare path; normalise on read so they are right today.
        if (dailyInsight != null) dailyInsight.SuggestedActionUrl = IPRO.Utility.PortalPaths.Normalize(dailyInsight.SuggestedActionUrl);
        ViewBag.DailyInsight = dailyInsight;
        ViewBag.OverdueFollowUpCount = await _db.ClientFollowUps
            .CountAsync(f => f.Client.AgentUserId == agentId && !f.IsCompleted && f.DueAt.Date < today);
        ViewBag.TodayFollowUpCount = await _db.ClientFollowUps
            .CountAsync(f => f.Client.AgentUserId == agentId && !f.IsCompleted && f.DueAt.Date == today);
        ViewBag.UpcomingFollowUpCount = await UpcomingFollowUpCountAsync(_db, agentId, today);
        ViewBag.FollowUps = await _db.ClientFollowUps
            .Include(f => f.Client)
            .Where(f => f.Client.AgentUserId == agentId && !f.IsCompleted)
            .OrderBy(f => f.DueAt)
            .ThenBy(f => f.Client.LastName)
            .Take(8)
            .ToListAsync();
        ViewBag.UnreadWebsiteLeadCount = await _db.WebsiteLeads
            .CountAsync(x => x.AgentUserId == agentId && !x.IsRead);
        ViewBag.NewWebsiteLeadCount = await _db.WebsiteLeads
            .CountAsync(x => x.AgentUserId == agentId && x.Status == WebsiteLeadStatuses.New);
        ViewBag.WebsiteLeads = await _db.WebsiteLeads
            .AsNoTracking()
            .Where(x => x.AgentUserId == agentId && x.Status == WebsiteLeadStatuses.New)
            .OrderByDescending(x => x.CreatedAt)
            .Take(5)
            .ToListAsync();
        ViewBag.AgentTimeZone = agentTimeZone;
        ViewBag.Today = today;
        // 532: Refer a Friend on the Dashboard too -- advisers rarely open Profile (the owner's design).
        ViewBag.ReferralSummary = await ReferralProgram.SummaryAsync(_db, agentId);
        return View();
    }

    // 683 (audit 2026-11-26, W02-15): the card's number loaded every newsletter the adviser ever wrote, each with
    // its whole HTML body, only to count them; the database counts them now.
    internal static Task<int> NewsletterCountAsync(IPRODbContext db, int agentId) =>
        db.NewsLetters.CountAsync(n => n.AgentUserId == agentId);

    // 683 (audit 2026-11-26, W02-15): the money glance loaded every invoice whole (notes, tokens, discounts) on each
    // visit; it reads only the columns ClientInvoiceGlance.From uses, so the numbers stay the same.
    internal static Task<List<ClientInvoice>> GlanceInvoicesAsync(IPRODbContext db, int agentId) =>
        db.ClientInvoices.AsNoTracking()
            .Where(i => i.AgentUserId == agentId && i.DocumentType == ClientInvoiceDocumentType.Invoice)
            .Select(i => new ClientInvoice
            {
                Id = i.Id,
                AgentUserId = i.AgentUserId,
                ClientId = i.ClientId,
                DocumentType = i.DocumentType,
                Status = i.Status,
                IssueDate = i.IssueDate,
                DueDate = i.DueDate,
                Currency = i.Currency,
                Total = i.Total,
                PaidAt = i.PaidAt
            })
            .ToListAsync();

    // 683 (audit 2026-11-26, W02-10): the card counted every later follow-up while its View Upcoming link opens
    // the next 7 days (ClientsController.FollowUpQueue, "upcoming"); the number now counts what the link lists.
    internal static Task<int> UpcomingFollowUpCountAsync(IPRODbContext db, int agentId, DateTime today)
    {
        var nextWeek = today.AddDays(7);
        return db.ClientFollowUps
            .CountAsync(f => f.Client.AgentUserId == agentId && !f.IsCompleted && f.DueAt.Date > today && f.DueAt.Date <= nextWeek);
    }

    private async Task<Dictionary<string, PackageFeatureAccess>> LoadFeatureAccessAsync(int agentId)
    {
        var featureCodes = new[]
        {
            PackageFeatureCodes.CalendarScheduler,
            PackageFeatureCodes.Newsletters,
            PackageFeatureCodes.InstantWebsite,
            PackageFeatureCodes.AiDailyAssistant,
            PackageFeatureCodes.ClientInvoicing     // 523: the invoicing glance shows only where it is included
        };

        var access = new Dictionary<string, PackageFeatureAccess>();
        foreach (var featureCode in featureCodes)
        {
            access[featureCode] = await _entitlements.GetAccessAsync(agentId, featureCode);
        }

        return access;
    }
}
