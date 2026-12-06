using System.Security.Claims;
using System.Net;
using System.Text.Json;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class NewsletterController : Controller
{
    private readonly INewsLetterService _newsletters;
    private readonly IClientService _clients;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IUnitOfWork _uow;
    private readonly IPRODbContext _db;
    private readonly NewsLetterDispatcher _dispatcher;
    private readonly IEmailService _email;
    private readonly IAiSuggestionService _aiSuggestions;
    private readonly IConfiguration _configuration;
    private readonly ILogger<NewsletterController> _logger;
    // Handles SendGrid events for E-Cards, E-Letters, Polls and Did You Know. The webhook endpoint
    // lives on this controller for historical reasons -- newsletters were the first sender to have
    // one -- so every other sender's events arrive here too.
    private readonly IEmailDeliveryTracker _deliveryTracker;
    private readonly IEmailConsentService _consent;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    public NewsletterController(INewsLetterService newsletters, IClientService clients, IPackageEntitlementService entitlements, IUnitOfWork uow, IPRODbContext db, NewsLetterDispatcher dispatcher, IEmailService email, IAiSuggestionService aiSuggestions, IEmailDeliveryTracker deliveryTracker, IEmailConsentService consent, IConfiguration configuration, ILogger<NewsletterController> logger) { _newsletters = newsletters; _clients = clients; _entitlements = entitlements; _uow = uow; _db = db; _dispatcher = dispatcher; _email = email; _aiSuggestions = aiSuggestions; _deliveryTracker = deliveryTracker; _consent = consent; _configuration = configuration; _logger = logger; }

    public async Task<IActionResult> Index()
    {
        var gate = await RequireNewsletterAccessAsync(); if (gate != null) return gate;
        await LoadAgentTimeZoneAsync();
        // 683 (audit 2026-11-26, W05-26): the list shows each newsletter's subject and date only, so only those are
        // read. Every newsletter's whole body (and its sidebar buttons) was loaded for it.
        var agentId = AgentId;
        var list = await _db.NewsLetters.AsNoTracking()
            .Where(n => n.AgentUserId == agentId)
            .Select(n => new NewsLetter { Id = n.Id, AgentUserId = n.AgentUserId, Subject = n.Subject, CreatedAt = n.CreatedAt })
            .ToListAsync();
        return View(list);
    }
    public async Task<IActionResult> Create()
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        await LoadNewsletterContextAsync();
        await LoadTemplatePickerAsync();
        return View(new NewsLetter());
    }
    // BOTH routes, deliberately. An attribute route REPLACES the conventional one, so an action
    // declaring only the bare path is unreachable under /portal -- which is where every portal link
    // now points. "Use this template" 404'd for exactly this reason (2026-08-08). The bare form is
    // kept because it may sit in older links. Same pattern as ClientsController.FollowUpQueue.
    [HttpGet("Newsletter/CreateFromTemplate/{templateId}")]
    [HttpGet("portal/Newsletter/CreateFromTemplate/{templateId}")]
    public async Task<IActionResult> CreateFromTemplate(int templateId)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        var template = await _db.NewsLetterTemplates.FirstOrDefaultAsync(t => t.Id == templateId && t.IsActive);
        if (template == null) return NotFound();

        await LoadNewsletterContextAsync();
        await LoadTemplatePickerAsync();
        return View("Create", new NewsLetter
        {
            Subject = template.Subject,
            HtmlBody = template.HtmlBody,
            TextBody = template.TextBody
        });
    }
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(NewsLetter model)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        PrepareNewsletterForValidation(model);
        ValidateNewsletter(model);
        if (!ModelState.IsValid)
        {
            await LoadNewsletterContextAsync();
            await LoadTemplatePickerAsync();
            return View(model);
        }

        // 588: the stored newsletter is made from the fields a person types on this form (573 emptied the
        // posted record's relations; its sidebar buttons and send date still came from the post). Sidebar
        // buttons are added one at a time by AddSidebarCta, which takes http and https addresses only; the
        // status, dates and counts are the server's.
        var newsletter = new NewsLetter
        {
            AgentUserId = AgentId,
            Subject = model.Subject,
            HtmlBody = model.HtmlBody,
            TextBody = model.TextBody,
            BannerUrl = model.BannerUrl,
            Edition = model.Edition
        };
        var nl = await _newsletters.CreateAsync(newsletter);
        TempData["Success"] = "Newsletter draft saved.";
        return RedirectToAction(nameof(Preview), new { id = nl.Id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DraftWithAi(string topic)
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.AiDailyAssistant);
        if (!access.IsIncluded)
        {
            return Json(new { success = false, error = access.UpgradeMessage });
        }

        // 678 (audit F-4): a topic of a sentence or two, and the adviser's drafts for the day (AiDraftAllowance).
        if (IPRO.Business.Services.AiDraftAllowance.TopicProblem(topic) is { } topicProblem)
        {
            return Json(new { success = false, error = topicProblem });
        }
        var allowance = await IPRO.Business.Services.AiDraftAllowance.TryTakeAsync(_db, AgentId, DateTime.UtcNow);
        if (!allowance.Allowed)
        {
            return Json(new { success = false, error = IPRO.Business.Services.AiDraftAllowance.UsedUpMessage(allowance.Limit) });
        }

        var result = await _aiSuggestions.DraftNewsletterAsync(topic.Trim(), await _db.AgentUsers.AsNoTracking().Where(a => a.Id == AgentId).Select(a => a.BusinessType).FirstOrDefaultAsync());
        // 683 (audit 2026-11-26, DAT-4): a failed draft was always given back, the ones the AI service ran and billed
        // included. After the day's first few, one that may have been billed uses a draft, and the adviser is told so.
        var failedDraft = string.IsNullOrWhiteSpace(result.BodyHtml);
        if (failedDraft && await IPRO.Business.Services.AiDraftAllowance.FailedAsync(_db, AgentId, result.Failure, result.InputTokens, result.OutputTokens, DateTime.UtcNow, allowance.Day))
        {
            return Json(new { success = false, error = IPRO.Business.Services.AiDraftAllowance.CountedFailureMessage("newsletter") });
        }
        // 678 (audit F-4): recorded for the adviser and for the platform; 679: a call nothing answered gives its draft back.
        if (!failedDraft) await IPRO.Business.Services.AiDraftAllowance.FinishAsync(_db, AgentId, result.InputTokens, result.OutputTokens, DateTime.UtcNow, allowance.Day);

        if (string.IsNullOrWhiteSpace(result.BodyHtml))
        {
            return Json(new { success = false, error = "AI drafting isn't available right now — try again in a moment, or write the newsletter yourself." });
        }

        return Json(new { success = true, subject = result.Subject ?? "", body = result.BodyHtml });
    }

    public async Task<IActionResult> Edit(int id)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        var nl = await _newsletters.GetByIdAsync(id);
        if (nl == null || nl.AgentUserId != AgentId) return NotFound();

        await LoadNewsletterContextAsync();
        ViewBag.Articles = await _newsletters.GetArticlesAsync(id);
        // 683 (audit 2026-11-26, W05-26): no recipient list here. Every recipient of every send was loaded for a page
        // that never shows them (the totals come from SendSummary).
        ViewBag.SendSummary = await NewsletterSendSummary.ForAsync(_db, id, AgentId);   // 683 (W05-25)
        ViewBag.AvailableArticles = await _db.Articles
            .Where(a => a.AgentUserId == AgentId)
            .OrderByDescending(a => a.UpdatedAt)
            .ToListAsync();
        return View(nl);
    }
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(NewsLetter model)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        var existing = await _newsletters.GetByIdAsync(model.Id);
        if (existing == null || existing.AgentUserId != AgentId) return NotFound();

        PrepareNewsletterForValidation(model);
        ValidateNewsletter(model);
        if (!ModelState.IsValid)
        {
            await LoadNewsletterContextAsync();
            ViewBag.Articles = await _newsletters.GetArticlesAsync(model.Id);
            ViewBag.SendSummary = await NewsletterSendSummary.ForAsync(_db, model.Id, AgentId);   // 683 (W05-25)
            return View(model);
        }

        existing.Subject = model.Subject;
        existing.HtmlBody = model.HtmlBody;
        existing.TextBody = model.TextBody;
        existing.BannerUrl = model.BannerUrl;
        existing.Edition = model.Edition?.Trim();
        await _newsletters.UpdateAsync(existing);
        TempData["Success"] = "Newsletter updated.";
        return RedirectToAction(nameof(Preview), new { id = existing.Id });
    }
    public async Task<IActionResult> Preview(int id)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        var nl = await _newsletters.GetByIdAsync(id);
        if (nl == null || nl.AgentUserId != AgentId) return NotFound();

        await LoadNewsletterContextAsync();
        var previewArticles = await _newsletters.GetArticlesAsync(id);
        ViewBag.Articles = previewArticles;
        ViewBag.SidebarCtas = NewsLetterSidebarCtas.FromJson(nl.SidebarCtasJson);
        var previewAgent = await _uow.AgentUsers.GetByIdAsync(AgentId);
        // 552: the preview shows the address the newsletter will show (the live custom domain when there is one).
        ViewBag.WrappedHtmlBody = previewAgent == null ? nl.HtmlBody : NewsletterHtmlComposer.Wrap(nl, previewAgent, GetBrowserPreviewBaseUrl(), previewArticles, (List<NewsLetterCta>)ViewBag.SidebarCtas,
            await AgentSiteAddress.HostAsync(_db, previewAgent.Id, previewAgent.DomainName));
        var sends = (await _newsletters.GetSendsAsync(id)).OrderByDescending(s => s.ScheduledAt).ToList();
        ViewBag.Sends = sends;
        // 683 (W05-03): a send that failed or stopped part-way says so in its own row (the newest sends only).
        var sendNotes = new Dictionary<int, string>();
        foreach (var ended in sends.OrderByDescending(s => s.Id).Take(SendProgress.MostWatched))
        {
            if (await EndedSendNoteAsync(ended) is { } note) sendNotes[ended.Id] = note;
        }
        ViewBag.SendNotes = sendNotes;
        ViewBag.Recipients = sends.Any()
            ? await _newsletters.GetRecipientsForSendAsync(sends.First().Id)
            : Enumerable.Empty<NewsLetterRecipient>();
        return View(nl);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Duplicate(int id)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        var copy = await _newsletters.DuplicateAsync(id, AgentId);
        if (copy == null) return NotFound();

        TempData["Success"] = "Newsletter copied as a new reusable draft.";
        return RedirectToAction(nameof(Edit), new { id = copy.Id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelSend(int id, int newsletterId)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        var cancelled = await _newsletters.CancelSendAsync(id, AgentId);
        TempData[cancelled ? "Success" : "Error"] =
            cancelled ? "Scheduled newsletter send cancelled." : "Scheduled newsletter send could not be cancelled.";
        return RedirectToAction(nameof(Preview), new { id = newsletterId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SendTest(int id)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        var nl = await _newsletters.GetByIdAsync(id);
        if (nl == null || nl.AgentUserId != AgentId) return NotFound();

        var agent = await _uow.AgentUsers.GetByIdAsync(AgentId);
        if (agent == null || string.IsNullOrWhiteSpace(agent.Email))
        {
            TempData["Error"] = "Your agent profile does not have an email address for test sends.";
            return RedirectToAction(nameof(Preview), new { id });
        }

        // 683 (W05-13): ten an hour for the account, whichever newsletter they are of.
        if (!await AdviserSendAllowances.TryTakeAsync(_db, AgentId, AdviserSendAllowances.NewsletterTest,
                TimeSpan.Zero, AdviserSendAllowances.NewsletterTestsAnHour, TimeSpan.FromHours(1), DateTime.UtcNow))
        {
            TempData["Error"] = $"You have sent {AdviserSendAllowances.NewsletterTestsAnHour} test emails in the last hour. Please try again later.";
            return RedirectToAction(nameof(Preview), new { id });
        }

        var testSendArticles = await _newsletters.GetArticlesAsync(id);
        var testSendCtas = NewsLetterSidebarCtas.FromJson(nl.SidebarCtasJson);
        var testSendSiteHost = await AgentSiteAddress.HostAsync(_db, agent.Id, agent.DomainName);   // 552
        var htmlBody = $"""
            <div style="margin-bottom:16px;padding:12px 14px;background:#eff6ff;border:1px solid #bfdbfe;border-radius:8px;color:#1e3a8a;font-family:Arial,sans-serif;">
              <strong>Test send:</strong> This preview was sent only to you. No clients received it.
            </div>
            {NewsletterHtmlComposer.Wrap(nl, agent, IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(_configuration), testSendArticles, testSendCtas, testSendSiteHost)}
            """;
        var result = await _email.SendDetailedAsync(
            agent.Email,
            $"{agent.FirstName} {agent.LastName}".Trim(),
            $"[TEST] {AdviserSender.Subject(agent, nl.Subject)}",   // 530: the subject the clients will see
            htmlBody,
            nl.TextBody);

        TempData[result.Success ? "Success" : "Error"] = result.Success
            ? $"Test newsletter sent to {agent.Email}."
            : result.Message;
        return RedirectToAction(nameof(Preview), new { id });
    }

    // 696: the address the unsubscribe pages name. A contact deleted more than 30 days ago leaves the row with a
    // placeholder ("deleted-123@deleted.invalid"), which was printed to the person as their address; the page then
    // says "This address".
    internal static string ShownAddress(string? email) =>
        string.IsNullOrWhiteSpace(email) || email.Trim().EndsWith("@deleted.invalid", StringComparison.OrdinalIgnoreCase) ? string.Empty : email.Trim();

    // EML-1 (audit 2026-11-26): opening the link changes nothing. The mail gateways many firms run open every link
    // in an incoming email to check it, and each such visit used to opt a real client out of all email and tell the
    // adviser so. 678 (D-6) closed that for the preferences page; this older link, the one in every newsletter and
    // series footer, was missed. The page asks once: one button, and that press (the POST below) is the unsubscribe.
    [AllowAnonymous, HttpGet]
    public async Task<IActionResult> Unsubscribe(string token)
    {
        ViewBag.Success = false;
        var trimmedToken = token?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedToken)) return View();

        Client? client = null;
        string? email = null;
        int? agentId = null;
        var recipient = await _db.NewsLetterRecipients.AsNoTracking().FirstOrDefaultAsync(r => r.UnsubscribeToken == trimmedToken);
        if (recipient != null)
        {
            email = recipient.Email;
            if (recipient.ClientId.HasValue) client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == recipient.ClientId.Value);
            agentId = client?.AgentUserId
                ?? await _db.NewsLetters.Where(n => n.Id == recipient.NewsLetterId).Select(n => (int?)n.AgentUserId).FirstOrDefaultAsync();
        }
        else
        {
            var enrollment = await _db.DripCampaignEnrollments.AsNoTracking().FirstOrDefaultAsync(e => e.UnsubscribeToken == trimmedToken);
            if (enrollment == null) return View();   // not a link we sent
            client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == enrollment.ClientId);
            agentId = enrollment.AgentUserId;
        }

        // Already opted out: straight to the page with the way back (543). That changes nothing either.
        if (client?.EmailOptOutAt != null)
            return Redirect(_consent.BuildPreferencesUrl(await _consent.GetOrCreateTokenAsync(client)));

        ViewBag.Ask = true;
        ViewBag.Email = client?.Email ?? ShownAddress(email);
        ViewBag.Business = agentId.HasValue
            ? AdviserSender.BusinessName(await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId.Value))
            : string.Empty;
        return View();
    }

    // The press of that one button, and a mail provider's own one-click signal (RFC 8058: a POST to the same address,
    // from the provider, with no session and so no antiforgery token; the link's token is the authorisation).
    [AllowAnonymous, HttpPost, ActionName(nameof(Unsubscribe)), IgnoreAntiforgeryToken]
    public async Task<IActionResult> UnsubscribeNow(string token)
    {
        var trimmedToken = token?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedToken))
        {
            ViewBag.Success = false;
            return View(nameof(Unsubscribe));
        }

        var recipient = (await _uow.NewsLetterRecipients.FindAsync(r => r.UnsubscribeToken == trimmedToken)).FirstOrDefault();
        if (recipient != null)
        {
            recipient.Status = NewsLetterRecipientStatus.Unsubscribed;
            recipient.LastEvent = "unsubscribe";
            recipient.UpdatedAt = DateTime.UtcNow;
            // 696: no repository Update here. The row is tracked, so the three values above are what is written; the
            // Update call marked EVERY column modified, and a delivery or open report that landed between the read
            // and the save was written over with what this request had read (the 493 rule).

            var business = string.Empty;
            Client? unsubscribed = null;
            if (recipient.ClientId.HasValue)
            {
                var client = await _uow.Clients.GetByIdAsync(recipient.ClientId.Value);
                if (client != null)
                {
                    // Clicking unsubscribe in a newsletter is a person saying "stop", not "send me
                    // the cards and letters instead". This used to set IsNewsletterSubscribed only,
                    // which is what made the promise in Client.cs untrue.
                    await _consent.SuppressAllAsync(client, "newsletter-footer-link");
                    business = AdviserSender.BusinessName(await _uow.AgentUsers.GetByIdAsync(client.AgentUserId));
                    unsubscribed = client;
                }
            }

            // 683 (W05-05): the contact has been deleted (the row has no client any more). The page below still
            // says "you have been unsubscribed", and nothing recorded it: restore the contact, or add the address
            // again, and they were mailed. The address is remembered for the adviser exactly as a deleted
            // contact's opt-out is, and a contact of theirs who has that address again is opted out now. After
            // the bin's 30 days the row keeps no address, and there is nothing left to remember.
            int? keptForAdviser = null;
            if (unsubscribed == null && !string.IsNullOrWhiteSpace(recipient.Email)
                && !recipient.Email.EndsWith("@deleted.invalid", StringComparison.OrdinalIgnoreCase))
            {
                var newsletterId = recipient.NewsLetterId;
                var ownerId = await _db.NewsLetters.AsNoTracking().Where(n => n.Id == newsletterId).Select(n => (int?)n.AgentUserId).FirstOrDefaultAsync();
                if (ownerId is int adviserId)
                {
                    business = AdviserSender.BusinessName(await _uow.AgentUsers.GetByIdAsync(adviserId));
                    await ContactOptOuts.RememberAddressAsync(_db, adviserId, recipient.Email, DateTime.UtcNow, "newsletter-footer-link");
                    keptForAdviser = adviserId;
                }
            }

            try
            {
                await _uow.SaveChangesAsync();
            }
            catch (DbUpdateException) when (keptForAdviser != null)
            {
                // Two presses at once (the person, and their mail app's own request) both remembered the address;
                // the second insert is refused by the unique key. The first one holds: drop ours and save the rest.
                foreach (var entry in _db.ChangeTracker.Entries<ContactEmailSuppression>().Where(e => e.State == EntityState.Added).ToList())
                    entry.State = EntityState.Detached;
                await _uow.SaveChangesAsync();
            }

            // After the save above (the service saves on its own): a contact of that adviser who has the address
            // again is opted out now. Found by the address as written; another spelling of the same mailbox is
            // caught by the remembered address when it is next added or imported.
            if (keptForAdviser is int keptFor)
            {
                var sentTo = recipient.Email;
                var again = await _db.Clients.Where(c => c.AgentUserId == keptFor && c.Email == sentTo && c.EmailOptOutAt == null).ToListAsync();
                foreach (var contact in again) await _consent.SuppressAllAsync(contact, "newsletter-footer-link");
            }
            var preferences = await PreferencesPageAsync(unsubscribed);
            if (preferences != null) return preferences;
            ViewBag.Success = true;
            ViewBag.Email = ShownAddress(recipient.Email);
            ViewBag.Channel = "newsletter";
            ViewBag.Business = business;   // 533: the page names the adviser's business, not "IPRO"
            return View();
        }

        var enrollment = await _db.DripCampaignEnrollments.FirstOrDefaultAsync(e => e.UnsubscribeToken == trimmedToken);
        if (enrollment != null)
        {
            // 696: only an enrolment that could still send is cancelled. A finished one read "Cancelled" after the
            // person pressed Unsubscribe in its last email, and a stopped one had its date moved.
            if (enrollment.Status == DripCampaignEnrollmentStatus.Active || enrollment.Status == DripCampaignEnrollmentStatus.Failed)
            {
                enrollment.Status = DripCampaignEnrollmentStatus.Cancelled;
                enrollment.CancelledAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
            }

            var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == enrollment.ClientId);
            // Cancelling the one enrollment was all this did. Someone who clicks unsubscribe in a
            // drip email is asking to stop hearing from this adviser, not to be moved onto their
            // newsletter -- the same reading the one-click header path already takes.
            if (client != null) await _consent.SuppressAllAsync(client, "drip-footer-link");
            var preferences = await PreferencesPageAsync(client);
            if (preferences != null) return preferences;

            ViewBag.Success = true;
            ViewBag.Email = client?.Email ?? string.Empty;
            ViewBag.Channel = "series";
            ViewBag.Business = AdviserSender.BusinessName(await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == enrollment.AgentUserId));
            return View();
        }

        ViewBag.Success = false;
        return View();
    }

    // 543 (2026-10-03): a person who clicks a newsletter's or a series' unsubscribe link lands on the
    // email preferences page -- the page every other client email links to -- which confirms the
    // unsubscribe and offers the way back: birthday and anniversary greetings only, or resubscribe to
    // everything. This page offered neither, so a client who clicked by mistake was stuck (the owner,
    // testing his own newsletter). The unsubscribe has already taken full effect above, and the
    // preferences page never suppresses a client who is already suppressed. Only a person is sent on
    // (EML-1: the press of the page's button, which posts "confirm"): a mail provider's one-click POST
    // keeps its plain 200.
    private async Task<IActionResult?> PreferencesPageAsync(Client? client)
    {
        if (client == null || !PressedByAPerson()) return null;
        return Redirect(_consent.BuildPreferencesUrl(await _consent.GetOrCreateTokenAsync(client)));
    }

    private bool PressedByAPerson() => Request.HasFormContentType && Request.Form.ContainsKey("confirm");

    public async Task<IActionResult> Send(int id)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        var nl = await _newsletters.GetByIdAsync(id);
        if (nl == null || nl.AgentUserId != AgentId) return NotFound();

        await LoadSendContextAsync();
        return View(new NewsLetterSendViewModel
        {
            NewsLetterId = nl.Id,
            Subject = nl.Subject,
            SendNow = true,
            ScheduledAt = ViewBag.AgentNow is DateTime now ? now.AddMinutes(5) : DateTime.Now.AddMinutes(5)
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Send(NewsLetterSendViewModel model)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        var nl = await _newsletters.GetByIdAsync(model.NewsLetterId);
        if (nl == null || nl.AgentUserId != AgentId) return NotFound();

        model.Subject = nl.Subject;
        ValidateSendRequest(model);
        // 683 (W05-02): a send that would reach nobody is said here, before anything is made.
        var audienceNow = ModelState.IsValid && model.SendNow ? await CountAudienceAsync(model) : 0;
        if (ModelState.IsValid && model.SendNow && audienceNow == 0)
            ModelState.AddModelError(NewsletterSendRules.AudienceField, NewsletterSendRules.Nobody);
        if (!ModelState.IsValid)
        {
            await LoadSendContextAsync();
            return View(model);
        }

        // 683 (audit 2026-11-26, W05-03): "send now" is a send that is due now. It used to be mailed inside this
        // request (the whole list while the browser waited; past about four minutes Azure cuts the page off with an
        // error although the mailing goes on). The minutely dispatch job takes it, as it takes every scheduled send.
        // The time is taken in UTC as it is: turned into the adviser's clock and back, "now" could land an hour away
        // in the hour the clocks go back, and a send that is not yet due is not taken.
        var agentTimeZone = await GetAgentTimeZoneAsync();
        var localSendAt = model.SendNow
            ? AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, agentTimeZone)
            : model.ScheduledAt!.Value;

        var scheduled = await _newsletters.TryScheduleSendAsync(
            model.NewsLetterId,
            AgentId,
            model.SendNow ? DateTime.UtcNow : AgentTimeZoneHelper.ToUtc(localSendAt, agentTimeZone),
            model.AudienceType,
            model.ClientCategoryId,
            model.ClientId);
        // 683 (L01-02): a second press of Confirm Send (or the same send asked for again within ten minutes).
        if (scheduled.Repeat)
        {
            TempData["Error"] = IPRO.Business.Services.NewsLetterService.RepeatMessage;
            return RedirectToAction(nameof(Preview), new { id = model.NewsLetterId });
        }
        var send = scheduled.Send;

        if (send != null && model.SendNow)
        {
            // 683 (W05-03): said at once, with how many it is going to. The result (sent, failed, still to go) is
            // read from the send's own record by the newsletter's page as it completes (SendStatus, below).
            TempData["Success"] = SendProgress.Started("newsletter", audienceNow, "subscriber", "subscribers");
            return RedirectToAction(nameof(Preview), new { id = model.NewsLetterId });
        }

        TempData[send == null ? "Error" : "Success"] = send == null
            ? "Newsletter could not be scheduled."
            : $"Newsletter send scheduled for {localSendAt:MMM d, yyyy h:mm tt} {GetShortTimeZoneLabel(agentTimeZone)}.";
        return RedirectToAction(nameof(Preview), new { id = model.NewsLetterId });
    }

    // 683 (audit 2026-11-26, W05-03): what the newsletter's page asks every few seconds while one of its sends is
    // under way (wwwroot/js/send-progress.js). "Send now" no longer waits for the mailing, so the result is read
    // here from the send's own rows: sent, failed and still to go while it runs, and its outcome once it has ended
    // (the page then draws itself again). Only this adviser's newsletter, and only its newest sends.
    [HttpGet]
    public async Task<IActionResult> SendStatus(int id)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        var agentId = AgentId;
        if (!await _db.NewsLetters.AsNoTracking().AnyAsync(n => n.Id == id && n.AgentUserId == agentId)) return NotFound();

        var now = DateTime.UtcNow;
        var sends = await _db.NewsLetterSends.AsNoTracking()
            .Where(s => s.NewsLetterId == id && s.AgentUserId == agentId)
            .OrderByDescending(s => s.Id)
            .Take(SendProgress.MostWatched)
            .ToListAsync();

        var answer = new List<object>();
        foreach (var send in sends)
        {
            if (!SendProgress.IsUnderWay(send.Status.ToString(), send.ScheduledAt, now))
            {
                // A send scheduled for later is neither under way nor ended: the page does not watch it.
                if (send.Status != NewsLetterSendStatus.Scheduled)
                    answer.Add(new { id = send.Id, state = SendProgress.Done, text = await EndedSendNoteAsync(send) ?? NewsletterSendRules.Outcome(send).Text });
                continue;
            }

            var sendId = send.Id;
            var byStatus = await _db.NewsLetterRecipients.AsNoTracking()
                .Where(r => r.NewsLetterSendId == sendId)
                .GroupBy(r => r.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToListAsync();
            var stillToGo = byStatus.Where(x => x.Status == NewsLetterRecipientStatus.Queued).Sum(x => x.Count);
            var failed = byStatus.Where(x => x.Status is NewsLetterRecipientStatus.Failed or NewsLetterRecipientStatus.Bounced or NewsLetterRecipientStatus.Dropped).Sum(x => x.Count);
            var sent = byStatus.Sum(x => x.Count) - stillToGo - failed;
            answer.Add(new
            {
                id = send.Id,
                state = SendProgress.Waiting,
                text = SendProgress.Line(sent, failed, stillToGo, paused: send.Status == NewsLetterSendStatus.Scheduled)
            });
        }

        return Json(new { sends = answer });
    }

    // 683 (W05-03): the sentence under an ended send that did not simply go to everyone, or null. A send that
    // stopped part-way (its run died three times and it was retired as Failed) says how many had already been
    // emailed, counted from its recipient rows: the send's own total is only written when a run ends properly.
    private async Task<string?> EndedSendNoteAsync(NewsLetterSend send)
    {
        switch (send.Status)
        {
            case NewsLetterSendStatus.Failed:
                var sendId = send.Id;
                var rows = await _db.NewsLetterRecipients.AsNoTracking().CountAsync(r => r.NewsLetterSendId == sendId);
                var emailed = await _db.NewsLetterRecipients.AsNoTracking().CountAsync(r => r.NewsLetterSendId == sendId && r.SentAt != null);
                return emailed == 0
                    ? "This send could not be completed and nobody was emailed."
                    : $"This send stopped before it finished: {emailed} of {rows} were emailed. Email Activity shows who was not; check it before sending again.";
            case NewsLetterSendStatus.Cancelled when send.TotalRecipients > 0:
            case NewsLetterSendStatus.Sent when send.TotalSent < send.TotalRecipients:
                return NewsletterSendRules.Outcome(send).Text;
            default:
                return null;
        }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Schedule(int id, DateTime scheduledAt)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;

        var nl = await _newsletters.GetByIdAsync(id);
        if (nl == null || nl.AgentUserId != AgentId) return NotFound();

        var agentTimeZone = await GetAgentTimeZoneAsync();
        // 683 (audit 2026-11-26, W05-16): no date (read as the year 1) or a time gone by was due at once and sent.
        if (!AgentTimeZoneHelper.IsLaterThanNow(scheduledAt, agentTimeZone, DateTime.UtcNow))
        {
            TempData["Error"] = AgentTimeZoneHelper.ChooseALaterTime;
            return RedirectToAction(nameof(Preview), new { id });
        }
        var scheduled = await _newsletters.TryScheduleSendAsync(id, AgentId, AgentTimeZoneHelper.ToUtc(scheduledAt, agentTimeZone));
        if (scheduled.Repeat)   // 683 (L01-02)
        {
            TempData["Error"] = IPRO.Business.Services.NewsLetterService.RepeatMessage;
            return RedirectToAction(nameof(Preview), new { id });
        }
        var send = scheduled.Send;
        TempData["Success"] = send == null
            ? "Newsletter could not be scheduled."
            : $"Newsletter send scheduled for {scheduledAt:MMM d, yyyy h:mm tt} {GetShortTimeZoneLabel(agentTimeZone)}.";
        return RedirectToAction(nameof(Preview), new { id });
    }
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddArticle(NewsLetterArticle article)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;
        var owned = await _newsletters.GetByIdAsync(article.NewsLetterId);
        if (owned == null || owned.AgentUserId != AgentId) return NotFound();

        var existing = await _newsletters.GetArticlesAsync(owned.Id);
        // 588: the article is the three fields a person types. Adding the posted record itself also added
        // whatever the request named around it: a newsletter in another adviser's account, an account.
        await _newsletters.AddArticleAsync(new NewsLetterArticle
        {
            NewsLetterId = owned.Id,
            Title = article.Title ?? string.Empty,
            Content = HtmlContentSanitizer.Sanitize(article.Content ?? string.Empty),
            ImageUrl = NormalizeUrl(article.ImageUrl),
            SortOrder = existing.Count()
        });
        TempData["Success"] = "Article added.";
        return RedirectToAction(nameof(Edit), new { id = owned.Id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddArticleFromLibrary(int newsletterId, int articleId)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;
        var owned = await _newsletters.GetByIdAsync(newsletterId);
        if (owned == null || owned.AgentUserId != AgentId) return NotFound();

        var source = await _db.Articles.FirstOrDefaultAsync(a => a.Id == articleId && a.AgentUserId == AgentId);
        if (source == null) return NotFound();

        var existing = await _newsletters.GetArticlesAsync(newsletterId);
        await _newsletters.AddArticleAsync(new NewsLetterArticle
        {
            NewsLetterId = newsletterId,
            Title = source.Title,
            Content = HtmlContentSanitizer.Sanitize(source.Content),
            ImageUrl = NormalizeUrl(source.ImageUrl),
            SortOrder = existing.Count()
        });
        TempData["Success"] = $"\"{source.Title}\" added from your Articles library.";
        return RedirectToAction(nameof(Edit), new { id = newsletterId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteArticle(int id, int newsletterId)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;
        var owned = await _newsletters.GetByIdAsync(newsletterId);
        if (owned == null || owned.AgentUserId != AgentId) return NotFound();

        var articleOwned = (await _newsletters.GetArticlesAsync(newsletterId)).Any(a => a.Id == id);
        if (articleOwned) await _newsletters.RemoveArticleAsync(id);
        TempData["Success"] = "Article removed.";
        return RedirectToAction(nameof(Edit), new { id = newsletterId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddSidebarCta(int newsletterId, string label, string url)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;
        var nl = await _newsletters.GetByIdAsync(newsletterId);
        if (nl == null || nl.AgentUserId != AgentId) return NotFound();

        var normalized = NormalizeUrl(url);
        if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(normalized))
        {
            TempData["Error"] = "Enter a label and a complete http or https URL.";
            return RedirectToAction(nameof(Edit), new { id = newsletterId });
        }
        var ctas = NewsLetterSidebarCtas.FromJson(nl.SidebarCtasJson);
        ctas.Add(new NewsLetterCta { Label = label.Trim(), Url = normalized, SortOrder = ctas.Count });
        nl.SidebarCtasJson = NewsLetterSidebarCtas.ToJson(ctas);
        await _newsletters.UpdateAsync(nl);
        TempData["Success"] = "Sidebar button added.";
        return RedirectToAction(nameof(Edit), new { id = newsletterId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteSidebarCta(int newsletterId, string ctaId)
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;
        var nl = await _newsletters.GetByIdAsync(newsletterId);
        if (nl == null || nl.AgentUserId != AgentId) return NotFound();

        var ctas = NewsLetterSidebarCtas.FromJson(nl.SidebarCtasJson);
        ctas.RemoveAll(c => c.Id == ctaId);
        nl.SidebarCtasJson = NewsLetterSidebarCtas.ToJson(ctas);
        await _newsletters.UpdateAsync(nl);
        TempData["Success"] = "Sidebar button removed.";
        return RedirectToAction(nameof(Edit), new { id = newsletterId });
    }

    private static string NormalizeUrl(string? value)
    {
        value = value?.Trim() ?? string.Empty;
        // 665: "/\other-site" leaves the site as "//other-site" does.
        if (value.StartsWith('/'))
        {
            return IPRO.Entities.SitePaths.IsOwnPage(value) ? value : string.Empty;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.ToString()
            : string.Empty;
    }
    public async Task<IActionResult> Subscribers()
    {
        var gate = await RequireNewsletterAccessAsync();
        if (gate != null) return gate;
        await LoadAgentTimeZoneAsync();   // 639: the dates on the page
        return View(await _clients.GetNewsletterSubscribersAsync(AgentId));
    }

    internal static bool SendGridTimestampIsFresh(string? timestamp, DateTimeOffset now) =>
        long.TryParse(timestamp, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
        && Math.Abs(now.ToUnixTimeSeconds() - seconds) <= 600;

    // The custom arg each sender tags its outgoing mail with, and the entity kind it maps to.
    // Newsletters and drip campaigns are handled separately above because they have their own
    // recorder on NewsLetterService that predates this table.
    private static readonly (string CustomArg, string EntityKind)[] TrackedRecipientArgs =
    {
        ("ecard_recipient_id", "ecard"),
        ("eletter_recipient_id", "eletter"),
        ("poll_recipient_id", "poll"),
        ("dyk_queue_item_id", "didyouknow")
    };

    public const int SendGridEventsMostBytes = 1_000_000;

    // 683 (W05-14): anyone can post here, and the whole body (up to the server's 30 MB) was read into memory BEFORE
    // the three checks that need no body: is a key configured, are the two headers there, is the time fresh. They
    // now come first, and the body has a size (a real batch of events is a few hundred KB at most). The endpoint
    // itself stays: it is the way back to SendGrid's event format, unused while the provider is Azure.
    [AllowAnonymous]
    [HttpPost]
    [IgnoreAntiforgeryToken]
    [RequestSizeLimit(SendGridEventsMostBytes)]
    public async Task<IActionResult> SendGridEvents()
    {
        var publicKey = _configuration["Email:SendGridEventWebhookPublicKey"];
        var signature = Request.Headers["X-Twilio-Email-Event-Webhook-Signature"].ToString();
        var timestamp = Request.Headers["X-Twilio-Email-Event-Webhook-Timestamp"].ToString();

        if (string.IsNullOrWhiteSpace(publicKey))
        {
            _logger.LogWarning("Rejected SendGrid event webhook call: Email:SendGridEventWebhookPublicKey is not configured.");
            return Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(signature) || string.IsNullOrWhiteSpace(timestamp))
        {
            _logger.LogWarning("Rejected SendGrid event webhook call: missing signature or timestamp header.");
            return Unauthorized();
        }
        // 663 (audit JOBS-11): the signature covers the time, but the time itself was never looked at, so a notice
        // captured once could be sent again any day. Ten minutes either way, as SendGrid's own guidance allows.
        if (!SendGridTimestampIsFresh(timestamp, DateTimeOffset.UtcNow))
        {
            _logger.LogWarning("Rejected SendGrid event webhook call: timestamp {Timestamp} is not within ten minutes of now.", timestamp);
            return Unauthorized();
        }

        Request.EnableBuffering();
        string rawBody;
        using (var reader = new StreamReader(Request.Body, leaveOpen: true))
        {
            rawBody = await reader.ReadToEndAsync();
        }
        Request.Body.Position = 0;

        bool verified;
        try
        {
            var validator = new SendGrid.Helpers.EventWebhook.RequestValidator();
            var ecdsaKey = validator.ConvertPublicKeyToECDSA(publicKey);
            verified = validator.VerifySignature(ecdsaKey, rawBody, signature, timestamp);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rejected SendGrid event webhook call: signature verification threw.");
            verified = false;
        }

        if (!verified)
        {
            _logger.LogWarning("Rejected SendGrid event webhook call: signature did not verify.");
            return Unauthorized();
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawBody);
        }
        catch (JsonException)
        {
            return BadRequest();
        }

        using (document)
        {
            var events = document.RootElement;
            if (events.ValueKind != JsonValueKind.Array)
            {
                return BadRequest();
            }

            var consentEventFailed = false;

            foreach (var item in events.EnumerateArray())
            {
                // Read the event name OUTSIDE the guard: the catch has to know whether what just
                // failed was a consent instruction, and it cannot ask afterwards (H8).
                string eventNameForClassification;
                try { eventNameForClassification = ReadString(item, "event"); }
                catch { eventNameForClassification = string.Empty; }

                // JOBS-6 (fixed 2026-08-20): one malformed event used to throw and fail the WHOLE
                // request -- SendGrid then retried the entire batch (duplicating everything before
                // the bad event) or eventually gave up (losing everything after it). Each event
                // now sinks or swims alone.
                //
                // H8 (fixed 2026-08-27): "sinks alone" was applied to EVERY event, including the
                // three that carry a legal instruction. Every path that suppresses a client runs
                // inside this try, so a database hiccup while recording an unsubscribe or a spam
                // complaint was caught, logged, and answered 200 -- and 200 tells SendGrid the
                // event is recorded and must never be sent again. The opt-out was gone with no
                // way to recover it. Now a failed CONSENT event withholds the acknowledgement so
                // SendGrid redelivers; ordinary delivery events still sink alone exactly as
                // before. The cost is duplicated statistics on the redelivered batch, which is
                // recoverable -- a lost opt-out is not.
                try
                {
                var eventName = ReadString(item, "event");
                var providerMessageId = ReadString(item, "sg_message_id");
                var reason = ReadString(item, "reason");
                if (string.IsNullOrWhiteSpace(reason))
                {
                    reason = ReadString(item, "response");
                }
                var occurredAt = ReadUnixTimestamp(item, "timestamp") ?? DateTime.UtcNow;

                var recipientId = ReadCustomInt(item, "newsletter_recipient_id");
                if (recipientId > 0)
                {
                    await _newsletters.RecordRecipientEventAsync(recipientId, eventName, providerMessageId, reason, occurredAt);
                    continue;
                }

                var dripStepSendId = ReadCustomInt(item, "drip_step_send_id");
                if (dripStepSendId > 0)
                {
                    await _newsletters.RecordDripStepEventAsync(dripStepSendId, eventName, providerMessageId, reason, occurredAt);
                    continue;
                }

                // Every other sender. Until 2026-08-08 this fell off the end of the loop: E-Cards,
                // E-Letters and Polls had been tagging their recipient ids since they were built,
                // and every event for them was silently discarded here. Adding a sender means
                // tagging it in its dispatcher and adding one line to this table -- nothing else.
                foreach (var (customArg, entityKind) in TrackedRecipientArgs)
                {
                    var trackedId = ReadCustomInt(item, customArg);
                    if (trackedId <= 0) continue;

                    await _deliveryTracker.RecordAsync(entityKind, trackedId, eventName, providerMessageId, reason, occurredAt);
                    break;
                }
                }
                catch (Exception ex)
                {
                    if (IsConsentEvent(eventNameForClassification))
                    {
                        consentEventFailed = true;
                        _logger.LogError(ex,
                            "SendGrid webhook: a CONSENT event ({Event}) could not be processed. Withholding the " +
                            "acknowledgement so SendGrid redelivers -- this batch will arrive again and its " +
                            "delivery statistics may duplicate. That is the deliberate trade: a lost opt-out " +
                            "cannot be recovered.", eventNameForClassification);
                    }
                    else
                    {
                        _logger.LogError(ex, "SendGrid webhook: one event in the batch could not be processed and was skipped.");
                    }
                }
            }

            if (!ShouldAcknowledge(consentEventFailed))
            {
                // 503, not 500: this is "try me again", not "this request was malformed".
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }

        return Ok();
    }

    // The three SendGrid events that carry an instruction in law -- stop mailing this person --
    // rather than a delivery statistic. A spam complaint and an unsubscribe are the same
    // instruction; group_unsubscribe is the one-click header carried by every card, letter and
    // newsletter. Kept beside the webhook that branches on it so the pair cannot drift.
    internal static bool IsConsentEvent(string? eventName) =>
        eventName is not null &&
        (eventName.Equals("unsubscribe", StringComparison.OrdinalIgnoreCase) ||
         eventName.Equals("group_unsubscribe", StringComparison.OrdinalIgnoreCase) ||
         eventName.Equals("spamreport", StringComparison.OrdinalIgnoreCase));

    // The webhook's whole contract with SendGrid: 200 means "recorded -- never send it again".
    // Only an unprocessed CONSENT event may withhold it.
    internal static bool ShouldAcknowledge(bool consentEventFailed) => !consentEventFailed;

    // The in-browser preview is viewed on whatever host the adviser is signed in on, so its media
    // links may follow that host. Email bodies must not (LB-1 sibling, 492): test sends and every
    // dispatcher build from WebAppUrlHelper, the canonical base, because the mail outlives the request.
    private string GetBrowserPreviewBaseUrl() => $"{Request.Scheme}://{Request.Host}";

    // 683 (audit 2026-11-26, W05-26): the subscribers are counted by the database. Every subscriber's whole row was
    // loaded to count them, on each newsletter page. Same rule as ClientService.GetNewsletterSubscribersAsync.
    private async Task LoadNewsletterContextAsync()
    {
        var agentId = AgentId;
        ViewBag.SubscriberCount = await _db.Clients.CountAsync(c => c.AgentUserId == agentId && c.IsNewsletterSubscribed && c.EmailOptOutAt == null);
        await LoadAgentTimeZoneAsync();
    }

    // Everything the Create page needs beyond the newsletter itself, on every path that shows it (Create, a template,
    // a refused post).
    private async Task LoadTemplatePickerAsync()
    {
        ViewBag.NewsletterTemplates = await _db.NewsLetterTemplates
            .Where(t => t.IsActive)
            .OrderBy(t => t.SortOrder)
            .ThenBy(t => t.Name)
            .ToListAsync();
        // 683 (audit 2026-11-26, W05-24): set only by Create, so "Draft with AI" showed the upgrade prompt to an
        // adviser whose plan includes it when the page came from a template or back from a refused post.
        ViewBag.AiAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.AiDailyAssistant);
    }

    private async Task LoadSendContextAsync()
    {
        await LoadNewsletterContextAsync();
        ViewBag.AccountTypes = (await _uow.ClientCategories.FindAsync(c => c.AgentUserId == AgentId))
            .OrderBy(c => c.Name)
            .ToList();
        ViewBag.Clients = (await _uow.Clients.FindAsync(c => c.AgentUserId == AgentId && !string.IsNullOrWhiteSpace(c.Email)))
            .OrderBy(c => c.LastName)
            .ThenBy(c => c.FirstName)
            .ToList();
        // 683 (W05-02): who a send can actually reach, so the page offers only that (the dispatcher's own rule).
        var onTheList = await NewsletterListQuery().Select(c => new { c.Id, Groups = c.Categories.Select(g => g.Id).ToList() }).ToListAsync();
        ViewBag.NewsletterClientIds = onTheList.Select(c => c.Id).ToHashSet();
        ViewBag.NewsletterGroupCounts = onTheList.SelectMany(c => c.Groups).GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
    }

    // The clients a newsletter may go to: the same rule as NewsLetterDispatcher.GetAudienceClientsAsync.
    private IQueryable<Client> NewsletterListQuery() =>
        _db.Clients.AsNoTracking().Where(c => c.AgentUserId == AgentId && c.IsNewsletterSubscribed && c.EmailOptOutAt == null
                                              && c.Email != null && c.Email.Trim() != "");

    private Task<int> CountAudienceAsync(NewsLetterSendViewModel model) => model.AudienceType switch
    {
        NewsLetterAudienceType.AccountType => NewsletterListQuery().CountAsync(c => c.Categories.Any(g => g.Id == model.ClientCategoryId)),
        NewsLetterAudienceType.IndividualClient => NewsletterListQuery().CountAsync(c => c.Id == model.ClientId),
        _ => NewsletterListQuery().CountAsync()
    };

    private async Task LoadAgentTimeZoneAsync()
    {
        var timeZone = await GetAgentTimeZoneAsync();
        ViewBag.AgentTimeZone = timeZone;
        ViewBag.AgentTimeZoneLabel = GetShortTimeZoneLabel(timeZone);
        ViewBag.AgentNow = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, timeZone);
    }

    private async Task<string> GetAgentTimeZoneAsync()
    {
        var agent = await _uow.AgentUsers.GetByIdAsync(AgentId);
        return AgentTimeZoneHelper.Normalize(agent?.TimeZone);
    }

    private async Task<IActionResult?> RequireNewsletterAccessAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.Newsletters);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }

    private void PrepareNewsletterForValidation(NewsLetter model)
    {
        model.AgentUserId = AgentId;
        model.Subject = model.Subject?.Trim() ?? "";
        model.HtmlBody = model.HtmlBody?.Trim() ?? "";
        model.TextBody = model.TextBody?.Trim() ?? "";
        model.Edition = string.IsNullOrWhiteSpace(model.Edition) ? null : model.Edition.Trim();
        model.BannerUrl = string.IsNullOrWhiteSpace(model.BannerUrl) ? null : model.BannerUrl.Trim();
        if (string.IsNullOrWhiteSpace(model.HtmlBody) && !string.IsNullOrWhiteSpace(model.TextBody))
        {
            model.HtmlBody = ConvertPlainTextToHtml(model.TextBody);
        }
        model.HtmlBody = HtmlContentSanitizer.Sanitize(model.HtmlBody);

        foreach (var key in new[]
        {
            nameof(NewsLetter.HtmlBody),
            nameof(NewsLetter.TextBody),
            nameof(NewsLetter.AgentUser),
            nameof(NewsLetter.Articles),
            nameof(NewsLetter.Sends),
            nameof(NewsLetter.AgentUserId),
            nameof(NewsLetter.Status),
            nameof(NewsLetter.ScheduledAt),
            nameof(NewsLetter.SentAt)
        })
        {
            ModelState.Remove(key);
        }
    }

    private void ValidateNewsletter(NewsLetter model)
    {
        if (string.IsNullOrWhiteSpace(model.Subject))
        {
            ModelState.AddModelError(nameof(NewsLetter.Subject), "Subject line is required.");
        }

        if (string.IsNullOrWhiteSpace(model.HtmlBody) && string.IsNullOrWhiteSpace(model.TextBody))
        {
            ModelState.AddModelError(nameof(NewsLetter.HtmlBody), "Newsletter body or plain text version is required.");
        }
    }

    private void ValidateSendRequest(NewsLetterSendViewModel model)
    {
        // 683 (W05-01): the posted audience must say one thing (NewsletterSendRules says why).
        foreach (var (field, message) in NewsletterSendRules.AudienceProblems(model.AudienceType, model.ClientCategoryId, model.ClientId))
        {
            ModelState.AddModelError(field, message);
        }

        if (!model.SendNow && !model.ScheduledAt.HasValue)
        {
            ModelState.AddModelError(nameof(model.ScheduledAt), "Choose a send date and time.");
        }
    }

    private static string ConvertPlainTextToHtml(string text)
    {
        var paragraphs = text
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.TrimEntries);

        return string.Join(
            Environment.NewLine,
            paragraphs.Select(line =>
                string.IsNullOrWhiteSpace(line)
                    ? "<br>"
                    : $"<p>{WebUtility.HtmlEncode(line)}</p>"));
    }

    private static string ReadString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ToString()
            : string.Empty;
    }

    private static int ReadInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        return int.TryParse(value.ToString(), out var parsed) ? parsed : 0;
    }

    private static int ReadCustomInt(JsonElement element, string name)
    {
        var direct = ReadInt(element, name);
        if (direct > 0) return direct;

        foreach (var containerName in new[] { "custom_args", "unique_args", "smtp-id" })
        {
            if (!element.TryGetProperty(containerName, out var container) || container.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var nested = ReadInt(container, name);
            if (nested > 0) return nested;
        }

        return 0;
    }

    private static DateTime? ReadUnixTimestamp(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
        }

        return long.TryParse(value.ToString(), out var parsed)
            ? DateTimeOffset.FromUnixTimeSeconds(parsed).UtcDateTime
            : null;
    }

    private static string GetShortTimeZoneLabel(string timeZone) => timeZone switch
    {
        "(GMT-06:00) Central Time (US & Canada)" => "Central",
        "(GMT-07:00) Mountain Time (US & Canada)" => "Mountain",
        "(GMT-08:00) Pacific Time (US & Canada)" => "Pacific",
        "(GMT-04:00) Atlantic Time (Canada)" => "Atlantic",
        "(GMT-03:30) Newfoundland" => "Newfoundland",
        // 683 (audit 2026-11-26, D01-06): the three zones with no clock change; without these lines a send
        // scheduled in one of them was said to be at an "Eastern" time.
        AgentLocalTime.SaskatchewanTimeZone => "Saskatchewan time",
        AgentLocalTime.YukonTimeZone => "Yukon time",
        AgentLocalTime.BritishColumbiaTimeZone => "British Columbia time",
        _ => "Eastern"
    };
}
