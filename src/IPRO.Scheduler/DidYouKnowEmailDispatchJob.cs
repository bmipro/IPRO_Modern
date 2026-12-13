using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// Each Did You Know submission queues one row per selected article (PublicWebsiteController),
// staggered several minutes apart so a visitor never receives 4-6 emails in the same instant --
// a burst like that is itself a spam signal to mail providers. This job just drains whatever
// is due each minute, one article per email, full content inline (no external links needed).
public class DidYouKnowEmailDispatchJob
{
    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IPRO.Business.Services.IEmailConsentService _consent;
    private readonly IConfiguration _configuration;
    private readonly ILogger<DidYouKnowEmailDispatchJob> _logger;

    public DidYouKnowEmailDispatchJob(IPRODbContext db, IEmailService email, IPRO.Business.Services.IEmailConsentService consent, IConfiguration configuration, ILogger<DidYouKnowEmailDispatchJob> logger)
    {
        _db = db;
        _email = email;
        _consent = consent;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task RunAsync()
    {
        // AsNoTracking, and every write below goes through ExecuteUpdateAsync: this job deliberately
        // does not mix the EF change tracker with direct updates on the same rows.
        var now = DateTime.UtcNow;
        // A claim older than this is assumed dead -- the process that took it was killed (deploy,
        // crash, worker recycle) between claiming and sending. Generous enough that a slow SendGrid
        // call can never be mistaken for a dead claim.
        var staleClaimCutoff = now.AddMinutes(-15);

        // 683 (audit 2026-11-26, S01-20): items whose article was deleted are retired here, in one statement. Since 641
        // the due list below only takes items with an existing article, so these were never picked up, and the retire
        // branch further down could not reach them: they stayed unsent for ever (no foreign key removes them) and the
        // activity screens showed mail that would never go.
        var orphans = await _db.DidYouKnowEmailQueueItems
            .Where(q => q.SentAtUtc == null && !_db.Articles.Any(a => a.Id == q.ArticleId))
            .ExecuteUpdateAsync(s => s
                .SetProperty(q => q.SentAtUtc, now)
                .SetProperty(q => q.Status, DidYouKnowQueueStatuses.Failed)
                .SetProperty(q => q.FailureReason, ArticleDeletedReason));
        if (orphans > 0)
        {
            _logger.LogInformation("Did You Know: {Count} queued emails retired because their article was deleted.", orphans);
        }

        // 641: only advisers who may send (SendingAdvisers): a suspended or lapsed adviser's mail is held, not sent.
        var maySend = await SendingAdvisers.WhoMaySendAsync(_db, now);
        var due = await _db.DidYouKnowEmailQueueItems
            .AsNoTracking()
            .Where(q => q.SentAtUtc == null
                     && q.ScheduledForUtc <= now
                     // 678 (audit D-4): held until the person confirms the request from their inbox.
                     && q.Status != DidYouKnowQueueStatuses.AwaitingConfirmation
                     && (q.ClaimedAtUtc == null || q.ClaimedAtUtc < staleClaimCutoff)
                     && _db.Articles.Any(a => a.Id == q.ArticleId && maySend.Contains(a.AgentUserId)))
            .OrderBy(q => q.ScheduledForUtc)
            .Take(100)
            .ToListAsync();

        foreach (var item in due)
        {
            try
            {
                // CLAIM BEFORE SENDING (2026-08-05 audit, Critical)
                //
                // This used to set item.SentAtUtc in memory and persist every marker in a single
                // SaveChangesAsync AFTER the loop. The job runs Cron.Minutely and Hangfire does not
                // skip a tick while the previous run is still executing, so any run lasting longer
                // than a minute -- 100 items x (3 queries + a SendGrid round-trip) easily does --
                // had its rows re-selected and re-sent by the next run. A failure on that final save
                // was worse: nothing was marked, and Hangfire's default 10 retries re-sent the entire
                // batch each time.
                //
                // The conditional UPDATE is the fix: whichever run flips SentAtUtc from NULL first
                // owns the item, and every other run gets 0 rows and skips it. MySQL settles the
                // race, not application timing.
                //
                // CLAIMING IS NOT THE SAME AS COMPLETING (revised 2026-08-06)
                //
                // The first version of this used SentAtUtc itself as the claim, which made the job
                // at-most-once: a crash or an ordinary deploy restart between the claim and the send
                // destroyed that email permanently, with no retry and no record. That is a poor trade
                // for a system that deploys several times a day, and it is suspected of eating part
                // of a real test run on 2026-08-05.
                //
                // ClaimedAtUtc is now a separate marker. Concurrent runs still cannot both take the
                // same item -- MySQL settles that -- but an item claimed and never confirmed sent
                // becomes eligible again after the stale cutoff, so a killed process loses nothing.
                // The only duplicate risk left is a send that genuinely succeeded but whose
                // confirmation never got written, which needs a crash inside a specific sub-second
                // window; a bounded, rare duplicate is a much better failure than a silent loss.
                var claimed = await _db.DidYouKnowEmailQueueItems
                    .Where(q => q.Id == item.Id
                             && q.SentAtUtc == null
                             && (q.ClaimedAtUtc == null || q.ClaimedAtUtc < staleClaimCutoff))
                    .ExecuteUpdateAsync(s => s.SetProperty(q => q.ClaimedAtUtc, DateTime.UtcNow));

                if (claimed == 0)
                {
                    // Another run (or an overlapping retry) already owns this one.
                    continue;
                }

                var article = await _db.Articles.AsNoTracking().FirstOrDefaultAsync(a => a.Id == item.ArticleId && a.IsPublished);
                var client = await _db.Clients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == item.ClientId);
                if (article == null || client == null || string.IsNullOrWhiteSpace(client.Email))
                {
                    // Nothing sendable (article unpublished/deleted, client gone). This is a DEFINITIVE
                    // outcome, so retire the item properly instead of leaving it claimed -- otherwise
                    // the stale-claim sweep would pick it up again every 15 minutes forever.
                    await MarkRetiredAsync(item.Id, EmailSendResult.Failed(
                        "Article was unpublished or deleted, or the client no longer has an email address."));
                    _logger.LogInformation(
                        "Did You Know queued email {ItemId} dropped: article {ArticleId} or client {ClientId} is missing/unpublished.",
                        item.Id, item.ArticleId, item.ClientId);
                    continue;
                }

                // Consent is checked at SEND time, not queue time: these items are deliberately
                // staggered over days, so a client can easily unsubscribe between being queued and
                // this article's turn coming round.
                if (_consent.IsSuppressed(client, IPRO.Business.Services.EmailChannel.DidYouKnow))
                {
                    await MarkRetiredAsync(item.Id, EmailSendResult.Failed(
                        "Recipient unsubscribed before this was sent."));
                    _logger.LogInformation(
                        "Did You Know queued email {ItemId} not sent: client {ClientId} has unsubscribed.",
                        item.Id, item.ClientId);
                    continue;
                }

                // 488: the platform's own open pixel and click redirect. The row is untracked in this job,
                // so the token is written the same way every other marker on it is.
                var trackingToken = IPRO.Business.Services.EmailTrackingLinks.NewToken();
                await _db.DidYouKnowEmailQueueItems
                    .Where(q => q.Id == item.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(q => q.TrackingToken, trackingToken));

                var agent = await _db.AgentUsers.FirstOrDefaultAsync(u => u.Id == article.AgentUserId);
                var companyName = agent == null || string.IsNullOrWhiteSpace(agent.CompanyName)
                    ? $"{agent?.FirstName} {agent?.LastName}".Trim()
                    : agent.CompanyName;

                var preferencesUrl = _consent.BuildPreferencesUrl(
                    await _consent.GetOrCreateTokenAsync(
                        await _db.Clients.FirstAsync(c => c.Id == client.Id)));

                var html = $"""
                    <div style="font-family:Arial,sans-serif;max-width:640px;margin:auto;color:#17223a">
                      <div style="padding:22px;background:#1457d9;color:white"><h1 style="margin:0;font-size:22px">Did You Know?</h1></div>
                      <div style="padding:24px;border:1px solid #dce4ef;border-top:0">
                        <h2 style="margin:0 0 10px;font-size:20px;color:#0f172a;">{System.Net.WebUtility.HtmlEncode(article.Title)}</h2>
                        <div style="font-family:Arial,sans-serif;font-size:15px;line-height:1.6;color:#334155;">{article.Content}</div>
                      </div>
                    </div>
                    """;
                // 533: the article carried only the List-Unsubscribe header -- no visible way out, no
                // address. It closes with the same footer as every other marketing email, before tracking.
                html = SenderFooter.AppendHtml(html, agent, preferencesUrl, SenderFooterKind.Client);

                if (IPRO.Business.Services.EmailTrackingLinks.IsEnabled(_configuration))
                {
                    html = IPRO.Business.Services.EmailTrackingLinks.Instrument(html, "didyouknow", trackingToken,
                        IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(_configuration),
                        IPRO.Business.Services.EmailTrackingLinks.SigningKey(_configuration));
                }

                var clientName = $"{client.FirstName} {client.LastName}".Trim();
                var result = await _email.SendDetailedAsync(
                    client.Email,
                    string.IsNullOrWhiteSpace(clientName) ? client.Email : clientName,
                    AdviserSender.Subject(agent, article.Title),   // 530: the business leads the subject
                    html,
                    // Tagging so the SendGrid event webhook can attribute delivered/open/click/bounce
                    // back to this queue item. Every other sender in the system already did this;
                    // Did You Know was the one that did not, which made its mail invisible on the
                    // Email Activity screen.
                    customArgs: AdviserSender.Tags(agent, EmailStreams.News, new Dictionary<string, string>
                    {
                        ["ipro_entity"] = "didyouknow",
                        ["dyk_queue_item_id"] = item.Id.ToString(),
                        ["article_id"] = article.Id.ToString(),
                        ["client_id"] = client.Id.ToString(),
                        ["agent_user_id"] = client.AgentUserId.ToString()
                    }),
                    replyToEmail: AdviserSender.ReplyToEmail(agent),
                    replyToName: AdviserSender.ReplyToName(agent),
                    listUnsubscribeUrl: preferencesUrl);

                // SendGridEmailService catches everything and RETURNS a failure rather than throwing,
                // so the catch below never sees a rejected send. The result was previously discarded
                // entirely, which meant a bad API key or a rate-limit rejection still looked like a
                // delivered email.
                //
                // Either way this is a DEFINITIVE outcome -- SendGrid answered -- so the item is
                // retired. A rejection is usually permanent (bad address), and retrying it every 15
                // minutes forever would be worse than dropping it loudly.
                // JOBS-5 (fixed 2026-08-20): a transient failure (timeout, 429, 5xx) is NOT a
                // definitive outcome -- leaving the item claimed hands it to the stale-claim sweep
                // for another attempt in 15 minutes, exactly like the exception path below. Only
                // an answered rejection (4xx: bad address, bad payload) retires the item.
                // 493: no send slot inside the gate's bound. Not a failed attempt: the item is handed
                // straight back (claim released, nothing counted) and this pass ends, because every
                // item behind it would get the same answer. The next minutely pass tries again.
                if (result.IsDeferred)
                {
                    await _db.DidYouKnowEmailQueueItems
                        .Where(q => q.Id == item.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(q => q.ClaimedAtUtc, (DateTime?)null));
                    // TODO 748 (X04-03): the four log lines below give the provider's own answer (DetailOrMessage).
                    // What is kept on the queue row (FailureReason, which a screen shows) stays the plain sentence.
                    _logger.LogInformation("Did You Know dispatch paused at item {ItemId}: {Reason}", item.Id, result.DetailOrMessage);
                    break;
                }

                if (result.IsTransient)
                {
                    // H14: the retry loop is BOUNDED. Leaving the item claimed hands it to the
                    // stale-claim sweep in 15 minutes, and without a counter that repeated
                    // forever -- including the worst case, a send that actually succeeded but
                    // whose response timed out, which mailed the same article to the same client
                    // every 15 minutes indefinitely.
                    if (await RegisterAttemptAndRetireAtCapAsync(item, result.Message))
                    {
                        _logger.LogError(
                            "Did You Know queued email {ItemId} (article {ArticleId}) gave up after {Max} transient failures: {Error}",
                            item.Id, item.ArticleId, MaxSendAttempts, result.DetailOrMessage);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Did You Know queued email {ItemId} (article {ArticleId}) hit a transient send failure (attempt {Attempt} of {Max}) and will be retried: {Error}",
                            item.Id, item.ArticleId, item.SendAttempts + 1, MaxSendAttempts, result.DetailOrMessage);
                    }
                    continue;
                }

                await MarkRetiredAsync(item.Id, result);

                if (!result.Success)
                {
                    _logger.LogError(
                        "Did You Know queued email {ItemId} (article {ArticleId}) was rejected and will NOT be retried: {Error}",
                        item.Id, item.ArticleId, result.DetailOrMessage);
                }
            }
            catch (Exception ex)
            {
                // Per-item isolation: one bad row must not stop the rest of the batch.
                //
                // The item is left claimed-but-unsent -- the recoverable state: the stale-claim
                // sweep picks it up again in 15 minutes. An unexpected exception is exactly the
                // case where a retry is wanted, in contrast to a SendGrid rejection, which is
                // answered and final. H14: the retry is BOUNDED by the same attempt counter as
                // the transient branch, so a permanently-throwing row retires instead of cycling
                // forever. The registration itself is best-effort: if the database is what is
                // failing, this throw must not escape the per-item guard.
                try
                {
                    if (await RegisterAttemptAndRetireAtCapAsync(item, ex.Message))
                    {
                        _logger.LogError(ex,
                            "Did You Know queued email {ItemId} (article {ArticleId}) gave up after {Max} failed attempts.",
                            item.Id, item.ArticleId, MaxSendAttempts);
                        continue;
                    }
                }
                catch (Exception registerEx)
                {
                    _logger.LogError(registerEx,
                        "Could not register the failed attempt for Did You Know queued email {ItemId}; the stale-claim sweep will retry it.",
                        item.Id);
                }
                _logger.LogError(ex, "Did You Know queued email {ItemId} (article {ArticleId}) failed; it will be retried after the stale-claim window.", item.Id, item.ArticleId);
            }
        }
    }

    // H14: how many times a claimed send may fail (transiently or by exception) before the item
    // retires as Failed instead of re-entering via the stale-claim sweep. Matches the drip
    // campaign job's cap.
    private const int MaxSendAttempts = 5;

    // 683 (audit 2026-11-26, S01-20): what a queued email whose article was deleted is retired with.
    internal const string ArticleDeletedReason = "The article was deleted before this was sent.";

    /// Records one more failed attempt; at the cap, retires the item as Failed with the last
    /// error preserved. Returns true when the item was retired. ExecuteUpdate like every other
    /// write in this job -- no change-tracker involvement.
    private async Task<bool> RegisterAttemptAndRetireAtCapAsync(DidYouKnowEmailQueueItem item, string lastError)
    {
        // 663 (audit: the count was worked out from the value this run had read, then written back, so two runs
        // that both read 2 would both write 3): the database adds the one, and the cap is judged on what it holds.
        await _db.DidYouKnowEmailQueueItems
            .Where(q => q.Id == item.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.SendAttempts, q => q.SendAttempts + 1));
        var reason = $"Gave up after {MaxSendAttempts} attempts. Last error: {lastError}";
        var retired = await _db.DidYouKnowEmailQueueItems
            .Where(q => q.Id == item.Id && q.SendAttempts >= MaxSendAttempts && q.SentAtUtc == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(q => q.SentAtUtc, DateTime.UtcNow)
                .SetProperty(q => q.Status, DidYouKnowQueueStatuses.Failed)
                .SetProperty(q => q.FailureReason, reason));
        return retired > 0;
    }

    // Retires an item: SentAtUtc is the terminal marker, so the row is never selected again. Named
    // "retired" rather than "sent" because it also covers definitively-undeliverable items -- which
    // is exactly why Status is recorded alongside it. SentAtUtc alone could not tell the two apart,
    // so a rejected Did You Know email showed up on the activity screen as if it had gone out.
    private Task MarkRetiredAsync(int itemId, EmailSendResult result) =>
        _db.DidYouKnowEmailQueueItems
            .Where(q => q.Id == itemId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(q => q.SentAtUtc, DateTime.UtcNow)
                .SetProperty(q => q.Status, result.Success
                    ? DidYouKnowQueueStatuses.Sent
                    : DidYouKnowQueueStatuses.Failed)
                .SetProperty(q => q.SendGridMessageId, result.ProviderMessageId ?? string.Empty)
                .SetProperty(q => q.FailureReason, result.Success ? string.Empty : result.Message));
}
