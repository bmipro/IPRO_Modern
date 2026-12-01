using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class ECardsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly ECardDispatcher _dispatcher;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public ECardsController(IPRODbContext db, IPackageEntitlementService entitlements, ECardDispatcher dispatcher)
    {
        _db = db;
        _entitlements = entitlements;
        _dispatcher = dispatcher;
    }

    public async Task<IActionResult> Index()
    {
        var gate = await RequireECardAccessAsync();
        if (gate != null) return gate;

        var cards = await _db.ECards
            .Where(c => c.AgentUserId == AgentId)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();
        var timeZone = await GetAgentTimeZoneAsync();
        ViewBag.AgentTimeZone = timeZone;
        // Every design, including retired ones -- the list has to render historical sends.
        ViewBag.Designs = await _db.ECardDesigns.AsNoTracking().ToDictionaryAsync(d => d.Key);
        return View(cards);
    }

    public async Task<IActionResult> Create()
    {
        var gate = await RequireECardAccessAsync();
        if (gate != null) return gate;

        await LoadCreateContextAsync();
        return View();
    }

    // 683 (W05-11): one form value per ticked client. The framework reads at most 1,024 values from a form, so
    // "Select all" on a list past about a thousand clients was answered 400 and the written text was lost.
    [RequestFormLimits(ValueCountLimit = SendForms.MostFormValues)]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(string occasion, string subject, string message,
        int[]? clientIds, DateTime scheduledAt, bool sendNow)
    {
        var gate = await RequireECardAccessAsync();
        if (gate != null) return gate;

        // `occasion` carries the design key -- see the note on ECard.Occasion. Only an active
        // design may be chosen; anything else falls back to the first one on offer.
        var chosen = await _db.ECardDesigns.AsNoTracking()
            .FirstOrDefaultAsync(d => d.IsActive && d.Key == occasion)
            ?? await FirstActiveDesignAsync();
        if (chosen == null)
        {
            TempData["Error"] = "No e-card designs are available right now.";
            return RedirectToAction(nameof(Index));
        }
        occasion = chosen.Key;
        subject = subject?.Trim() ?? string.Empty;
        message = message?.Trim() ?? string.Empty;
        var selectedIds = (clientIds ?? Array.Empty<int>()).Distinct().ToList();

        if (string.IsNullOrWhiteSpace(subject) || selectedIds.Count == 0)
        {
            TempData["Error"] = "Enter a subject and select at least one client.";
            await LoadCreateContextAsync();
            ViewBag.Posted = PostedSend.Of(occasion, subject, message, selectedIds, sendNow, scheduledAt);   // 694
            return View();
        }

        var clients = (await _db.Clients
            .Where(c => c.AgentUserId == AgentId && selectedIds.Contains(c.Id) && !string.IsNullOrWhiteSpace(c.Email))
            .ToListAsync())
            .Where(c => ClientFieldLimits.FitsRecipientRow(c.Email))   // 683 (D03-01): an address too long for a recipient row
            .ToList();
        if (clients.Count == 0)
        {
            TempData["Error"] = "None of the selected clients have an email address on file.";
            await LoadCreateContextAsync();
            ViewBag.Posted = PostedSend.Of(occasion, subject, message, selectedIds, sendNow, scheduledAt);   // 694
            return View();
        }

        var timeZone = await GetAgentTimeZoneAsync();
        var card = new ECard
        {
            AgentUserId = AgentId,
            Occasion = occasion,
            Subject = subject,
            Message = message,
            Status = ECardStatuses.Scheduled,
            ScheduledAt = sendNow ? DateTime.UtcNow : AgentTimeZoneHelper.ToUtc(scheduledAt, timeZone)
        };
        // 481 (2026-09-12): the card and its recipient rows commit together -- see ELettersController,
        // the same gap and the same fix.
        List<ECardRecipient> recipients;
        await using (var creation = await _db.Database.BeginTransactionAsync())
        {
            _db.ECards.Add(card);
            await _db.SaveChangesAsync();

            recipients = clients.Select(c => new ECardRecipient
            {
                ECardId = card.Id,
                ClientId = c.Id,
                Email = c.Email.Trim().ToLowerInvariant(),
                RecipientName = ClientFieldLimits.RecipientName(c.FirstName, c.LastName)
            }).ToList();
            card.TotalRecipients = recipients.Count;
            _db.ECardRecipients.AddRange(recipients);
            await _db.SaveChangesAsync();
            await creation.CommitAsync();
        }

        if (sendNow)
        {
            await _dispatcher.DispatchAsync(card.Id);
            // 683 (W05-02): said from the card's own record; it used to claim every recipient whatever happened.
            var cardId = card.Id;
            var after = await _db.ECards.AsNoTracking().Where(c => c.Id == cardId).Select(c => new { c.Status, c.TotalSent, c.TotalRecipients }).FirstOrDefaultAsync();
            var outcome = NewsletterSendRules.Outcome("E-card", after?.Status, after?.TotalSent ?? 0, after?.TotalRecipients ?? recipients.Count);
            TempData[outcome.Ok ? "Success" : "Error"] = outcome.Text;
        }
        else
        {
            TempData["Success"] = $"E-card scheduled for {recipients.Count} client(s).";
        }

        return RedirectToAction(nameof(Index));
    }

    // 683 (audit 2026-11-26, W05-09): a scheduled card can be stopped before it goes. There was no way at all: a
    // card scheduled for Friday with a wrong date in it went on Friday. One conditional update, so it cannot cross
    // the dispatcher (its claim needs the same Scheduled status: either the claim or this matches the row, never
    // both). A send the provider paused is Scheduled again between passes and can be stopped there; the message
    // then says how many had already gone.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(int id)
    {
        var gate = await RequireECardAccessAsync();
        if (gate != null) return gate;

        var now = DateTime.UtcNow;
        var stopped = await _db.ECards
            .Where(x => x.Id == id && x.AgentUserId == AgentId && x.Status == ECardStatuses.Scheduled)
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.Status, ECardStatuses.Cancelled)
                .SetProperty(x => x.UpdatedAt, now));
        if (stopped == 0)
        {
            TempData["Error"] = "That card is being sent or has been sent, so it can no longer be cancelled.";
            return RedirectToAction(nameof(Index));
        }

        var waiting = await _db.ECardRecipients
            .Where(r => r.ECardId == id && r.Status == ECardRecipientStatuses.Queued)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.Status, ECardRecipientStatuses.Cancelled)
                .SetProperty(r => r.FailureReason, "Cancelled before it was sent."));
        var alreadySent = await _db.ECardRecipients.CountAsync(r => r.ECardId == id && r.Status == ECardRecipientStatuses.Sent);
        TempData["Success"] = alreadySent == 0
            ? $"Card cancelled. It will not be sent to the {waiting} client(s) it was scheduled for."
            : $"Card cancelled. {alreadySent} had already been sent; the other {waiting} will not be.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> PreviewCard(string occasion, string subject, string message)
    {
        var agent = await _db.AgentUsers.FirstOrDefaultAsync(a => a.Id == AgentId);
        if (agent == null) return NotFound();

        var design = await _db.ECardDesigns.AsNoTracking().FirstOrDefaultAsync(d => d.Key == occasion)
            ?? await FirstActiveDesignAsync();
        if (design == null) return NotFound();
        var card = new ECard
        {
            Occasion = design.Key,
            Subject = subject ?? string.Empty,
            Message = message ?? string.Empty,
        };
        // Relative art URLs are fine here -- the preview renders inside the portal, same origin.
        // 552: the preview shows the address the card will show (the live custom domain when there is one).
        var html = ECardHtmlComposer.Wrap(card, agent, design, string.Empty, await AgentSiteAddress.HostAsync(_db, agent.Id, agent.DomainName));
        return Content(html, "text/html");
    }

    private async Task LoadCreateContextAsync()
    {
        ViewBag.Templates = await ActiveDesignsAsync();
        ViewBag.Clients = await _db.Clients
            .Where(c => c.AgentUserId == AgentId && !string.IsNullOrWhiteSpace(c.Email))
            .OrderBy(c => c.LastName).ThenBy(c => c.FirstName)
            .ToListAsync();
        var timeZone = await GetAgentTimeZoneAsync();
        ViewBag.AgentTimeZone = timeZone;
        ViewBag.AgentNow = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, timeZone);
    }

    private async Task<List<ECardDesign>> ActiveDesignsAsync() =>
        await _db.ECardDesigns.AsNoTracking()
            .Where(d => d.IsActive)
            .OrderBy(d => d.SortOrder).ThenBy(d => d.Id)
            .ToListAsync();

    private async Task<ECardDesign?> FirstActiveDesignAsync() =>
        await _db.ECardDesigns.AsNoTracking()
            .Where(d => d.IsActive)
            .OrderBy(d => d.SortOrder).ThenBy(d => d.Id)
            .FirstOrDefaultAsync();

    private async Task<string> GetAgentTimeZoneAsync()
    {
        var agent = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == AgentId);
        return AgentTimeZoneHelper.Normalize(agent?.TimeZone);
    }

    private async Task<IActionResult?> RequireECardAccessAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.PreDesignedECard);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }
}
