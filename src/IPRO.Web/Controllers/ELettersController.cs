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
public class ELettersController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly ELetterDispatcher _dispatcher;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public ELettersController(IPRODbContext db, IPackageEntitlementService entitlements, ELetterDispatcher dispatcher)
    {
        _db = db;
        _entitlements = entitlements;
        _dispatcher = dispatcher;
    }

    public async Task<IActionResult> Index()
    {
        var gate = await RequireELetterAccessAsync();
        if (gate != null) return gate;

        var letters = await _db.ELetters
            .Where(l => l.AgentUserId == AgentId)
            .OrderByDescending(l => l.CreatedAt)
            .ToListAsync();
        ViewBag.AgentTimeZone = await GetAgentTimeZoneAsync();
        // Every template, including retired ones -- the list has to label historical letters.
        ViewBag.Templates = await _db.ELetterTemplates.AsNoTracking().ToDictionaryAsync(t => t.Key);
        return View(letters);
    }

    public async Task<IActionResult> Create(string? template)
    {
        var gate = await RequireELetterAccessAsync();
        if (gate != null) return gate;

        await LoadCreateContextAsync();
        ViewBag.SelectedTemplate = await ResolveTemplateAsync(template);
        return View();
    }

    // 683 (W05-11): one form value per ticked client. The framework reads at most 1,024 values from a form, so
    // "Select all" on a list past about a thousand clients was answered 400 and the written text was lost.
    [RequestFormLimits(ValueCountLimit = SendForms.MostFormValues)]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(string templateKey, string subject, string body,
        int[]? clientIds, DateTime scheduledAt, bool sendNow)
    {
        var gate = await RequireELetterAccessAsync();
        if (gate != null) return gate;

        subject = subject?.Trim() ?? string.Empty;
        body = body?.Trim() ?? string.Empty;
        var selectedIds = (clientIds ?? Array.Empty<int>()).Distinct().ToList();

        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(body) || selectedIds.Count == 0)
        {
            TempData["Error"] = "Enter a subject and letter body, and select at least one client.";
            await LoadCreateContextAsync();
            ViewBag.SelectedTemplate = await ResolveTemplateAsync(templateKey);
            ViewBag.Posted = PostedSend.Of(templateKey, subject, body, selectedIds, sendNow, scheduledAt);   // 694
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
            ViewBag.SelectedTemplate = await ResolveTemplateAsync(templateKey);
            ViewBag.Posted = PostedSend.Of(templateKey, subject, body, selectedIds, sendNow, scheduledAt);   // 694
            return View();
        }

        var timeZone = await GetAgentTimeZoneAsync();
        var letter = new ELetter
        {
            AgentUserId = AgentId,
            // The template is only a starting point -- Subject and Body are already copies the
            // agent has edited. The key is kept purely so the list can label the letter.
            TemplateKey = (await ResolveTemplateAsync(templateKey))?.Key ?? string.Empty,
            Subject = subject,
            Body = body,
            Status = ELetterStatuses.Scheduled,
            ScheduledAt = sendNow ? DateTime.UtcNow : AgentTimeZoneHelper.ToUtc(scheduledAt, timeZone)
        };
        // 481 (2026-09-12): the letter and its recipient rows commit together. Saved one after the
        // other, the letter was already due (Scheduled, ScheduledAt = now) while its recipients did
        // not exist yet, and the minutely dispatch job could claim it in that gap and finish with
        // none, or one, of them -- the owner's test: two recipients, one delivered, one Queued for
        // good under a letter marked Sent. Inside one transaction nothing sees the letter before its rows.
        List<ELetterRecipient> recipients;
        await using (var creation = await _db.Database.BeginTransactionAsync())
        {
            _db.ELetters.Add(letter);
            await _db.SaveChangesAsync();

            recipients = clients.Select(c => new ELetterRecipient
            {
                ELetterId = letter.Id,
                ClientId = c.Id,
                Email = c.Email.Trim().ToLowerInvariant(),
                RecipientName = ClientFieldLimits.RecipientName(c.FirstName, c.LastName)
            }).ToList();
            letter.TotalRecipients = recipients.Count;
            _db.ELetterRecipients.AddRange(recipients);
            await _db.SaveChangesAsync();
            await creation.CommitAsync();
        }

        if (sendNow)
        {
            await _dispatcher.DispatchAsync(letter.Id);
            // 683 (W05-02): said from the letter's own record; it used to claim every recipient whatever happened.
            var letterId = letter.Id;
            var after = await _db.ELetters.AsNoTracking().Where(l => l.Id == letterId).Select(l => new { l.Status, l.TotalSent, l.TotalRecipients }).FirstOrDefaultAsync();
            var outcome = NewsletterSendRules.Outcome("Letter", after?.Status, after?.TotalSent ?? 0, after?.TotalRecipients ?? recipients.Count);
            TempData[outcome.Ok ? "Success" : "Error"] = outcome.Text;
        }
        else
        {
            TempData["Success"] = $"Letter scheduled for {recipients.Count} client(s).";
        }

        return RedirectToAction(nameof(Index));
    }

    // 683 (audit 2026-11-26, W05-09): a scheduled letter can be stopped before it goes. There was no way at all: a
    // letter scheduled for Friday with a wrong date in it went on Friday. One conditional update, so it cannot cross
    // the dispatcher (its claim needs the same Scheduled status: either the claim or this matches the row, never
    // both). A send the provider paused is Scheduled again between passes and can be stopped there; the message
    // then says how many had already gone.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(int id)
    {
        var gate = await RequireELetterAccessAsync();
        if (gate != null) return gate;

        var now = DateTime.UtcNow;
        var stopped = await _db.ELetters
            .Where(x => x.Id == id && x.AgentUserId == AgentId && x.Status == ELetterStatuses.Scheduled)
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.Status, ELetterStatuses.Cancelled)
                .SetProperty(x => x.UpdatedAt, now));
        if (stopped == 0)
        {
            TempData["Error"] = "That letter is being sent or has been sent, so it can no longer be cancelled.";
            return RedirectToAction(nameof(Index));
        }

        var waiting = await _db.ELetterRecipients
            .Where(r => r.ELetterId == id && r.Status == ELetterRecipientStatuses.Queued)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.Status, ELetterRecipientStatuses.Cancelled)
                .SetProperty(r => r.FailureReason, "Cancelled before it was sent."));
        var alreadySent = await _db.ELetterRecipients.CountAsync(r => r.ELetterId == id && r.Status == ELetterRecipientStatuses.Sent);
        TempData["Success"] = alreadySent == 0
            ? $"Letter cancelled. It will not be sent to the {waiting} client(s) it was scheduled for."
            : $"Letter cancelled. {alreadySent} had already been sent; the other {waiting} will not be.";
        return RedirectToAction(nameof(Index));
    }

    // Renders the letter with merge tokens resolved against a real client where one is picked,
    // so an agent sees "Dear Sarah" rather than "Dear [First Name]" before committing to a send.
    [HttpGet]
    public async Task<IActionResult> PreviewLetter(string body, int sampleClientId = 0)
    {
        var agent = await _db.AgentUsers.FirstOrDefaultAsync(a => a.Id == AgentId);
        if (agent == null) return NotFound();

        var sampleClient = sampleClientId > 0
            ? await _db.Clients.FirstOrDefaultAsync(c => c.Id == sampleClientId && c.AgentUserId == AgentId)
            : null;

        var letter = new ELetter { Body = body ?? string.Empty };
        // 552: the preview shows the address the letter will show (the live custom domain when there is one).
        var html = ELetterHtmlComposer.Wrap(letter, agent, sampleClient, await AgentSiteAddress.HostAsync(_db, agent.Id, agent.DomainName));
        return Content(html, "text/html");
    }

    private async Task LoadCreateContextAsync()
    {
        ViewBag.Templates = await ActiveTemplatesAsync();
        ViewBag.MergeFields = MergeFieldResolver.AvailableFields;
        ViewBag.Clients = await _db.Clients
            .Where(c => c.AgentUserId == AgentId && !string.IsNullOrWhiteSpace(c.Email))
            .OrderBy(c => c.LastName).ThenBy(c => c.FirstName)
            .ToListAsync();
        var timeZone = await GetAgentTimeZoneAsync();
        ViewBag.AgentTimeZone = timeZone;
        ViewBag.AgentNow = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, timeZone);
    }

    private async Task<List<ELetterTemplate>> ActiveTemplatesAsync() =>
        await _db.ELetterTemplates.AsNoTracking()
            .Where(t => t.IsActive)
            .OrderBy(t => t.SortOrder).ThenBy(t => t.Id)
            .ToListAsync();

    // Falls back to the first active template so the composer always opens with something in it,
    // even if the requested key was retired between the agent loading the page and posting it.
    private async Task<ELetterTemplate?> ResolveTemplateAsync(string? key)
    {
        var templates = await ActiveTemplatesAsync();
        return templates.FirstOrDefault(t => t.Key == key) ?? templates.FirstOrDefault();
    }

    private async Task<string> GetAgentTimeZoneAsync()
    {
        var agent = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == AgentId);
        return AgentTimeZoneHelper.Normalize(agent?.TimeZone);
    }

    private async Task<IActionResult?> RequireELetterAccessAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.PreDesignedELetters);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }
}
