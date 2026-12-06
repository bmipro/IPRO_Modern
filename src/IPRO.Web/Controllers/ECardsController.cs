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
        // 683 (W05-03): a card that failed says in its own row how many had already been emailed, counted from its
        // recipient rows (a card whose run died part-way keeps no total of its own). The newest cards only.
        var failedIds = cards.Where(c => c.Status == ECardStatuses.Failed).Take(SendProgress.MostWatched).Select(c => c.Id).ToList();
        ViewBag.EmailedOfFailed = failedIds.Count == 0
            ? new Dictionary<int, int>()
            : await _db.ECardRecipients.AsNoTracking()
                .Where(r => failedIds.Contains(r.ECardId) && r.Status == ECardRecipientStatuses.Sent)
                .GroupBy(r => r.ECardId)
                .Select(g => new { CardId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.CardId, x => x.Count);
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
        // design may be chosen.
        var chosen = await _db.ECardDesigns.AsNoTracking()
            .FirstOrDefaultAsync(d => d.IsActive && d.Key == occasion);
        if (chosen == null && await FirstActiveDesignAsync() == null)
        {
            TempData["Error"] = "No e-card designs are available right now.";
            return RedirectToAction(nameof(Index));
        }
        subject = subject?.Trim() ?? string.Empty;
        message = message?.Trim() ?? string.Empty;
        var selectedIds = (clientIds ?? Array.Empty<int>()).Distinct().ToList();
        var timeZone = await GetAgentTimeZoneAsync();

        // 683 (audit 2026-11-26, W05-27): a design retired (or unknown) while the page was open used to be swapped
        // for the first design on offer and sent: a sympathy card could go out as a birthday card. The form comes
        // back instead, with what was written, so the adviser picks the design.
        // 683 (audit 2026-11-26, W05-16): "Schedule for later" needs a time that has not gone by; an emptied date box
        // was read as the year 1 and sent at once.
        var refusal = chosen == null
            ? "The design you picked is no longer offered. Pick another design and send again."
            : string.IsNullOrWhiteSpace(subject) || selectedIds.Count == 0
                ? "Enter a subject and select at least one client."
                : !sendNow && !AgentTimeZoneHelper.IsLaterThanNow(scheduledAt, timeZone, DateTime.UtcNow)
                    ? AgentTimeZoneHelper.ChooseALaterTime
                    : null;
        if (refusal != null)
        {
            TempData["Error"] = refusal;
            await LoadCreateContextAsync();
            ViewBag.Posted = PostedSend.Of(occasion, subject, message, selectedIds, sendNow, scheduledAt);   // 694
            return View();
        }
        occasion = chosen!.Key;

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
            // 683 (audit 2026-11-26, W05-03): a second press of the button made a second card with its own recipient
            // rows, and every client got it twice. The adviser's own row is locked first, so two presses arriving
            // together go one after the other and the second one sees the first one's card (newsletters: L01-02).
            var lockedAdviserId = AgentId;
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {lockedAdviserId} FOR UPDATE");
            if (await IsRepeatAsync(card, clients.Select(c => c.Id).ToList()))
            {
                TempData["Error"] = SendProgress.Repeat("card");
                return RedirectToAction(nameof(Index));
            }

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
            // 683 (audit 2026-11-26, W05-03): the card is due now and the minutely dispatch job sends it. It used to
            // be mailed inside this request, the whole list while the browser waited. The page says at once how many
            // it is going to; the result is read from the card's own record as it completes (SendStatus, below).
            TempData["Success"] = SendProgress.Started("card", recipients.Count, "client", "clients");
        }
        else
        {
            TempData["Success"] = $"E-card scheduled for {recipients.Count} client(s).";
        }

        return RedirectToAction(nameof(Index));
    }

    // 683 (W05-03): the same card (design, subject and message) to exactly the same clients, made in the last
    // SendProgress.RepeatMinutes and not cancelled or failed. The same card to other clients is not a repeat.
    private async Task<bool> IsRepeatAsync(ECard card, List<int> clientIds)
    {
        var agentId = AgentId;
        var since = DateTime.UtcNow.AddMinutes(-SendProgress.RepeatMinutes);
        var howMany = clientIds.Count;
        // As for a newsletter (L01-02): a repeat is for the same time, give or take RepeatMinutes. The same card
        // scheduled for the 24th and then for the 31st is two sends the adviser asked for.
        var from = card.ScheduledAt.AddMinutes(-SendProgress.RepeatMinutes);
        var to = card.ScheduledAt.AddMinutes(SendProgress.RepeatMinutes);
        var occasion = card.Occasion;
        var subject = card.Subject;
        var message = card.Message;
        var twins = await _db.ECards.AsNoTracking()
            .Where(c => c.AgentUserId == agentId && c.CreatedAt >= since
                        && c.Status != ECardStatuses.Cancelled && c.Status != ECardStatuses.Failed
                        && c.Occasion == occasion && c.Subject == subject && c.Message == message
                        && c.TotalRecipients == howMany
                        && c.ScheduledAt > from && c.ScheduledAt < to)
            .Select(c => c.Id)
            .ToListAsync();
        foreach (var twinId in twins)
        {
            var theirs = await _db.ECardRecipients.AsNoTracking().Where(r => r.ECardId == twinId).Select(r => r.ClientId).ToListAsync();
            if (theirs.Count == howMany && !theirs.Except(clientIds).Any()) return true;
        }
        return false;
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

    // 683 (audit 2026-11-26, W05-03): what the E-Cards page asks every few seconds while a card is under way
    // (wwwroot/js/send-progress.js). "Send now" no longer waits for the mailing, so the result is read here from the
    // card's own rows: sent, failed and still to go while it runs, and its outcome once it has ended (the page then
    // draws itself again). Only this adviser's newest cards.
    [HttpGet]
    public async Task<IActionResult> SendStatus()
    {
        var gate = await RequireECardAccessAsync();
        if (gate != null) return gate;

        var agentId = AgentId;
        var now = DateTime.UtcNow;
        var cards = await _db.ECards.AsNoTracking()
            .Where(c => c.AgentUserId == agentId)
            .OrderByDescending(c => c.Id)
            .Take(SendProgress.MostWatched)
            .Select(c => new { c.Id, c.Status, c.ScheduledAt, c.TotalSent, c.TotalRecipients })
            .ToListAsync();

        var answer = new List<object>();
        foreach (var card in cards)
        {
            if (!SendProgress.IsUnderWay(card.Status, card.ScheduledAt, now))
            {
                // A card scheduled for later is neither under way nor ended: the page does not watch it.
                if (card.Status != ECardStatuses.Scheduled && card.Status != ECardStatuses.Draft)
                    answer.Add(new { id = card.Id, state = SendProgress.Done, text = NewsletterSendRules.Outcome("E-card", card.Status, card.TotalSent, card.TotalRecipients).Text });
                continue;
            }

            var cardId = card.Id;
            var byStatus = await _db.ECardRecipients.AsNoTracking()
                .Where(r => r.ECardId == cardId)
                .GroupBy(r => r.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToListAsync();
            var sent = byStatus.Where(x => x.Status == ECardRecipientStatuses.Sent).Sum(x => x.Count);
            var stillToGo = byStatus.Where(x => x.Status == ECardRecipientStatuses.Queued).Sum(x => x.Count);
            var failed = byStatus.Sum(x => x.Count) - sent - stillToGo;
            answer.Add(new
            {
                id = card.Id,
                state = SendProgress.Waiting,
                text = SendProgress.Line(sent, failed, stillToGo, paused: card.Status == ECardStatuses.Scheduled && (sent > 0 || failed > 0))
            });
        }

        return Json(new { sends = answer });
    }

    // 683 (audit 2026-11-26, W05-22): posted, not read from the address (logs; 8 KB request line).
    [HttpPost, ValidateAntiForgeryToken]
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
