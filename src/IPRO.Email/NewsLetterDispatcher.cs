using IPRO.Business.Services;
using IPRO.DataAccess.Repositories;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Net;

namespace IPRO.Email;

public class NewsLetterDispatcher
{
    private readonly IUnitOfWork _uow;
    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<NewsLetterDispatcher> _logger;

    public NewsLetterDispatcher(IUnitOfWork uow, IPRODbContext db, IEmailService email, IConfiguration configuration, ILogger<NewsLetterDispatcher> logger)
    {
        _uow = uow;
        _db = db;
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    // Not called from anywhere today, but it is the shape the next person copies, so it obeys the
    // same rule as the job: select the ID ONLY, untracked. Materialising the send row here would put
    // a pre-claim copy in the shared change tracker and the claim inside DispatchSendAsync would be
    // silently written back over.
    public async Task DispatchAsync(int newsletterId)
    {
        var sendId = await _db.NewsLetterSends.AsNoTracking()
            .Where(s => s.NewsLetterId == newsletterId && s.Status == NewsLetterSendStatus.Scheduled)
            .OrderBy(s => s.ScheduledAt)
            .Select(s => (int?)s.Id)
            .FirstOrDefaultAsync();

        if (sendId == null) return;

        await DispatchSendAsync(sendId.Value);
    }

    public async Task DispatchSendAsync(int sendId)
    {
        // CLAIM FIRST, LOAD SECOND -- and for this sender the rule needs BOTH halves, because both
        // callers materialise the row before we are entered: the job iterates tracked send entities,
        // and NewsletterController's "send now" adds and saves the send then dispatches it on the
        // same scoped context. GetByIdAsync is FindAsync, which returns the tracked copy without
        // querying, so a read here would return Status=Scheduled no matter how early the claim ran.
        var heldAttempts = await SendClaims.TryClaimNewsletterSendAsync(_db, sendId, DateTime.UtcNow);
        if (heldAttempts == null) return;
        SendClaims.ForgetTracked<NewsLetterSend>(_db, sendId);

        // Untracked, and every write to this row below goes through a guarded conditional UPDATE.
        // Repository.Update marks EVERY column modified, which on this table would rewrite
        // TotalOpened/TotalClicked from a stale snapshot and undo webhook increments that landed
        // while the blast was running.
        var send = await _db.NewsLetterSends.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sendId);
        if (send == null) return;

        var newsletter = await _uow.NewsLetters.GetByIdAsync(send.NewsLetterId);
        if (newsletter == null)
        {
            // Before the claim this returned with the row still Scheduled. Now it is Sending, so
            // returning would leave it claimed: swept every 15 minutes, three times, before anyone
            // was told about a send that can never work. Retire it on the spot.
            await FailAndReleaseAsync(sendId, heldAttempts.Value, "its newsletter no longer exists");
            return;
        }

        var sendingAgent = await _uow.AgentUsers.GetByIdAsync(newsletter.AgentUserId);
        var articles = await _uow.NewsLetterArticles.FindAsync(a => a.NewsLetterId == newsletter.Id);
        var sidebarCtas = NewsLetterSidebarCtas.FromJson(newsletter.SidebarCtasJson);
        // 552: the adviser's live custom domain in the header and contact line, not the free 247advisers.com address.
        var wrappedHtmlBody = sendingAgent == null ? newsletter.HtmlBody : NewsletterHtmlComposer.Wrap(newsletter, sendingAgent, GetBaseUrl(), articles, sidebarCtas,
            await AgentSiteAddress.HostAsync(_db, sendingAgent.Id, sendingAgent.DomainName));

        // RESUME GATE, ABOVE the audience query. If recipient rows exist this send's audience was
        // settled by an earlier pass, and re-resolving it would do two harmful things: add rows for
        // anyone who joined the target category since, and let the audience-failure branch below
        // stamp Failed over a send that had already delivered hundreds of emails.
        var existing = await _db.NewsLetterRecipients.Where(r => r.NewsLetterSendId == send.Id).ToListAsync();
        List<NewsLetterRecipient> recipients;

        if (existing.Count > 0)
        {
            recipients = existing.Where(r => r.Status == NewsLetterRecipientStatus.Queued).ToList();

            // Consent, re-checked at resume time. The audience query below applies it, but that ran
            // in the earlier pass -- somebody queued then who unsubscribed since must not be mailed
            // now. Same predicate as the audience query, so the two cannot drift.
            var stillConsenting = await _db.Clients
                .Where(c => c.AgentUserId == send.AgentUserId && c.IsNewsletterSubscribed && c.EmailOptOutAt == null)
                .Select(c => c.Id)
                .ToListAsync();
            var consenting = stillConsenting.ToHashSet();

            var withdrawn = recipients.Where(r => r.ClientId == null || !consenting.Contains(r.ClientId.Value)).ToList();
            foreach (var recipient in withdrawn)
            {
                recipient.Status = NewsLetterRecipientStatus.Failed;
                recipient.LastEvent = "suppressed";
                recipient.FailedAt = DateTime.UtcNow;
                recipient.FailureReason = "Recipient unsubscribed before this send could be completed.";
                recipient.UpdatedAt = DateTime.UtcNow;
            }
            if (withdrawn.Count > 0) await _uow.SaveChangesAsync();

            recipients = recipients.Except(withdrawn).ToList();

            _logger.LogInformation(
                "Newsletter send {SendId} resumed after an interrupted run: {Remaining} of {Total} still to mail, {Withdrawn} unsubscribed in the meantime.",
                send.Id, recipients.Count, existing.Count, withdrawn.Count);
        }
        else
        {
            var subscribers = await GetAudienceClientsAsync(send);
            if (subscribers == null)
            {
                // The client or category this send was aimed at has been deleted. Refuse rather than
                // guess: the alternative the code used to take was mailing the agent's whole list.
                // SentAt is deliberately left null -- nothing was sent, and the Sends list reads it
                // as the delivery timestamp.
                await FailAndReleaseAsync(sendId, heldAttempts.Value,
                    $"its {send.AudienceType} audience no longer exists (the client or category was " +
                    "deleted after the send was scheduled). Nothing was emailed");
                return;
            }

            recipients = subscribers
                .Where(c => ClientFieldLimits.FitsRecipientRow(c.Email))   // 683 (D03-01)
                .Select(c => new NewsLetterRecipient
                {
                    NewsLetterId = newsletter.Id,
                    NewsLetterSendId = send.Id,
                    ClientId = c.Id,
                    Email = c.Email.Trim().ToLowerInvariant(),
                    RecipientName = ClientFieldLimits.RecipientName(c.FirstName, c.LastName),
                    Status = NewsLetterRecipientStatus.Queued,
                    UnsubscribeToken = Guid.NewGuid().ToString("N")
                })
                .ToList();

            await _uow.NewsLetterRecipients.AddRangeAsync(recipients);
            await _uow.SaveChangesAsync();

            // First build only. A resume must not overwrite the original audience size.
            await _db.NewsLetterSends.Where(s => s.Id == send.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalRecipients, recipients.Count));
        }

        // 632 C-1 (2026-11-24): every recipient's tracking token is saved BEFORE the first email goes.
        // Minted inside the loop, it reached the database only after the send, so a crash between the
        // two left a delivered email whose opens and clicks matched no row -- and a click link that
        // matches no row no longer opens (EmailTrackingController.Click). A resume keeps the saved token.
        var untracked = recipients.Where(r => string.IsNullOrEmpty(r.TrackingToken)).ToList();
        foreach (var row in untracked) row.TrackingToken = EmailTrackingLinks.NewToken();
        if (untracked.Count > 0) await _uow.SaveChangesAsync();

        var sentCount = 0;
        EmailSendResult? paused = null;   // 491; 493 carries the whole result
        var lastHeartbeat = DateTime.UtcNow;
        foreach (var recipient in recipients)
        {
            // Time-based rather than every-N-recipients: one degraded SendGrid call can take a
            // minute or more, which is exactly when a claim is at risk of being judged stale.
            if (DateTime.UtcNow - lastHeartbeat > SendClaims.HeartbeatInterval)
            {
                lastHeartbeat = DateTime.UtcNow;
                if (!await SendClaims.HeartbeatNewsletterSendAsync(_db, send.Id, heldAttempts.Value, lastHeartbeat))
                {
                    // Another run owns this send now. Stop before mailing the overlap between our
                    // remaining list and theirs.
                    _logger.LogWarning(
                        "Newsletter send {SendId} was re-claimed by another run; abandoning this one after {Sent} sends.",
                        send.Id, sentCount);
                    return;
                }
            }

            try
            {
                // 683 (audit 2026-11-26, W06-10): consent is asked again per recipient, from the database, just before
                // the email goes. The audience was read when the pass began; a client who unsubscribed while a long
                // list was going out was still mailed later in the same pass. Same rule as the audience query.
                var recipientClientId = recipient.ClientId;
                if (recipientClientId == null || !await _db.Clients.AsNoTracking().AnyAsync(c =>
                        c.Id == recipientClientId.Value && c.IsNewsletterSubscribed && c.EmailOptOutAt == null))
                {
                    recipient.Status = NewsLetterRecipientStatus.Failed;
                    recipient.LastEvent = "suppressed";
                    recipient.FailedAt = DateTime.UtcNow;
                    recipient.FailureReason = "Recipient unsubscribed before this send could be completed.";
                    recipient.UpdatedAt = DateTime.UtcNow;
                    await _uow.SaveChangesAsync();   // `continue` skips the save at the bottom of the loop
                    continue;
                }

                var unsubscribeUrl = BuildUnsubscribeUrl(recipient.UnsubscribeToken);
                // 488: the platform's own open pixel and click redirect, keyed by a per-recipient token
                // saved before this loop (632 C-1); this line only guards a row that somehow has none.
                if (string.IsNullOrEmpty(recipient.TrackingToken)) recipient.TrackingToken = EmailTrackingLinks.NewToken();
                var htmlBody = EmailTrackingLinks.IsEnabled(_configuration)
                    ? EmailTrackingLinks.Instrument(AppendUnsubscribeHtml(wrappedHtmlBody, unsubscribeUrl, sendingAgent), "newsletter",
                        recipient.TrackingToken, GetBaseUrl(), EmailTrackingLinks.SigningKey(_configuration))
                    : AppendUnsubscribeHtml(wrappedHtmlBody, unsubscribeUrl, sendingAgent);
                var result = await _email.SendDetailedAsync(
                    recipient.Email,
                    recipient.RecipientName,
                    AdviserSender.Subject(sendingAgent, newsletter.Subject),   // 530: the business leads the subject
                    htmlBody,
                    AppendUnsubscribeText(newsletter.TextBody, unsubscribeUrl, sendingAgent),
                    AdviserSender.Tags(sendingAgent, EmailStreams.News, new Dictionary<string, string>
                    {
                        ["ipro_entity"] = "newsletter",
                        ["newsletter_id"] = newsletter.Id.ToString(),
                        ["newsletter_send_id"] = send.Id.ToString(),
                        ["newsletter_recipient_id"] = recipient.Id.ToString(),
                        ["client_id"] = recipient.ClientId?.ToString() ?? string.Empty,
                        ["agent_user_id"] = send.AgentUserId.ToString()
                    }),
                    replyToEmail: AdviserSender.ReplyToEmail(sendingAgent),
                    replyToName: AdviserSender.ReplyToName(sendingAgent),
                    listUnsubscribeUrl: unsubscribeUrl);

                // 491: "not right now" -- a throttle (429), a 5xx, a timeout -- is not this recipient's
                // fault. Leave the row Queued, end this pass, hand the send back to the schedule.
                if (!result.Success && result.IsTransient)
                {
                    paused = result;
                    break;
                }

                recipient.Status = result.Success ? NewsLetterRecipientStatus.Sent : NewsLetterRecipientStatus.Failed;
                recipient.SendGridMessageId = result.ProviderMessageId ?? string.Empty;
                recipient.LastEvent = result.Success ? "processed" : "failed";
                recipient.SentAt = result.Success ? DateTime.UtcNow : null;
                recipient.FailedAt = result.Success ? null : DateTime.UtcNow;
                recipient.FailureReason = result.Success ? string.Empty : result.Message;
                recipient.UpdatedAt = DateTime.UtcNow;
                // No _uow.NewsLetterRecipients.Update() here: Repository.Update marks EVERY column
                // modified, which would rewrite DeliveredAt/OpenedAt/ClickedAt/LastEvent from this
                // run's snapshot over webhook events that landed mid-blast. The entity is tracked;
                // assignment is enough, and only genuinely-changed columns are written.

                if (result.Success)
                {
                    sentCount++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Newsletter send {SendId} failed for recipient {RecipientId}", send.Id, recipient.Id);
                recipient.Status = NewsLetterRecipientStatus.Failed;
                recipient.LastEvent = "failed";
                recipient.FailedAt = DateTime.UtcNow;
                recipient.FailureReason = ex.Message;
                recipient.UpdatedAt = DateTime.UtcNow;
            }

            // Persist THIS recipient before the next one. Deliberately outside the try: a save
            // failure is not a per-recipient problem to log and step over. SaveChangesAsync is
            // all-or-nothing, so a failed entity stays Modified and every later save in this loop
            // throws too -- swallowing it would mail the remaining hundreds and record every one of
            // them as a failure. Let it propagate; the claim keeps the send recoverable.
            await _uow.SaveChangesAsync();
        }

        if (paused != null)
        {
            await PauseForRetryAsync(send.Id, heldAttempts.Value, sentCount, paused);
            return;
        }

        // Counted from the RECIPIENT ROWS, never from this run's local counter. A resume that
        // finishes the last 100 of a 1,000-recipient blast would otherwise write TotalSent = 100 --
        // and if those last 100 all failed, would write Cancelled over a send that reached 900
        // people, erasing them from the record entirely.
        var sentTotal = await _db.NewsLetterRecipients.CountAsync(r =>
            r.NewsLetterSendId == send.Id && r.SentAt != null);

        var now = DateTime.UtcNow;
        var applied = await _db.NewsLetterSends
            .Where(s => s.Id == send.Id && s.ClaimAttempts == heldAttempts.Value)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, sentTotal > 0 ? NewsLetterSendStatus.Sent : NewsLetterSendStatus.Cancelled)
                // ??= so a resume does not re-date a send that first went out an hour ago.
                .SetProperty(s => s.SentAt, s => s.SentAt ?? now)
                .SetProperty(s => s.TotalSent, sentTotal)
                // The terminal status and the claim release in ONE statement: the row can never sit
                // in the "finished but still claimed" state the sweep would re-run.
                .SetProperty(s => s.ClaimedAt, (DateTime?)null));

        if (applied != 1)
        {
            _logger.LogWarning("Newsletter send {SendId} finished but was already re-claimed; leaving the new owner's state alone.", send.Id);
            return;
        }

        _logger.LogInformation(
            "Newsletter send {SendId} for newsletter {NewsletterId}: {Count} handled this pass, {Sent} sent this pass, {Total} sent in total.",
            send.Id, newsletter.Id, recipients.Count, sentCount, sentTotal);
    }

    // 491: the provider said "not right now" (a throttle, a 5xx, a timeout) part-way through the list.
    // Nothing is marked Failed: the recipients not yet reached stay Queued, this pass ends, and the
    // send goes back to Scheduled with its claim released, so the minutely job claims it again as a
    // FRESH claim -- no attempt spent -- and resumes exactly the Queued rows. EmailSendGate makes
    // this rare; this is the safety net under it. Guarded on the held attempt count like every other
    // write to the send row, so a run that was re-claimed mid-send cannot undo the new owner's work.
    private async Task PauseForRetryAsync(int sendId, int heldAttempts, int sentThisPass, EmailSendResult paused)
    {
        // 493: a deferral (no send slot inside the gate's bound) is the expected rhythm of a launch-day
        // blast -- once a minute for most of an hour -- so it logs at Information; anything else the
        // provider said is worth a Warning. Either way the running total is written, so the activity
        // screen reads "In progress, 150 sent" rather than "Scheduled, 0 sent".
        if (paused.IsDeferred)
            _logger.LogInformation("Newsletter send {SendId} paused after {Sent} sends this pass: {Reason}", sendId, sentThisPass, paused.Message);
        else
            _logger.LogWarning("Newsletter send {SendId} paused after {Sent} sends this pass: {Reason}. Left for the next run.", sendId, sentThisPass, paused.Message);
        var sentTotal = await _db.NewsLetterRecipients.CountAsync(r => r.NewsLetterSendId == sendId && r.SentAt != null);
        await _db.NewsLetterSends
            .Where(x => x.Id == sendId && x.ClaimAttempts == heldAttempts)
            .ExecuteUpdateAsync(u => u
                .SetProperty(x => x.Status, NewsLetterSendStatus.Scheduled)
                .SetProperty(x => x.TotalSent, sentTotal)
                .SetProperty(x => x.ClaimedAt, (DateTime?)null));
    }

    // A send that cannot proceed at all. Terminal status and claim release in one guarded statement,
    // so it is never left Sending-and-claimed for the sweep to retry three times over 45 minutes
    // before reporting something that was never going to work.
    private async Task FailAndReleaseAsync(int sendId, int heldAttempts, string reason)
    {
        _logger.LogError("Newsletter send {SendId} was cancelled because {Reason}.", sendId, reason);

        var applied = await _db.NewsLetterSends
            .Where(s => s.Id == sendId && s.ClaimAttempts == heldAttempts)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, NewsLetterSendStatus.Failed)
                .SetProperty(s => s.TotalSent, 0)
                .SetProperty(s => s.ClaimedAt, (DateTime?)null));
        if (applied != 1) return;

        // See ECardDispatcher.FailAndReleaseAsync -- the same fan-out, same reason (441).
        var failureReason = $"Not sent: {reason}";
        var now = DateTime.UtcNow;
        await _db.NewsLetterRecipients
            .Where(r => r.NewsLetterSendId == sendId && r.Status == NewsLetterRecipientStatus.Queued)
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, NewsLetterRecipientStatus.Failed)
                .SetProperty(r => r.FailureReason, failureReason)
                .SetProperty(r => r.UpdatedAt, now));
    }

    private string GetBaseUrl() => IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(_configuration);

    private string BuildUnsubscribeUrl(string token)
    {
        return $"{GetBaseUrl()}/Newsletter/Unsubscribe?token={WebUtility.UrlEncode(token)}";
    }

    // 526 (2026-09-27): "Sent with iPro" under the unsubscribe line, linked to the brand for the
    // adviser's business (PoweredBy, the one seam a white-label switch will later close). 533: the
    // footer is SenderFooter's, so it names the adviser's business and mailing address and says iPro
    // sent it on the business's behalf. Internal so a test reads the footer without sending anything.
    // Newsletters and drip campaign emails share this footer.
    internal static string AppendUnsubscribeHtml(string htmlBody, string unsubscribeUrl, AgentUser? agent) =>
        SenderFooter.AppendHtml(htmlBody, agent, unsubscribeUrl, SenderFooterKind.Newsletter);

    internal static string AppendUnsubscribeText(string? textBody, string unsubscribeUrl, AgentUser? agent) =>
        $"{textBody ?? string.Empty}\n\n{SenderFooter.Text(agent, unsubscribeUrl, SenderFooterKind.Newsletter)}";

    // Returns null -- NOT an empty list -- when this send's audience no longer resolves, so the
    // caller can tell "nobody matched the filter" apart from "the filter itself is gone".
    private async Task<List<Client>?> GetAudienceClientsAsync(NewsLetterSend send)
    {
        // IsNewsletterSubscribed is the newsletter's own flag; EmailOptOutAt is the global "stop
        // everything" set by the unsubscribe link. Both must pass. Expressed here as a query filter
        // rather than via EmailConsentService because this runs in SQL over the whole client list --
        // the rule is the same one, and EmailConsentService.IsSuppressed remains the authority for
        // the per-recipient checks the other dispatchers make.
        var query = _db.Clients
            .Include(c => c.Categories)
            .Where(c => c.AgentUserId == send.AgentUserId
                        && c.IsNewsletterSubscribed
                        && c.EmailOptOutAt == null);

        // FAIL CLOSED. The old `_ => query` fell through to the agent's ENTIRE subscriber list
        // whenever the narrowing id was null -- and the ids go null on their own:
        // FK_NewsLetterSends_Clients_ClientId and the ClientCategoryId FK are both ON DELETE SET NULL.
        // So an agent who scheduled a newsletter for one client, then deleted that client before the
        // send ran, got it broadcast to everybody, while AudienceLabel still displayed the original
        // narrow audience -- the send history actively lied about what had happened.
        //
        // Widening an audience is never the safe default. Returning null here tells the caller to
        // fail the send instead.
        // Checking the row still EXISTS, not merely that the id is non-null. Today the FKs are
        // ON DELETE SET NULL so a null id is the signal -- but PollSends models the same thing with
        // no FK at all, where the id survives and dangles. Testing existence covers both, so this
        // stays correct if the constraints change (and they do: the ledger guard drops FKs on
        // purpose). Same rule enforced the same way in PollDispatcher.
        var targeted = send.AudienceType switch
        {
            NewsLetterAudienceType.AccountType =>
                send.ClientCategoryId.HasValue
                && await _db.ClientCategories.AnyAsync(cat => cat.Id == send.ClientCategoryId.Value)
                    ? query.Where(c => c.Categories.Any(cat => cat.Id == send.ClientCategoryId.Value))
                    : null,
            NewsLetterAudienceType.IndividualClient =>
                send.ClientId.HasValue
                && await _db.Clients.AnyAsync(c => c.Id == send.ClientId.Value)
                    ? query.Where(c => c.Id == send.ClientId.Value)
                    : null,
            // AllSubscribers keeps the unnarrowed query -- that IS its audience, not a fallback.
            NewsLetterAudienceType.AllSubscribers => query,
            // 683 (W05-01): anything else (SelectedClients has no screen and no list of clients) is nobody,
            // never everyone: a send that names an audience this code cannot resolve is refused.
            _ => null
        };

        if (targeted == null) return null;

        return await targeted.ToListAsync();
    }

    // JOBS-7 (2026-08-20): this used to swallow the send result -- the failure was recorded on
    // the step-send row and the method returned as if nothing happened, so the job blanked the
    // enrollment's error and advanced past the step the client never received. The caller now
    // gets the real outcome; a null return means the step was skipped (campaign gone/inactive).
    // Virtual for the M11 test double: the null return models the mid-run race (campaign or
    // step vanishing between the job's read and this method's own re-read), which no in-test
    // interleaving can produce deterministically against a real database.
    public virtual async Task<EmailSendResult?> DispatchDripStepAsync(int campaignId, int stepIndex, string toEmail, string toName, string? unsubscribeToken = null, int enrollmentId = 0)
    {
        var campaign = await _uow.DripCampaigns.GetByIdAsync(campaignId);
        if (campaign == null || !campaign.IsActive) return null;

        var sendingAgent = await _uow.AgentUsers.GetByIdAsync(campaign.AgentUserId);

        var steps = (await _uow.DripCampaignSteps.FindAsync(s => s.DripCampaignId == campaignId))
            .OrderBy(s => s.SortOrder).ToList();

        if (stepIndex >= steps.Count) return null;
        var step = steps[stepIndex];

        // 663 (audit 08-20 L7): each retry of a step used to add a row of its own, so a client whose step failed four
        // times and then went through counted as five recipients and four failures in the campaign's figures. A retry
        // takes over the row its earlier try left (Failed, or Queued after a stop mid-send); only a first try adds one.
        var stepSend = enrollmentId > 0
            ? await _db.DripCampaignStepSends
                .Where(s => s.DripCampaignEnrollmentId == enrollmentId && s.StepIndex == stepIndex && s.DripCampaignStepId == step.Id
                            && (s.Status == NewsLetterRecipientStatus.Failed || s.Status == NewsLetterRecipientStatus.Queued))
                .OrderByDescending(s => s.Id)
                .FirstOrDefaultAsync()
            : null;
        (NewsLetterRecipientStatus Status, DateTime? FailedAt, string FailureReason, DateTime UpdatedAt)? earlier =
            stepSend == null ? null : (stepSend.Status, stepSend.FailedAt, stepSend.FailureReason, stepSend.UpdatedAt);
        if (stepSend == null)
        {
            stepSend = new DripCampaignStepSend
            {
                DripCampaignEnrollmentId = enrollmentId,
                DripCampaignStepId = step.Id,
                StepIndex = stepIndex,
                Email = toEmail.Trim().ToLowerInvariant(),
                RecipientName = ClientFieldLimits.RecipientNameCut(toName),
                Status = NewsLetterRecipientStatus.Queued,
                TrackingToken = EmailTrackingLinks.NewToken()   // 488: saved with the row, before the send
            };
            _db.DripCampaignStepSends.Add(stepSend);
        }
        else
        {
            stepSend.Email = toEmail.Trim().ToLowerInvariant();
            stepSend.RecipientName = ClientFieldLimits.RecipientNameCut(toName);
            stepSend.Status = NewsLetterRecipientStatus.Queued;
            stepSend.UpdatedAt = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync();

        var customArgs = AdviserSender.Tags(sendingAgent, EmailStreams.News, new Dictionary<string, string>
        {
            ["ipro_entity"] = "drip_step",
            ["drip_step_send_id"] = stepSend.Id.ToString(),
            ["drip_campaign_id"] = campaignId.ToString(),
            ["enrollment_id"] = enrollmentId.ToString()
        });

        // 764: a step may hold placeholders ([First name], [Your name], [Your business], [Date]); they are filled
        // here, for this client. The body is filled AFTER it is sanitised (each value goes in encoded), the subject
        // as plain text. A send with no enrolment (none is made today) fills as for a client with no name on file.
        var placeholderSource = enrollmentId > 0 && (CampaignPlaceholders.HasAny(step.Subject) || CampaignPlaceholders.HasAny(step.HtmlBody))
            ? await _db.DripCampaignEnrollments.AsNoTracking()
                .Where(e => e.Id == enrollmentId && e.DripCampaignId == campaignId)
                .Select(e => new { e.Client.FirstName, e.EventDate })
                .FirstOrDefaultAsync()
            : null;
        var stepSubject = CampaignPlaceholders.Fill(step.Subject, placeholderSource?.FirstName, sendingAgent, placeholderSource?.EventDate, html: false);
        var sanitizedHtmlBody = CampaignPlaceholders.Fill(IPRO.Business.Services.HtmlContentSanitizer.Sanitize(step.HtmlBody), placeholderSource?.FirstName, sendingAgent, placeholderSource?.EventDate, html: true);
        // 488: instrumented AFTER sanitising and after the footer, so nothing re-processes the redirect links.
        string Track(string body) => EmailTrackingLinks.IsEnabled(_configuration)
            ? EmailTrackingLinks.Instrument(body, "drip", stepSend.TrackingToken, GetBaseUrl(), EmailTrackingLinks.SigningKey(_configuration))
            : body;

        // 683 (audit 2026-11-26, W06-20): the plain-text part is read from the step's own HTML, before the tracking
        // redirects go in. With no text given, the provider read it from the tracked HTML, so every link in it was a
        // long signed /t/c/ address (EmailTrackingLinks: the text part never carries one).
        var plainText = EmailPlainText.FromHtml(sanitizedHtmlBody);

        EmailSendResult result;
        if (string.IsNullOrWhiteSpace(unsubscribeToken))
        {
            result = await _email.SendDetailedAsync(toEmail, toName, AdviserSender.Subject(sendingAgent, stepSubject), Track(sanitizedHtmlBody), plainText, customArgs: customArgs, replyToEmail: AdviserSender.ReplyToEmail(sendingAgent), replyToName: AdviserSender.ReplyToName(sendingAgent));
        }
        else
        {
            var unsubscribeUrl = BuildUnsubscribeUrl(unsubscribeToken);
            result = await _email.SendDetailedAsync(toEmail, toName, AdviserSender.Subject(sendingAgent, stepSubject), Track(AppendUnsubscribeHtml(sanitizedHtmlBody, unsubscribeUrl, sendingAgent)), AppendUnsubscribeText(plainText, unsubscribeUrl, sendingAgent), customArgs: customArgs, replyToEmail: AdviserSender.ReplyToEmail(sendingAgent), replyToName: AdviserSender.ReplyToName(sendingAgent), listUnsubscribeUrl: unsubscribeUrl);
        }

        if (result.IsDeferred)
        {
            // 493: no send slot inside the gate's bound. The step was not attempted, so the row minted
            // for it goes: a Failed step-send for a step nobody tried would show on Email Activity.
            // 663: a row taken over from an earlier try goes back to what that try left.
            if (earlier is { } before)
            {
                (stepSend.Status, stepSend.FailedAt, stepSend.FailureReason, stepSend.UpdatedAt) = before;
            }
            else
            {
                _db.DripCampaignStepSends.Remove(stepSend);
            }
            await _db.SaveChangesAsync();
            return result;
        }

        stepSend.Status = result.Success ? NewsLetterRecipientStatus.Sent : NewsLetterRecipientStatus.Failed;
        stepSend.SendGridMessageId = result.ProviderMessageId ?? string.Empty;
        stepSend.SentAt = result.Success ? DateTime.UtcNow : null;
        stepSend.FailedAt = result.Success ? null : DateTime.UtcNow;
        stepSend.FailureReason = result.Success ? string.Empty : result.Message;
        stepSend.UpdatedAt = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception saveError)
        {
            // 683 (audit 2026-11-26, S01-14): the email's outcome is known; a failed save of its row must not reach the
            // drip job as a send failure. It was retried as one an hour later, and the retry, finding this row no
            // longer Failed or Queued, made a new one and emailed the same step again. The row is let go so it does
            // not fail the job's own save, and the real outcome is returned.
            _db.Entry(stepSend).State = EntityState.Detached;
            _logger.LogError(saveError, "Drip step {Step} of campaign {Campaign}: the email's outcome could not be saved on its row", stepIndex, campaignId);
        }

        // TODO 748 (X04-02): the address itself is not written to a log line, which erasing the client later does
        // not reach. The masked form and the send's ids (EmailSendText.Recipient) are enough to trace it.
        _logger.LogInformation("Drip step {Step} of campaign {Campaign} sent to {Recipient}. Success: {Success}", stepIndex, campaignId, EmailSendText.Recipient(toEmail, customArgs), result.Success);
        return result;
    }
}
