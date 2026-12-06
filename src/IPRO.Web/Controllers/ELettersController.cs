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
        // 683 (W05-03): a letter that failed says in its own row how many had already been emailed, counted from
        // its recipient rows (a letter whose run died part-way keeps no total of its own). The newest letters only.
        var failedIds = letters.Where(l => l.Status == ELetterStatuses.Failed).Take(SendProgress.MostWatched).Select(l => l.Id).ToList();
        ViewBag.EmailedOfFailed = failedIds.Count == 0
            ? new Dictionary<int, int>()
            : await _db.ELetterRecipients.AsNoTracking()
                .Where(r => failedIds.Contains(r.ELetterId) && r.Status == ELetterRecipientStatuses.Sent)
                .GroupBy(r => r.ELetterId)
                .Select(g => new { LetterId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.LetterId, x => x.Count);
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
        var timeZone = await GetAgentTimeZoneAsync();

        // 683 (audit 2026-11-26, W05-16): "Schedule for later" needs a time that has not gone by; an emptied date box
        // was read as the year 1 and the letter went at once.
        var refusal = string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(body) || selectedIds.Count == 0
            ? "Enter a subject and letter body, and select at least one client."
            : !sendNow && !AgentTimeZoneHelper.IsLaterThanNow(scheduledAt, timeZone, DateTime.UtcNow)
                ? AgentTimeZoneHelper.ChooseALaterTime
                : null;
        if (refusal != null)
        {
            TempData["Error"] = refusal;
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
            // 683 (audit 2026-11-26, W05-03): a second press of the button made a second letter with its own
            // recipient rows, and every client got it twice. The adviser's own row is locked first, so two presses
            // arriving together go one after the other and the second one sees the first one's letter (newsletters: L01-02).
            var lockedAdviserId = AgentId;
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {lockedAdviserId} FOR UPDATE");
            if (await IsRepeatAsync(letter, clients.Select(c => c.Id).ToList()))
            {
                TempData["Error"] = SendProgress.Repeat("letter");
                return RedirectToAction(nameof(Index));
            }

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
            // 683 (audit 2026-11-26, W05-03): the letter is due now and the minutely dispatch job sends it. It used
            // to be mailed inside this request, the whole list while the browser waited. The page says at once how
            // many it is going to; the result is read from the letter's own record as it completes (SendStatus, below).
            TempData["Success"] = SendProgress.Started("letter", recipients.Count, "client", "clients");
        }
        else
        {
            TempData["Success"] = $"Letter scheduled for {recipients.Count} client(s).";
        }

        return RedirectToAction(nameof(Index));
    }

    // 683 (W05-03): the same letter (subject and body) to exactly the same clients, made in the last
    // SendProgress.RepeatMinutes and not cancelled or failed. The same letter to other clients is not a repeat.
    private async Task<bool> IsRepeatAsync(ELetter letter, List<int> clientIds)
    {
        var agentId = AgentId;
        var since = DateTime.UtcNow.AddMinutes(-SendProgress.RepeatMinutes);
        var howMany = clientIds.Count;
        // As for a newsletter (L01-02): a repeat is for the same time, give or take RepeatMinutes. The same letter
        // scheduled for the 24th and then for the 31st is two sends the adviser asked for.
        var from = letter.ScheduledAt.AddMinutes(-SendProgress.RepeatMinutes);
        var to = letter.ScheduledAt.AddMinutes(SendProgress.RepeatMinutes);
        var subject = letter.Subject;
        var body = letter.Body;
        var twins = await _db.ELetters.AsNoTracking()
            .Where(l => l.AgentUserId == agentId && l.CreatedAt >= since
                        && l.Status != ELetterStatuses.Cancelled && l.Status != ELetterStatuses.Failed
                        && l.Subject == subject && l.Body == body
                        && l.TotalRecipients == howMany
                        && l.ScheduledAt > from && l.ScheduledAt < to)
            .Select(l => l.Id)
            .ToListAsync();
        foreach (var twinId in twins)
        {
            var theirs = await _db.ELetterRecipients.AsNoTracking().Where(r => r.ELetterId == twinId).Select(r => r.ClientId).ToListAsync();
            if (theirs.Count == howMany && !theirs.Except(clientIds).Any()) return true;
        }
        return false;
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

    // 683 (audit 2026-11-26, W05-03): what the E-Letters page asks every few seconds while a letter is under way
    // (wwwroot/js/send-progress.js). "Send now" no longer waits for the mailing, so the result is read here from the
    // letter's own rows: sent, failed and still to go while it runs, and its outcome once it has ended (the page
    // then draws itself again). Only this adviser's newest letters.
    [HttpGet]
    public async Task<IActionResult> SendStatus()
    {
        var gate = await RequireELetterAccessAsync();
        if (gate != null) return gate;

        var agentId = AgentId;
        var now = DateTime.UtcNow;
        var letters = await _db.ELetters.AsNoTracking()
            .Where(l => l.AgentUserId == agentId)
            .OrderByDescending(l => l.Id)
            .Take(SendProgress.MostWatched)
            .Select(l => new { l.Id, l.Status, l.ScheduledAt, l.TotalSent, l.TotalRecipients })
            .ToListAsync();

        var answer = new List<object>();
        foreach (var letter in letters)
        {
            if (!SendProgress.IsUnderWay(letter.Status, letter.ScheduledAt, now))
            {
                // A letter scheduled for later is neither under way nor ended: the page does not watch it.
                if (letter.Status != ELetterStatuses.Scheduled && letter.Status != ELetterStatuses.Draft)
                    answer.Add(new { id = letter.Id, state = SendProgress.Done, text = NewsletterSendRules.Outcome("Letter", letter.Status, letter.TotalSent, letter.TotalRecipients).Text });
                continue;
            }

            var letterId = letter.Id;
            var byStatus = await _db.ELetterRecipients.AsNoTracking()
                .Where(r => r.ELetterId == letterId)
                .GroupBy(r => r.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToListAsync();
            var sent = byStatus.Where(x => x.Status == ELetterRecipientStatuses.Sent).Sum(x => x.Count);
            var stillToGo = byStatus.Where(x => x.Status == ELetterRecipientStatuses.Queued).Sum(x => x.Count);
            var failed = byStatus.Sum(x => x.Count) - sent - stillToGo;
            answer.Add(new
            {
                id = letter.Id,
                state = SendProgress.Waiting,
                text = SendProgress.Line(sent, failed, stillToGo, paused: letter.Status == ELetterStatuses.Scheduled && (sent > 0 || failed > 0))
            });
        }

        return Json(new { sends = answer });
    }

    // Renders the letter with merge tokens resolved against a real client where one is picked,
    // so an agent sees "Dear Sarah" rather than "Dear [First Name]" before committing to a send.
    // 683 (audit 2026-11-26, W05-22): posted, not read from the address. The whole letter rode in the query string on
    // every pause in typing: written to the request logs with whatever it said about a client, and past about
    // 8,000 characters refused by the server, so a long letter's preview went blank.
    [HttpPost, ValidateAntiForgeryToken]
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
