using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Business.Services;

public class NewsLetterService : INewsLetterService
{
    private readonly IUnitOfWork _uow;
    private readonly IEmailConsentService _consent;

    // The SAME context the UnitOfWork wraps. Taken directly for the two places that need a
    // conditional UPDATE -- cancelling a send has to be atomic against a dispatcher's claim, and the
    // repository abstraction has no way to express that.
    private readonly IPRODbContext _db;

    public NewsLetterService(IUnitOfWork uow, IEmailConsentService consent, IPRODbContext db)
    {
        _uow = uow;
        _consent = consent;
        _db = db;
    }

    public Task<IEnumerable<NewsLetter>> GetByAgentAsync(int agentId) =>
        _uow.NewsLetters.FindAsync(n => n.AgentUserId == agentId);

    public Task<NewsLetter?> GetByIdAsync(int id) =>
        _uow.NewsLetters.GetByIdAsync(id);

    public async Task<NewsLetter> CreateAsync(NewsLetter newsletter)
    {
        newsletter.Status = NewsLetterStatus.Draft;
        newsletter.CreatedAt = DateTime.UtcNow;
        await _uow.NewsLetters.AddAsync(newsletter);
        await _uow.SaveChangesAsync();
        return newsletter;
    }

    public async Task<NewsLetter?> DuplicateAsync(int id, int agentId)
    {
        var source = await _uow.NewsLetters.GetByIdAsync(id);
        if (source == null || source.AgentUserId != agentId)
        {
            return null;
        }

        var copy = new NewsLetter
        {
            AgentUserId = agentId,
            Subject = $"{source.Subject} (copy)",
            HtmlBody = source.HtmlBody,
            TextBody = source.TextBody,
            // 683 (audit 2026-11-26, L01-08): the copy kept the words but lost the banner, the edition and the sidebar
            // buttons, a gap usually noticed only after the copy was sent.
            BannerUrl = source.BannerUrl,
            Edition = source.Edition,
            SidebarCtasJson = source.SidebarCtasJson,
            Status = NewsLetterStatus.Draft,
            CreatedAt = DateTime.UtcNow
        };

        await _uow.NewsLetters.AddAsync(copy);
        await _uow.SaveChangesAsync();

        var articles = await _uow.NewsLetterArticles.FindAsync(a => a.NewsLetterId == source.Id);
        foreach (var article in articles)
        {
            await _uow.NewsLetterArticles.AddAsync(new NewsLetterArticle
            {
                NewsLetterId = copy.Id,
                Title = article.Title,
                Content = article.Content,
                ImageUrl = article.ImageUrl,
                SortOrder = article.SortOrder
            });
        }

        await _uow.SaveChangesAsync();
        return copy;
    }

    public async Task UpdateAsync(NewsLetter newsletter)
    {
        _uow.NewsLetters.Update(newsletter);
        await _uow.SaveChangesAsync();
    }

    // DeleteAsync was removed on 2026-08-15 (auditor 5, F13). It had NO callers, and wiring it up
    // would have been destructive: FK_NewsLetterRecipients_NewsLetters is ON DELETE CASCADE, so
    // deleting a newsletter erases every recipient row -- the open/click/bounce delivery record AND
    // the UnsubscribeToken for mail already sitting in inboxes, which breaks those unsubscribe links
    // (CASL/CAN-SPAM exposure, same already-delivered-mail-breaks class as an expired image cert).
    // If newsletter deletion is ever wanted, build it as a soft delete.

    public async Task ScheduleAsync(int id, DateTime scheduledAt)
    {
        var nl = await _uow.NewsLetters.GetByIdAsync(id);
        if (nl != null)
        {
            await ScheduleSendAsync(id, nl.AgentUserId, scheduledAt);
        }
    }

    // The send, or null: the newsletter is not this adviser's, or it is a repeat (see TryScheduleSendAsync).
    public async Task<NewsLetterSend?> ScheduleSendAsync(int newsletterId, int agentId, DateTime scheduledAt, NewsLetterAudienceType audienceType = NewsLetterAudienceType.AllSubscribers, int? clientCategoryId = null, int? clientId = null)
        => (await TryScheduleSendAsync(newsletterId, agentId, scheduledAt, audienceType, clientCategoryId, clientId)).Send;

    // 683 (audit 2026-11-26, L01-02): one send of a newsletter to the same people. Every call used to add a new send,
    // and each send builds its own recipient rows, so a second press of Confirm Send (the button stays live while the
    // first request sends in the page) mailed every subscriber twice; "Schedule for later" pressed twice made two
    // sends for the same minute. A repeat is the same newsletter to the same audience for a time within RepeatMinutes
    // of the new one, whether that send is waiting, going out or already gone ("send now" twice is two sends for the
    // same minute). A send for another time is not a repeat (scheduled for the 1st, then for the 15th), and a
    // cancelled or failed send is not in the way. The newsletter's own row is locked first, so two presses arriving
    // together see each other; polls have had this since W03-04.
    public const int RepeatMinutes = 10;
    public const string RepeatMessage = "A send of this newsletter to the same people is already scheduled or going out. Nothing new was sent.";

    public async Task<ScheduleSendResult> TryScheduleSendAsync(int newsletterId, int agentId, DateTime scheduledAt, NewsLetterAudienceType audienceType = NewsLetterAudienceType.AllSubscribers, int? clientCategoryId = null, int? clientId = null)
    {
        var ownTransaction = _db.Database.CurrentTransaction == null ? await _db.Database.BeginTransactionAsync() : null;
        try
        {
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `NewsLetters` WHERE `Id` = {newsletterId} FOR UPDATE");

            var nl = await _uow.NewsLetters.GetByIdAsync(newsletterId);
            if (nl == null || nl.AgentUserId != agentId)
            {
                return new ScheduleSendResult(null, false);
            }

            // 683 (audit 2026-11-26, L01-19): the audience is checked before it is stored. "Selected clients" has no
            // screen and no list behind it, and a category or a client is this adviser's own or it is nothing: such a
            // send used to be recorded with whatever ids were posted (another adviser's among them) and a label that
            // did not say who would be mailed. The Send screen refuses these too (NewsletterSendRules); this is the
            // same rule for anything else that calls the service.
            if (!await AudienceIsTheAdvisersAsync(audienceType, agentId, clientCategoryId, clientId))
            {
                return new ScheduleSendResult(null, false);
            }

            var categoryId = audienceType == NewsLetterAudienceType.AccountType ? clientCategoryId : null;
            var oneClientId = audienceType == NewsLetterAudienceType.IndividualClient ? clientId : null;
            var now = DateTime.UtcNow;
            var from = scheduledAt.AddMinutes(-RepeatMinutes);
            var to = scheduledAt.AddMinutes(RepeatMinutes);
            var repeat = await _db.NewsLetterSends.AsNoTracking().AnyAsync(s =>
                s.NewsLetterId == newsletterId && s.AgentUserId == agentId &&
                s.AudienceType == audienceType && s.ClientCategoryId == categoryId && s.ClientId == oneClientId &&
                s.Status != NewsLetterSendStatus.Cancelled && s.Status != NewsLetterSendStatus.Failed &&
                s.ScheduledAt > from && s.ScheduledAt < to);
            if (repeat)
            {
                return new ScheduleSendResult(null, true);
            }

            var send = new NewsLetterSend
            {
                NewsLetterId = newsletterId,
                AgentUserId = agentId,
                AudienceType = audienceType,
                AudienceLabel = await GetAudienceLabelAsync(audienceType, agentId, clientCategoryId, clientId),
                ClientCategoryId = categoryId,
                ClientId = oneClientId,
                Status = NewsLetterSendStatus.Scheduled,
                ScheduledAt = scheduledAt,
                CreatedAt = now
            };

            await _uow.NewsLetterSends.AddAsync(send);

            nl.Status = NewsLetterStatus.Draft;
            nl.ScheduledAt = null;
            nl.SentAt = null;
            _uow.NewsLetters.Update(nl);

            await _uow.SaveChangesAsync();
            if (ownTransaction != null) await ownTransaction.CommitAsync();
            return new ScheduleSendResult(send, false);
        }
        finally
        {
            if (ownTransaction != null) await ownTransaction.DisposeAsync();
        }
    }

    // ONE conditional UPDATE, not read-then-write, and the change is not cosmetic.
    //
    // The old shape read the row, checked Status == Scheduled, and saved a moment later. If a
    // dispatcher claimed the send in that gap, the save stamped Cancelled over Sending -- and
    // because Repository.Update marks every column modified, it also wrote ClaimedAt = NULL and
    // ClaimAttempts = 0 back from its own pre-claim snapshot, erasing the claim entirely. The
    // in-flight dispatcher carried on mailing (nothing re-checks Status inside the loop), its
    // heartbeat silently no-opped, and its terminal write stamped Sent over Cancelled. Net effect:
    // the agent is told the send was cancelled, the whole list is mailed anyway, and the history
    // says Sent.
    //
    // That race existed before the claim, but the dispatcher's own Status != Scheduled guard used to
    // catch it. The claim removed that guard, so this has to become atomic in the same change.
    // Reporting false when zero rows matched is what tells the agent the truth: too late.
    public async Task<bool> CancelSendAsync(int sendId, int agentId)
    {
        var cancelled = await _db.NewsLetterSends
            .Where(s => s.Id == sendId
                     && s.AgentUserId == agentId
                     && s.Status == NewsLetterSendStatus.Scheduled)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, NewsLetterSendStatus.Cancelled));

        if (cancelled == 1)
        {
            // The tracked copy, if any caller had already loaded one, now disagrees with the row.
            SendClaims.ForgetTracked<NewsLetterSend>(_db, sendId);
        }

        return cancelled == 1;
    }

    // MarkAsSentAsync was removed on 2026-12-04 (TODO 732 (4)): nothing called it; a send's totals are written by
    // the dispatcher and the event recorders below.

    public Task<IEnumerable<NewsLetterRecipient>> GetRecipientsAsync(int newsletterId) =>
        _uow.NewsLetterRecipients.FindAsync(r => r.NewsLetterId == newsletterId);

    public Task<IEnumerable<NewsLetterRecipient>> GetRecipientsForSendAsync(int sendId) =>
        _uow.NewsLetterRecipients.FindAsync(r => r.NewsLetterSendId == sendId);

    public Task<IEnumerable<NewsLetterSend>> GetSendsAsync(int newsletterId) =>
        _uow.NewsLetterSends.FindAsync(s => s.NewsLetterId == newsletterId);

    public async Task RecordRecipientEventAsync(int recipientId, string eventName, string? providerMessageId, string? reason, DateTime occurredAt, string provider = "sendgrid")
    {
        var recipient = await _uow.NewsLetterRecipients.GetByIdAsync(recipientId);
        if (recipient == null) return;

        var normalizedEvent = (eventName ?? string.Empty).Trim().ToLowerInvariant();
        recipient.LastEvent = normalizedEvent;
        recipient.UpdatedAt = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(providerMessageId))
        {
            recipient.SendGridMessageId = providerMessageId;
        }

        // 683 (audit 2026-11-26, L01-17): the status only moves forward (MovesForward). A late "delivered" report
        // turned an Opened or Clicked reader back into Delivered, and a "deferred" overwrote anything.
        switch (normalizedEvent)
        {
            case "processed":
            case "sent":
                if (MovesForward(recipient.Status, NewsLetterRecipientStatus.Sent))
                {
                    recipient.Status = NewsLetterRecipientStatus.Sent;
                }
                recipient.SentAt ??= occurredAt;
                break;
            case "delivered":
                if (MovesForward(recipient.Status, NewsLetterRecipientStatus.Delivered))
                {
                    recipient.Status = NewsLetterRecipientStatus.Delivered;
                    recipient.FailureReason = string.Empty;
                }
                recipient.DeliveredAt ??= occurredAt;
                break;
            case "open":
            case "opened":
                if (MovesForward(recipient.Status, NewsLetterRecipientStatus.Opened))
                {
                    recipient.Status = NewsLetterRecipientStatus.Opened;
                    recipient.FailureReason = string.Empty;
                }
                recipient.OpenedAt ??= occurredAt;
                break;
            case "click":
            case "clicked":
                if (MovesForward(recipient.Status, NewsLetterRecipientStatus.Clicked))
                {
                    recipient.Status = NewsLetterRecipientStatus.Clicked;
                    recipient.FailureReason = string.Empty;
                }
                recipient.ClickedAt ??= occurredAt;
                recipient.OpenedAt ??= occurredAt;
                break;
            case "bounce":
            case "bounced":
                if (MovesForward(recipient.Status, NewsLetterRecipientStatus.Bounced))
                {
                    recipient.Status = NewsLetterRecipientStatus.Bounced;
                    recipient.FailureReason = reason ?? recipient.FailureReason;
                }
                recipient.BouncedAt ??= occurredAt;
                break;
            case "dropped":
                if (MovesForward(recipient.Status, NewsLetterRecipientStatus.Dropped))
                {
                    recipient.Status = NewsLetterRecipientStatus.Dropped;
                    recipient.FailureReason = reason ?? recipient.FailureReason;
                }
                recipient.FailedAt ??= occurredAt;
                break;
            case "deferred":
                if (MovesForward(recipient.Status, NewsLetterRecipientStatus.Deferred))
                {
                    recipient.Status = NewsLetterRecipientStatus.Deferred;
                    recipient.FailureReason = reason ?? recipient.FailureReason;
                }
                break;
            case "spamreport":
            case "unsubscribe":
            case "group_unsubscribe":
                if (MovesForward(recipient.Status, NewsLetterRecipientStatus.Unsubscribed))
                {
                    recipient.Status = NewsLetterRecipientStatus.Unsubscribed;
                    recipient.FailureReason = reason ?? recipient.FailureReason;
                }
                if (recipient.ClientId.HasValue)
                {
                    var client = await _uow.Clients.GetByIdAsync(recipient.ClientId.Value);
                    if (client != null)
                    {
                        // Was IsNewsletterSubscribed = false and nothing else, so someone who marked
                        // a newsletter as spam went on receiving that agent's e-cards, e-letters,
                        // polls, Did You Know mail and drip campaigns. A complaint is not a
                        // channel-scoped preference (JOBS-4).
                        await _consent.SuppressAllAsync(client, $"{provider}:{normalizedEvent}:newsletter");
                    }
                }
                break;
        }

        // 493: no Repository Update call here or below. It marks EVERY column modified, so the send row's
        // Status, ClaimedAt and ClaimAttempts were written back from a snapshot taken moments earlier,
        // over whatever the dispatcher wrote in between -- a finished or paused send resurrected into
        // "Sending with a stale claim", which the sweep then re-claims at the cost of an attempt. 488
        // made this path live on every pixel hit. The entities are tracked; assignment is enough, and
        // only the columns that changed are written.

        //
        // 683 (W06-07): the totals are counted BY THE DATABASE, in the statement that writes them. Every open, click
        // and delivery report used to load every recipient row of the send (all columns, tracked) to count three
        // numbers in memory: a send to n people cost about n squared rows read, and two reports in flight each
        // wrote totals counted before the other's change. The recipient's own change is saved first, so the count
        // sees it; the statement writes the three totals and nothing else of the row (the 493 rule above).
        await _uow.SaveChangesAsync();

        var all = _db.NewsLetterRecipients;
        if (recipient.NewsLetterSendId is int sendId)
        {
            await _db.NewsLetterSends.Where(s => s.Id == sendId).ExecuteUpdateAsync(set => set
                .SetProperty(s => s.TotalSent, s => all.Count(r => r.NewsLetterSendId == s.Id && (r.SentAt != null || r.DeliveredAt != null || r.OpenedAt != null || r.ClickedAt != null)))
                .SetProperty(s => s.TotalOpened, s => all.Count(r => r.NewsLetterSendId == s.Id && (r.OpenedAt != null || r.ClickedAt != null)))
                .SetProperty(s => s.TotalClicked, s => all.Count(r => r.NewsLetterSendId == s.Id && r.ClickedAt != null)));
        }
        else
        {
            var newsletterId = recipient.NewsLetterId;
            await _db.NewsLetters.Where(n => n.Id == newsletterId).ExecuteUpdateAsync(set => set
                .SetProperty(n => n.TotalSent, n => all.Count(r => r.NewsLetterId == n.Id && (r.SentAt != null || r.DeliveredAt != null || r.OpenedAt != null || r.ClickedAt != null)))
                .SetProperty(n => n.TotalOpened, n => all.Count(r => r.NewsLetterId == n.Id && (r.OpenedAt != null || r.ClickedAt != null)))
                .SetProperty(n => n.TotalClicked, n => all.Count(r => r.NewsLetterId == n.Id && r.ClickedAt != null)));
        }
    }

    public async Task RecordDripStepEventAsync(int stepSendId, string eventName, string? providerMessageId, string? reason, DateTime occurredAt, string provider = "sendgrid")
    {
        var stepSend = await _uow.DripCampaignStepSends.GetByIdAsync(stepSendId);
        if (stepSend == null) return;

        var normalizedEvent = (eventName ?? string.Empty).Trim().ToLowerInvariant();
        stepSend.UpdatedAt = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(providerMessageId))
        {
            stepSend.SendGridMessageId = providerMessageId;
        }

        // 683 (audit 2026-11-26, L01-17): the same forward-only rule as a newsletter recipient (MovesForward).
        switch (normalizedEvent)
        {
            case "processed":
            case "sent":
                if (MovesForward(stepSend.Status, NewsLetterRecipientStatus.Sent))
                {
                    stepSend.Status = NewsLetterRecipientStatus.Sent;
                }
                stepSend.SentAt ??= occurredAt;
                break;
            case "delivered":
                if (MovesForward(stepSend.Status, NewsLetterRecipientStatus.Delivered))
                {
                    stepSend.Status = NewsLetterRecipientStatus.Delivered;
                    stepSend.FailureReason = string.Empty;
                }
                stepSend.DeliveredAt ??= occurredAt;
                break;
            case "open":
            case "opened":
                if (MovesForward(stepSend.Status, NewsLetterRecipientStatus.Opened))
                {
                    stepSend.Status = NewsLetterRecipientStatus.Opened;
                    stepSend.FailureReason = string.Empty;
                }
                stepSend.OpenedAt ??= occurredAt;
                break;
            case "click":
            case "clicked":
                if (MovesForward(stepSend.Status, NewsLetterRecipientStatus.Clicked))
                {
                    stepSend.Status = NewsLetterRecipientStatus.Clicked;
                    stepSend.FailureReason = string.Empty;
                }
                stepSend.ClickedAt ??= occurredAt;
                stepSend.OpenedAt ??= occurredAt;
                break;
            case "bounce":
            case "bounced":
                if (MovesForward(stepSend.Status, NewsLetterRecipientStatus.Bounced))
                {
                    stepSend.Status = NewsLetterRecipientStatus.Bounced;
                    stepSend.FailureReason = reason ?? stepSend.FailureReason;
                }
                stepSend.BouncedAt ??= occurredAt;
                break;
            case "dropped":
                if (MovesForward(stepSend.Status, NewsLetterRecipientStatus.Dropped))
                {
                    stepSend.Status = NewsLetterRecipientStatus.Dropped;
                    stepSend.FailureReason = reason ?? stepSend.FailureReason;
                }
                stepSend.FailedAt ??= occurredAt;
                break;
            case "deferred":
                if (MovesForward(stepSend.Status, NewsLetterRecipientStatus.Deferred))
                {
                    stepSend.Status = NewsLetterRecipientStatus.Deferred;
                    stepSend.FailureReason = reason ?? stepSend.FailureReason;
                }
                break;
            // This case did not exist. A spam complaint or an unsubscribe on a drip-campaign email
            // fell out of the switch entirely, so the campaign kept mailing that person its
            // remaining steps on schedule -- the worst version of the JOBS-4 gap, because a drip is
            // a standing instruction rather than a single send.
            case "spamreport":
            case "unsubscribe":
            case "group_unsubscribe":
                if (MovesForward(stepSend.Status, NewsLetterRecipientStatus.Unsubscribed))
                {
                    stepSend.Status = NewsLetterRecipientStatus.Unsubscribed;
                    stepSend.FailureReason = reason ?? stepSend.FailureReason;
                }
                await SuppressDripRecipientAsync(stepSend.DripCampaignEnrollmentId, normalizedEvent, provider);
                break;
        }

        await _uow.SaveChangesAsync();   // 493: tracked; no Repository Update call
    }

    // A step send names an enrollment, not a client, so the client is one hop away. SuppressAllAsync
    // cancels the enrollment itself, which is what actually stops the rest of the campaign.
    private async Task SuppressDripRecipientAsync(int enrollmentId, string normalizedEvent, string provider)
    {
        var enrollment = await _uow.DripCampaignEnrollments.GetByIdAsync(enrollmentId);
        if (enrollment == null) return;

        var client = await _uow.Clients.GetByIdAsync(enrollment.ClientId);
        if (client == null) return;

        await _consent.SuppressAllAsync(client, $"{provider}:{normalizedEvent}:dripcampaign");
    }

    public Task<IEnumerable<NewsLetterArticle>> GetArticlesAsync(int newsletterId) =>
        _uow.NewsLetterArticles.FindAsync(a => a.NewsLetterId == newsletterId);

    public async Task AddArticleAsync(NewsLetterArticle article)
    {
        await _uow.NewsLetterArticles.AddAsync(article);
        await _uow.SaveChangesAsync();
    }

    public async Task RemoveArticleAsync(int articleId)
    {
        var article = await _uow.NewsLetterArticles.GetByIdAsync(articleId);
        if (article != null) { _uow.NewsLetterArticles.Remove(article); await _uow.SaveChangesAsync(); }
    }

    // 683 (L01-19): all subscribers; or one account type of this adviser's; or one client of theirs. Nothing else.
    private async Task<bool> AudienceIsTheAdvisersAsync(NewsLetterAudienceType audienceType, int agentId, int? clientCategoryId, int? clientId) =>
        audienceType switch
        {
            NewsLetterAudienceType.AllSubscribers => true,
            NewsLetterAudienceType.AccountType => clientCategoryId.HasValue
                && await _db.ClientCategories.AsNoTracking().AnyAsync(c => c.Id == clientCategoryId.Value && c.AgentUserId == agentId),
            NewsLetterAudienceType.IndividualClient => clientId.HasValue
                && await _db.Clients.AsNoTracking().AnyAsync(c => c.Id == clientId.Value && c.AgentUserId == agentId),
            _ => false
        };

    private async Task<string> GetAudienceLabelAsync(NewsLetterAudienceType audienceType, int agentId, int? clientCategoryId, int? clientId)
    {
        if (audienceType == NewsLetterAudienceType.AccountType && clientCategoryId.HasValue)
        {
            var category = await _uow.ClientCategories.GetByIdAsync(clientCategoryId.Value);
            if (category != null && category.AgentUserId == agentId)
            {
                return $"Account type: {category.Name}";
            }
        }

        if (audienceType == NewsLetterAudienceType.IndividualClient && clientId.HasValue)
        {
            var client = await _uow.Clients.GetByIdAsync(clientId.Value);
            if (client != null && client.AgentUserId == agentId)
            {
                var name = $"{client.FirstName} {client.LastName}".Trim();
                return string.IsNullOrWhiteSpace(name) ? client.Email : name;
            }
        }

        return audienceType switch
        {
            NewsLetterAudienceType.AccountType => "Selected account type",
            NewsLetterAudienceType.SelectedClients => "Selected clients",
            NewsLetterAudienceType.IndividualClient => "Individual client",
            _ => "All newsletter subscribers"
        };
    }

    // 683 (audit 2026-11-26, L01-17): one rule for a newsletter recipient and a drip step. Reports arrive late and
    // more than once, so a status only moves to a later one: Queued, Sent, Deferred, Delivered, then a failure
    // (bounced, dropped, failed), then Opened, Clicked, and Unsubscribed last (the person's own word is never
    // overwritten). A failure is final for delivery news: an open or a click reported after a bounce does not undo it.
    internal static int StatusRank(NewsLetterRecipientStatus status) => status switch
    {
        NewsLetterRecipientStatus.Queued => 0,
        NewsLetterRecipientStatus.Sent => 1,
        NewsLetterRecipientStatus.Deferred => 2,
        NewsLetterRecipientStatus.Delivered => 3,
        NewsLetterRecipientStatus.Bounced or NewsLetterRecipientStatus.Dropped or NewsLetterRecipientStatus.Failed => 4,
        NewsLetterRecipientStatus.Opened => 5,
        NewsLetterRecipientStatus.Clicked => 6,
        NewsLetterRecipientStatus.Unsubscribed => 7,
        _ => 0
    };

    internal static bool MovesForward(NewsLetterRecipientStatus current, NewsLetterRecipientStatus next) =>
        StatusRank(next) > StatusRank(current)
        && !(IsTerminalFailure(current) && next != NewsLetterRecipientStatus.Unsubscribed);

    private static bool IsTerminalFailure(NewsLetterRecipientStatus status) =>
        status is NewsLetterRecipientStatus.Bounced
            or NewsLetterRecipientStatus.Dropped
            or NewsLetterRecipientStatus.Failed
            or NewsLetterRecipientStatus.Unsubscribed;
}
