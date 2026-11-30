using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// From a provider's message id to the send it belongs to, and from there into the records. Moved out of
// AzureEmailEventsController on 2026-09-30 (531) so the Amazon SES endpoint correlates through the
// SAME code: a second copy would be the next table somebody forgets.
//
// ACS gives only its message id (SES gives it too), so every table whose dispatcher persists the send's
// ProviderMessageId has to be searched. Miss one table and that sender's events are silently discarded
// -- the exact bug that left the Card & Letter "Delivered" columns blank for their entire existence
// until 2026-08-08.
public sealed class EmailEventCorrelation
{
    private readonly IPRODbContext _db;
    private readonly INewsLetterService _newsletters;
    private readonly IEmailDeliveryTracker _deliveryTracker;
    private readonly IEmailConsentService _consent;
    private readonly ILogger _logger;

    public EmailEventCorrelation(IPRODbContext db, INewsLetterService newsletters, IEmailDeliveryTracker deliveryTracker,
        IEmailConsentService consent, ILogger logger)
    {
        _db = db;
        _newsletters = newsletters;
        _deliveryTracker = deliveryTracker;
        _consent = consent;
        _logger = logger;
    }

    public enum TrackedKind { Newsletter, DripStep, ECard, ELetter, Poll, DidYouKnow, Invoice }
    // SentTo (683, EML-2): the address the tracked row was sent to, where the row keeps one.
    public readonly record struct TrackedMatch(TrackedKind Kind, int Id, int? ClientId, string? SentTo = null);

    // Ordered cheapest-first by expected volume; the first hit wins because a message id belongs to
    // exactly one send.
    public async Task<TrackedMatch?> ResolveByMessageIdAsync(string messageId)
    {
        var newsletter = await _db.NewsLetterRecipients.AsNoTracking()
            .Where(r => r.SendGridMessageId == messageId)
            .Select(r => new { r.Id, r.ClientId, r.Email }).FirstOrDefaultAsync();
        if (newsletter != null) return new TrackedMatch(TrackedKind.Newsletter, newsletter.Id, newsletter.ClientId, newsletter.Email);

        // A drip send has no ClientId of its own -- it reaches the person through the enrollment,
        // so the client is joined in. Without this join a hard bounce on a drip step would record
        // the status and suppress nobody.
        var drip = await _db.DripCampaignStepSends.AsNoTracking()
            .Where(r => r.SendGridMessageId == messageId)
            .Join(_db.DripCampaignEnrollments.AsNoTracking(),
                  send => send.DripCampaignEnrollmentId,
                  enrollment => enrollment.Id,
                  (send, enrollment) => new { send.Id, enrollment.ClientId, send.Email })
            .FirstOrDefaultAsync();
        if (drip != null) return new TrackedMatch(TrackedKind.DripStep, drip.Id, drip.ClientId, drip.Email);

        var ecard = await _db.ECardRecipients.AsNoTracking()
            .Where(r => r.SendGridMessageId == messageId)
            .Select(r => new { r.Id, r.ClientId, r.Email }).FirstOrDefaultAsync();
        if (ecard != null) return new TrackedMatch(TrackedKind.ECard, ecard.Id, ecard.ClientId, ecard.Email);

        var eletter = await _db.ELetterRecipients.AsNoTracking()
            .Where(r => r.SendGridMessageId == messageId)
            .Select(r => new { r.Id, r.ClientId, r.Email }).FirstOrDefaultAsync();
        if (eletter != null) return new TrackedMatch(TrackedKind.ELetter, eletter.Id, eletter.ClientId, eletter.Email);

        var poll = await _db.PollRecipients.AsNoTracking()
            .Where(r => r.SendGridMessageId == messageId)
            .Select(r => new { r.Id, r.ClientId, r.Email }).FirstOrDefaultAsync();
        if (poll != null) return new TrackedMatch(TrackedKind.Poll, poll.Id, poll.ClientId, poll.Email);

        var dyk = await _db.DidYouKnowEmailQueueItems.AsNoTracking()
            .Where(r => r.SendGridMessageId == messageId)
            .Select(r => new { r.Id, r.ClientId }).FirstOrDefaultAsync();
        if (dyk != null) return new TrackedMatch(TrackedKind.DidYouKnow, dyk.Id, dyk.ClientId);

        // 452: invoice emails -- the send, a resend, or an overdue reminder.
        var invoiceEmail = await _db.ClientInvoiceEmails.AsNoTracking()
            .Where(e => e.ProviderMessageId == messageId)
            .Select(e => new { e.Id, e.ClientId, e.ToEmail }).FirstOrDefaultAsync();
        if (invoiceEmail != null) return new TrackedMatch(TrackedKind.Invoice, invoiceEmail.Id, invoiceEmail.ClientId, invoiceEmail.ToEmail);

        return null;
    }

    // The SAME three consumers the SendGrid webhook feeds -- nothing here re-implements recording. A
    // "spamreport" suppresses the client across every channel inside those consumers (JOBS-4).
    // 644: `provider` as in SuppressForHardBounceAsync below, so a complaint names who reported it.
    public Task RecordAsync(TrackedMatch match, string mappedEvent, string messageId, string reason, DateTime occurredAt, string provider) =>
        match.Kind switch
        {
            TrackedKind.Newsletter => _newsletters.RecordRecipientEventAsync(match.Id, mappedEvent, messageId, reason, occurredAt, provider),
            TrackedKind.DripStep => _newsletters.RecordDripStepEventAsync(match.Id, mappedEvent, messageId, reason, occurredAt, provider),
            TrackedKind.ECard => _deliveryTracker.RecordAsync("ecard", match.Id, mappedEvent, messageId, reason, occurredAt, provider),
            TrackedKind.ELetter => _deliveryTracker.RecordAsync("eletter", match.Id, mappedEvent, messageId, reason, occurredAt, provider),
            TrackedKind.Poll => _deliveryTracker.RecordAsync("poll", match.Id, mappedEvent, messageId, reason, occurredAt, provider),
            TrackedKind.DidYouKnow => _deliveryTracker.RecordAsync("didyouknow", match.Id, mappedEvent, messageId, reason, occurredAt, provider),
            TrackedKind.Invoice => _deliveryTracker.RecordAsync("invoice", match.Id, mappedEvent, messageId, reason, occurredAt, provider),
            _ => Task.CompletedTask
        };

    // 678 (audit 2026-11-24 D-5): a hard bounce or a complaint on a message iPro keeps no row of (a portal invitation,
    // a review request, an appointment email), named by the client tag the message carried: the client is suppressed
    // across every channel all the same. Only a client of the adviser the message also names.
    public async Task<bool> SuppressUntrackedAsync(int clientId, int agentUserId, bool hardBounce, string provider)
    {
        var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == clientId && c.AgentUserId == agentUserId);
        if (client == null) return false;
        // 683 (W06-02): an opted-out client is passed on too; the service ends "keep my greetings" for them.
        var result = await _consent.SuppressAllAsync(client, $"{provider}:{(hardBounce ? "bounced" : "spamreport")}:untracked");
        return !result.WasAlreadySuppressed;
    }

    // A hard bounce: the address does not exist. Continuing to mail it is what ends a sending account
    // (it ended the SendGrid one), so the client is suppressed across every channel. `provider` is the
    // short name that goes into the suppression's source ("acs", "ses").
    public async Task SuppressForHardBounceAsync(TrackedMatch match, string messageId, string provider)
    {
        if (match.ClientId is not int clientId) return;

        var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == clientId);
        if (client is null) return;

        // 683 (EML-2): the address that does not exist is the one the MESSAGE went to. When the client's address
        // has changed since (they changed it in the portal, the adviser corrected it, or an invoice went to a
        // typed address), a late bounce from the old one used to opt the client out of everything at an address
        // that works. The row itself is still recorded as bounced; only the client-wide opt-out is skipped. The
        // comparison is with the ROW's address, never with what the provider reports. A row that keeps no address
        // (Did You Know) is treated as before.
        if (!string.IsNullOrWhiteSpace(match.SentTo)
            && IPRO.Utility.CanonicalEmail.Canonical(match.SentTo) != IPRO.Utility.CanonicalEmail.Canonical(client.Email))
        {
            _logger.LogWarning(
                "{Provider} reported a hard bounce for a message sent to an address client {ClientId} no longer has (message {MessageId}); the client is not opted out.",
                provider.ToUpperInvariant(), clientId, messageId);
            return;
        }

        var result = await _consent.SuppressAllAsync(client, $"{provider}:bounced:{match.Kind.ToString().ToLowerInvariant()}");
        if (!result.WasAlreadySuppressed)
        {
            _logger.LogWarning(
                "{Provider} reported a HARD BOUNCE for client {ClientId} (message {MessageId}); suppressed across every " +
                "channel. The address does not exist -- continuing to mail it is what ends a sending account.",
                provider.ToUpperInvariant(), clientId, messageId);
        }
    }
}
