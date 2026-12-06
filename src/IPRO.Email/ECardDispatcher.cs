using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPRO.Email;

public class ECardDispatcher
{
    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IEmailConsentService _consent;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ECardDispatcher> _logger;

    public ECardDispatcher(IPRODbContext db, IEmailService email, IEmailConsentService consent, IConfiguration configuration, ILogger<ECardDispatcher> logger)
    {
        _db = db;
        _email = email;
        _consent = consent;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task DispatchAsync(int ecardId)
    {
        // CLAIM FIRST, LOAD SECOND, and nothing is read before the claim answers. ECardsController
        // materialises this row and then calls us on the same scoped context, so an earlier read
        // would hand back its pre-claim copy and every later decision would be made on stale data.
        var heldAttempts = await SendClaims.TryClaimECardAsync(_db, ecardId, DateTime.UtcNow);
        if (heldAttempts == null)
        {
            // Someone else owns this send, or it has exhausted its retries. Not an error.
            return;
        }
        SendClaims.ForgetTracked<ECard>(_db, ecardId);

        // AsNoTracking throughout for the card row: every write to it below goes through a
        // conditional UPDATE guarded on our claim, so there is deliberately no tracked copy that a
        // later SaveChangesAsync could write back.
        var card = await _db.ECards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == ecardId);
        if (card == null) return;

        var agent = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == card.AgentUserId);
        if (agent == null)
        {
            // Before the claim existed this path simply returned and left the row Scheduled. Now the
            // row is Sending, so returning would leave it claimed -- swept every 15 minutes, three
            // times, before anyone heard about it. Fail it here instead.
            await FailAndReleaseAsync(ecardId, heldAttempts.Value,
                "the sending agent record no longer exists");
            return;
        }

        // Resolve the design even if SuperAdmin has since retired it -- a scheduled card must
        // still send with the artwork the agent picked, not silently fall back to something else.
        var design = await _db.ECardDesigns.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Key == card.Occasion);
        if (design == null)
        {
            await FailAndReleaseAsync(ecardId, heldAttempts.Value,
                $"it references unknown design '{card.Occasion}'");
            return;
        }

        // Card artwork lives in the web app's wwwroot, so the email needs absolute URLs.
        var baseUrl = IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(_configuration);
        // 552: the adviser's live custom domain on the card ("web site:"), not the free 247advisers.com address.
        var siteHost = await AgentSiteAddress.HostAsync(_db, agent.Id, agent.DomainName);
        var html = ECardHtmlComposer.Wrap(card, agent, design, baseUrl, siteHost);

        var recipients = await _db.ECardRecipients
            .Where(r => r.ECardId == card.Id && r.Status == ECardRecipientStatuses.Queued)
            .ToListAsync();

        // Only Queued rows, so a resumed claim never re-mails anyone. That guarantee depends on the
        // per-iteration save at the bottom of this loop: without it every recipient stays Queued in
        // the database until the very end, and a crash at 90% would re-mail the whole list.
        // 632 C-1 (2026-11-24): every recipient's tracking token is saved BEFORE the first email goes.
        // Minted inside the loop, it reached the database only after the send, so a crash between the
        // two left a delivered email whose opens and clicks matched no row -- and a click link that
        // matches no row no longer opens (EmailTrackingController.Click). A resume keeps the saved token.
        var untracked = recipients.Where(r => string.IsNullOrEmpty(r.TrackingToken)).ToList();
        foreach (var row in untracked) row.TrackingToken = EmailTrackingLinks.NewToken();
        if (untracked.Count > 0) await _db.SaveChangesAsync();

        var sentCount = 0;
        var suppressedCount = 0;
        EmailSendResult? paused = null;   // 491; 493 carries the whole result
        var lastHeartbeat = DateTime.UtcNow;
        foreach (var recipient in recipients)
        {
            // Time-based, not every-N-recipients: one degraded SendGrid call can take a minute or
            // more, and that is exactly when a claim is at risk of being judged stale.
            if (DateTime.UtcNow - lastHeartbeat > SendClaims.HeartbeatInterval)
            {
                lastHeartbeat = DateTime.UtcNow;
                if (!await SendClaims.HeartbeatECardAsync(_db, card.Id, heldAttempts.Value, lastHeartbeat))
                {
                    // The sweep gave this send to another runner while we were mailing. Stop now --
                    // continuing would mail the overlap between our list and theirs twice.
                    _logger.LogWarning(
                        "E-card {ECardId} was re-claimed by another run; abandoning this one after {Sent} sends.",
                        card.Id, sentCount);
                    return;
                }
            }

            try
            {
                // Consent, checked per recipient at send time rather than when the card was
                // composed -- a client can unsubscribe in between, and a scheduled card can sit for
                // weeks. design.SendAfterUnsubscribe is the birthday/anniversary exemption, and it
                // still requires the client to have opted back in; EmailConsentService owns that
                // rule and this is not the place to second-guess it.
                var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == recipient.ClientId);
                // 683 (audit 2026-11-26, W06-10): a client this context already holds (an earlier card in the same pass)
                // came back as it was then, so an unsubscribe made since went unseen. The row is read again from the
                // database, consent and address both, as DripCampaignJob and PollDispatcher read it.
                if (client != null && !await SendTimeClient.RefreshAsync(_db, client)) client = null;
                // 683 (audit 2026-11-26, W06-15): the reason is what stopped it. IsSuppressed is also true for a client
                // with no email address, so the "no longer has an email address" branch below it never ran, and a
                // deleted, bounced or spam-reporting client was reported as unsubscribed. SkippedRecipientReasons.For
                // asks in order: deleted, no address, then the consent check, worded by EmailOptOut.ReasonOf.
                var skipped = client == null
                    ? SkippedRecipientReasons.ClientGone
                    : SkippedRecipientReasons.For(client, _consent.IsSuppressed(client, EmailChannel.ECard, design.SendAfterUnsubscribe));
                if (client == null || skipped != null)
                {
                    recipient.Status = ECardRecipientStatuses.Failed;
                    recipient.FailureReason = skipped ?? SkippedRecipientReasons.ClientGone;
                    recipient.UpdatedAt = DateTime.UtcNow;
                    suppressedCount++;
                    // 544: saved here, because `continue` skips the save at the bottom of the loop. The
                    // last recipient skipped this way used to stay Queued under a Failed card, with no
                    // reason anywhere (the owner's birthday card, sent 76 seconds before he resubscribed).
                    await _db.SaveChangesAsync();
                    continue;
                }

                // 641 (the fresh sweep, 2026-11-20): to the client's address NOW, not the one copied when the card was
                // written. Consent is judged on the live client row above; the address must be the same row's, or a
                // client whose bounced address was corrected (which lifts the bounce) got the card at the old one.
                // (A client with no address is skipped above, with that reason.)
                recipient.Email = client.Email.Trim();

                // Every card now carries a working unsubscribe. Its absence was the one concrete
                // difference between cards and newsletters, and the likeliest reason cards were
                // landing in spam.
                var preferencesUrl = _consent.BuildPreferencesUrl(await _consent.GetOrCreateTokenAsync(client));

                // 488: the platform's own open pixel and click redirect, keyed by a per-recipient token
                // minted here (a resumed send keeps the one its Queued rows already carry). The body is
                // composed once for the whole card above; only this per-recipient layer differs.
                if (string.IsNullOrEmpty(recipient.TrackingToken)) recipient.TrackingToken = EmailTrackingLinks.NewToken();
                var trackedHtml = EmailTrackingLinks.IsEnabled(_configuration)
                    ? EmailTrackingLinks.Instrument(EmailUnsubscribeFooter.AppendHtml(html, preferencesUrl, agent), "ecard",
                        recipient.TrackingToken, baseUrl, EmailTrackingLinks.SigningKey(_configuration))
                    : EmailUnsubscribeFooter.AppendHtml(html, preferencesUrl, agent);

                var result = await _email.SendDetailedAsync(
                    recipient.Email,
                    recipient.RecipientName,
                    AdviserSender.Subject(agent, card.Subject),   // 530: the business leads the subject
                    // The visible unsubscribe line. The List-Unsubscribe header alone is not enough:
                    // mail clients show their own button at their discretion, so without this a
                    // recipient can open a card and have nothing to click.
                    trackedHtml,
                    // Plain-text alternative. Cards are a big image carrying ~10 words, which is a
                    // heavy spam signal on its own; sending HTML only made it worse. Observed
                    // 2026-08-08: every e-card to a SpamAssassin host arrived tagged ***SPAM***
                    // while text-based e-letters to the same mailbox reached the inbox.
                    ECardHtmlComposer.WrapText(card, agent, design, preferencesUrl, siteHost),
                    customArgs: AdviserSender.Tags(agent, EmailStreams.News, new Dictionary<string, string>
                    {
                        ["ipro_entity"] = "ecard",
                        ["ecard_id"] = card.Id.ToString(),
                        ["ecard_recipient_id"] = recipient.Id.ToString(),
                        ["client_id"] = recipient.ClientId.ToString(),
                        ["agent_user_id"] = card.AgentUserId.ToString()
                    }),
                    replyToEmail: AdviserSender.ReplyToEmail(agent),
                    replyToName: AdviserSender.ReplyToName(agent),
                    listUnsubscribeUrl: preferencesUrl);

                // 491: "not right now" -- a throttle (429), a 5xx, a timeout -- is not this recipient's
                // fault. Leave the row Queued, end this pass, hand the send back to the schedule.
                if (!result.Success && result.IsTransient)
                {
                    paused = result;
                    break;
                }

                recipient.Status = result.Success ? ECardRecipientStatuses.Sent : ECardRecipientStatuses.Failed;
                recipient.SendGridMessageId = result.ProviderMessageId ?? string.Empty;
                recipient.SentAt = result.Success ? DateTime.UtcNow : null;
                recipient.FailureReason = result.Success ? string.Empty : result.Message;
                recipient.UpdatedAt = DateTime.UtcNow;

                if (result.Success) sentCount++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "E-card {ECardId} failed for recipient {RecipientId}", card.Id, recipient.Id);
                recipient.Status = ECardRecipientStatuses.Failed;
                recipient.FailureReason = ex.Message;
                recipient.UpdatedAt = DateTime.UtcNow;
            }

            // Persist THIS recipient before moving on. Deliberately outside the try: a save failure
            // is not a per-recipient problem to be logged and stepped over -- SaveChangesAsync is
            // all-or-nothing, so the failed entity stays Modified and every later save in this loop
            // would throw too. Swallowing it would mail the rest of the list and record every one of
            // them as a failure. Let it propagate; the claim keeps the send recoverable.
            await _db.SaveChangesAsync();
        }

        if (paused != null)
        {
            await PauseForRetryAsync(card.Id, heldAttempts.Value, sentCount, paused);
            return;
        }

        // Counts come from the RECIPIENT ROWS, not from this run's local counter. On a resumed send
        // sentCount is only what THIS pass managed; writing it would report 40 for a card that
        // reached 900 people, and would flip a mostly-successful card to Failed if the tail end
        // happened to fail.
        var sentTotal = await _db.ECardRecipients
            .CountAsync(r => r.ECardId == card.Id && r.Status == ECardRecipientStatuses.Sent);

        // "Sent" only if something actually went out. This was unconditional, so a card whose every
        // recipient was rejected still showed Status=Sent on the E-Cards list -- the per-recipient
        // rows recorded the failures honestly, but nothing surfaced them and the headline said the
        // opposite. PollDispatcher has always had this shape; cards and letters had not.
        var finalStatus = sentTotal > 0 ? ECardStatuses.Sent : ECardStatuses.Failed;
        // ??= so a resume does not re-date a card that first went out an hour ago.
        var finalSentAt = sentTotal > 0 ? (card.SentAt ?? DateTime.UtcNow) : card.SentAt;
        var now = DateTime.UtcNow;

        // One guarded UPDATE: the terminal status AND the claim release together, so the row can
        // never exist in the state "finished but still claimed" that the sweep would re-run. The
        // ClaimAttempts guard means a run that was robbed mid-send cannot stamp its own outcome over
        // the live owner's work.
        var applied = await _db.ECards
            .Where(c => c.Id == card.Id && c.ClaimAttempts == heldAttempts.Value)
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.Status, finalStatus)
                .SetProperty(c => c.SentAt, finalSentAt)
                .SetProperty(c => c.TotalSent, sentTotal)
                .SetProperty(c => c.UpdatedAt, now)
                .SetProperty(c => c.ClaimedAt, (DateTime?)null));

        if (applied != 1)
        {
            _logger.LogWarning("E-card {ECardId} finished but was already re-claimed; leaving the new owner's state alone.", card.Id);
            return;
        }

        _logger.LogInformation(
            "E-card {ECardId} dispatched to {Count} recipients. Sent this pass: {Sent}. Sent in total: {Total}. Suppressed (unsubscribed): {Suppressed}",
            card.Id, recipients.Count, sentCount, sentTotal, suppressedCount);
    }

    // 491: the provider said "not right now" (a throttle, a 5xx, a timeout) part-way through the list.
    // Nothing is marked Failed: the recipients not yet reached stay Queued, this pass ends, and the
    // send goes back to Scheduled with its claim released, so the minutely job claims it again as a
    // FRESH claim -- no attempt spent -- and resumes exactly the Queued rows. EmailSendGate makes
    // this rare; this is the safety net under it. Guarded on the held attempt count like every other
    // write to the send row, so a run that was re-claimed mid-send cannot undo the new owner's work.
    private async Task PauseForRetryAsync(int ecardId, int heldAttempts, int sentThisPass, EmailSendResult paused)
    {
        // 493: a deferral (no send slot inside the gate's bound) is the expected rhythm of a launch-day
        // blast -- once a minute for most of an hour -- so it logs at Information; anything else the
        // provider said is worth a Warning. Either way the running total is written, so the activity
        // screen reads "In progress, 150 sent" rather than "Scheduled, 0 sent".
        if (paused.IsDeferred)
            _logger.LogInformation("E-card {SendId} paused after {Sent} sends this pass: {Reason}", ecardId, sentThisPass, paused.Message);
        else
            _logger.LogWarning("E-card {SendId} paused after {Sent} sends this pass: {Reason}. Left for the next run.", ecardId, sentThisPass, paused.Message);
        var sentTotal = await _db.ECardRecipients.CountAsync(r => r.ECardId == ecardId && r.Status == ECardRecipientStatuses.Sent);
        await _db.ECards
            .Where(x => x.Id == ecardId && x.ClaimAttempts == heldAttempts)
            .ExecuteUpdateAsync(u => u
                .SetProperty(x => x.Status, ECardStatuses.Scheduled)
                .SetProperty(x => x.TotalSent, sentTotal)
                .SetProperty(x => x.ClaimedAt, (DateTime?)null));
    }

    // A send that cannot proceed at all. Writes the terminal status and clears the claim in one
    // guarded statement, so it is never left Sending-and-claimed for the sweep to retry three times
    // over 45 minutes before reporting something that was never going to work.
    private async Task FailAndReleaseAsync(int ecardId, int heldAttempts, string reason)
    {
        _logger.LogError("E-card {ECardId} cannot be sent because {Reason}; marking Failed.", ecardId, reason);

        var applied = await _db.ECards
            .Where(c => c.Id == ecardId && c.ClaimAttempts == heldAttempts)
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.Status, ECardStatuses.Failed)
                .SetProperty(c => c.UpdatedAt, DateTime.UtcNow)
                .SetProperty(c => c.ClaimedAt, (DateTime?)null));
        if (applied != 1) return;

        // Fan the reason out to every row that was still waiting (441). Before this, the reason went
        // ONLY to the log: the parent read Failed, its recipients stayed Queued, the Issue column was
        // blank and the Failed count was 0 -- four contradictory signals and nothing to act on. The
        // per-recipient paths already set Status=Failed WITH a FailureReason; this makes the
        // cannot-proceed path agree with them, so count, pill and Issue derive from the same rows.
        // Guarded on the claim like the parent write: a run that was robbed mid-send must not stamp
        // the live owner's recipients.
        var failureReason = $"Not sent: {reason}";
        var now = DateTime.UtcNow;
        await _db.ECardRecipients
            .Where(r => r.ECardId == ecardId && r.Status == ECardRecipientStatuses.Queued)
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, ECardRecipientStatuses.Failed)
                .SetProperty(r => r.FailureReason, failureReason)
                .SetProperty(r => r.UpdatedAt, now));
    }
}
