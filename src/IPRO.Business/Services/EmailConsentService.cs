using System.Security.Cryptography;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPRO.Business.Services;

// May we send this client this email? One method, one answer, every sender.
//
// This is the email equivalent of ShouldRouteToPublicWebsite: a decision that must have exactly one
// home. The public-slug collision survived four fixes because ownership of a URL was decided in
// several places that disagreed with each other; a suppression rule spread across five dispatchers
// would fail the same way, except the symptom would be an unsubscribed client still getting mail --
// which is a complaint, not a bug report.
//
// Nothing else may re-implement this test. A dispatcher that needs a new exception changes this file.
// A sender with no member here cannot be consent-checked, and the omission is invisible to anyone
// reading this file -- which is exactly how drip campaigns and testimonial requests ended up mailing
// unsubscribed clients (2026-08-14 ultra-audit). Every outbound path must name its channel here.
public enum EmailChannel
{
    Newsletter,
    ECard,
    ELetter,
    Poll,
    DidYouKnow,
    DripCampaign,
    TestimonialRequest
}

// What SuppressAllAsync actually did. WasAlreadySuppressed matters because SendGrid redelivers
// spamreport events and a person can click an unsubscribe link twice -- the second pass must not
// re-retire queue items, re-cancel enrollments, or email the agent a second time.
public readonly record struct SuppressionResult(
    bool WasAlreadySuppressed,
    int QueuedItemsRetired,
    int EnrollmentsCancelled);

// Telling the agent their client unsubscribed is a MAIL operation, and IPRO.Business cannot
// reference IPRO.Email (the dependency runs the other way: IPRO.Email -> IPRO.Business). So the
// consent service declares the need and IPRO.Email satisfies it.
public interface IUnsubscribeNotifier
{
    Task NotifyAgentAsync(Client client);
}

public interface IEmailConsentService
{
    // designSurvivesOptOut: only meaningful for ECard -- ECardDesign.SendAfterUnsubscribe, set per
    // design by SuperAdmin (birthday and anniversary). Ignored for every other channel.
    bool IsSuppressed(Client client, EmailChannel channel, bool designSurvivesOptOut = false);

    // The WRITE half of consent, living in the same file as the READ so the pair cannot drift.
    // Before this existed, only the preferences page could suppress: a spam complaint or an
    // unsubscribe reported by SendGrid set nothing at all, so the client kept receiving e-cards,
    // e-letters, polls and Did You Know mail (JOBS-4, the CASL exposure). Every writer now calls
    // this one method.
    Task<SuppressionResult> SuppressAllAsync(Client client, string source);

    // The deliberate reverse, made by a person looking at the preferences page.
    Task ResubscribeAsync(Client client);

    // 538: the other reverse, and a narrow one. A hard bounce is about an ADDRESS, not a decision by
    // the person, so when that address is replaced -- the adviser corrects a typo, the client changes
    // it in their portal -- the suppression goes with it. Only a bounce: an unsubscribe or a spam
    // complaint is the person's own instruction and survives any change of address. True when it
    // lifted. It does NOT save: the caller writes the new address in the same unit of work, and a
    // lift saved without it would reopen mail to the address that bounced.
    bool LiftBounceSuppression(Client client);

    // JOBS-1's truth sweep: cancel every ACTIVE drip enrollment whose client is suppressed.
    // SuppressAllAsync already cancels enrollments at the moment of a NEW opt-out; this covers the
    // rows that predate that (clients who opted out before 2026-08-17) and any writer that slips
    // past the single-writer rule. Without it, a suppressed client's enrollment shows Active until
    // its next step comes due -- which can be weeks away for a campaign that will never mail.
    // Returns how many enrollments were cancelled.
    Task<int> CancelSuppressedDripEnrollmentsAsync(int batchLimit = 500);

    // Returns the client's preferences token, creating and persisting one if they don't have it yet.
    // Every outgoing email needs a List-Unsubscribe URL, and a client created before this feature
    // existed has an empty token.
    Task<string> GetOrCreateTokenAsync(Client client);

    string BuildPreferencesUrl(string token);
}

public class EmailConsentService : IEmailConsentService
{
    private readonly IPRODbContext _db;
    private readonly IConfiguration _configuration;
    private readonly ILogger<EmailConsentService> _logger;

    // IEnumerable, not a single instance: IPRO.Admin has no reason to send agent notifications and
    // registers none. Taking a collection means the service resolves in both apps without either
    // needing a no-op stub, and a missing registration degrades to "suppression still works, nobody
    // is emailed" rather than a startup crash.
    private readonly IEnumerable<IUnsubscribeNotifier> _notifiers;

    public EmailConsentService(
        IPRODbContext db,
        IConfiguration configuration,
        ILogger<EmailConsentService> logger,
        IEnumerable<IUnsubscribeNotifier> notifiers)
    {
        _db = db;
        _configuration = configuration;
        _logger = logger;
        _notifiers = notifiers;
    }

    public bool IsSuppressed(Client client, EmailChannel channel, bool designSurvivesOptOut = false)
    {
        if (client == null) return true;

        // No email address is its own kind of suppression, and callers were checking this
        // inconsistently before.
        if (string.IsNullOrWhiteSpace(client.Email)) return true;

        var hasOptedOut = client.EmailOptOutAt.HasValue;

        if (hasOptedOut)
        {
            // The single exception, and it needs BOTH halves: the design must be one SuperAdmin
            // marked as a personal greeting, AND the client must have explicitly asked to keep
            // receiving greetings after unsubscribing. Either alone is not consent.
            var greetingIsWanted =
                channel == EmailChannel.ECard &&
                designSurvivesOptOut &&
                client.GreetingsOptInAt.HasValue;

            if (!greetingIsWanted) return true;
        }

        // IsNewsletterSubscribed is the older flag, and despite the name it governs the two BULK
        // BROADCAST channels, not just the newsletter. That is what it has always meant in practice:
        // PublicWebsiteController creates a lead-form contact with IsNewsletterSubscribed = false
        // unless the visitor ticked "send me the newsletter", and PollDispatcher filtered its
        // audience on the same flag from the day it was written. So for someone who arrived through
        // a contact form, false means "never opted into bulk mail from this adviser" -- not "opted
        // out of one channel". Mailing them a poll is the same CASL problem as mailing them a
        // newsletter.
        //
        // The other channels are deliberately NOT gated on it, and the distinction is who chose the
        // recipient: e-cards and e-letters are sent to people the agent picked one at a time, a Did
        // You Know email answers an article the person specifically asked for, a drip enrollment is
        // an explicit act by the agent, and a testimonial request goes to one named client. None of
        // those is a broadcast, and none of them has ever consulted this flag.
        //
        // 683 (audit 2026-11-26, W05-08): "picked one at a time" was not true of two GROUP actions: Enroll Group
        // on a campaign, and Select all on the e-letter page, reached everyone in the group who had not opted
        // out, a website lead who never ticked the newsletter box included. The owner's decision (2026-12-01,
        // entry 2): those two actions leave non-subscribers out unless the adviser includes them, and e-cards
        // are left alone. That default lives in the group actions (GroupSendAudience, below this class), NOT
        // here: this method's answer for one person picked by hand, and at send time, is unchanged.
        //
        // This rule used to live in PollDispatcher's SQL as well. It was removed from there on
        // 2026-08-17 -- correctly, because a second copy of a consent rule is exactly what this
        // file exists to prevent -- but the rule has to arrive HERE in the same change or the
        // deletion is a live exposure. It did not, for about an hour. Hence this comment.
        var isBulkBroadcast = channel is EmailChannel.Newsletter or EmailChannel.Poll;
        if (isBulkBroadcast && !client.IsNewsletterSubscribed) return true;

        return false;
    }

    // 624: a stop said before this contact existed, kept when an earlier contact with this address was
    // deleted (ContactOptOuts). It is the same stop on a new row, so nothing is swept and nobody is told, and
    // the date and the reason stay the person's. Here because this file is the one writer of EmailOptOutAt.
    public static void CarryOptOut(Client client, DateTime optedOutAt, string source)
    {
        client.EmailOptOutAt = optedOutAt;
        client.EmailOptOutSource = source.Length <= EmailOptOut.SourceMaxLength ? source : source[..EmailOptOut.SourceMaxLength];
        client.IsNewsletterSubscribed = false;
    }

    // Moved here from EmailPreferencesController so that the preferences page is no longer the ONLY
    // thing that can suppress. SendGrid's spamreport and unsubscribe events now call this too --
    // before, they set nothing, so someone who hit "this is spam" on a newsletter kept receiving
    // e-cards, e-letters, polls and Did You Know mail (JOBS-4, the CASL exposure).
    //
    // Idempotent by design: SendGrid redelivers events and a person can click unsubscribe twice.
    // A second pass must not re-retire queue items, re-cancel enrollments, or email the agent again.
    // 683 (W06-02): the sources that end "keep my greetings" for someone already opted out.
    public const string OneClickSource = "one-click";
    public static bool EndsGreetings(string? source)
    {
        var value = (source ?? string.Empty).Trim();
        if (string.Equals(value, OneClickSource, StringComparison.Ordinal)) return true;
        if (EmailOptOut.ReasonOf(value) != EmailOptOutReason.Unsubscribed) return true;
        // A provider's own report of the same button ("<provider>:unsubscribe:<kind>", "<provider>:group_unsubscribe:<kind>").
        var parts = value.Split(':');
        return parts.Length >= 2 && (parts[1] == "unsubscribe" || parts[1] == "group_unsubscribe");
    }

    public async Task<SuppressionResult> SuppressAllAsync(Client client, string source)
    {
        if (client == null) return new SuppressionResult(true, 0, 0);

        // 538: the reason is kept on the row, clipped to its column: a long source must never be the
        // thing that stops a suppression.
        var keptSource = (source ?? string.Empty).Trim();
        if (keptSource.Length > EmailOptOut.SourceMaxLength) keptSource = keptSource[..EmailOptOut.SourceMaxLength];

        if (client.EmailOptOutAt.HasValue)
        {
            // Already suppressed. Do not repeat the sweeps or the notification -- but DO make sure
            // the newsletter flag agrees, because the two mechanisms drifting apart is the exact
            // inconsistency Client.EmailOptOutAt was introduced to end.
            var changed = false;
            if (client.IsNewsletterSubscribed)
            {
                client.IsNewsletterSubscribed = false;
                changed = true;
            }
            // 538: and the person's own instruction outranks an address problem. Someone suppressed
            // for a bounce who then unsubscribes or reports spam -- about mail delivered before the
            // bounce; a complaint report can lag by days -- has said "stop", and that has to survive
            // the adviser correcting the address (LiftBounceSuppression). Never the other way round:
            // a bounce reported about someone who unsubscribed does not turn it into an address problem.
            if (EmailOptOut.ReasonOf(client) == EmailOptOutReason.Bounced && EmailOptOut.ReasonOf(keptSource) != EmailOptOutReason.Bounced)
            {
                client.EmailOptOutSource = keptSource;
                changed = true;
            }
            // 683 (W06-02): "keep my greetings" ends when the address bounces, when a card is reported as spam, or
            // when the mail app's own Unsubscribe button is pressed (the one-click request a greeting card carries).
            // This branch used to return without looking: the cards went on every year to an address that does not
            // exist, or to someone who had just reported one as spam. A footer link is not in this list; it opens
            // the preferences page, where the greetings box is the person's own choice.
            if (client.GreetingsOptInAt.HasValue && EndsGreetings(keptSource))
            {
                client.GreetingsOptInAt = null;
                changed = true;
            }
            if (changed)
            {
                client.UpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
            }
            return new SuppressionResult(true, 0, 0);
        }

        var now = DateTime.UtcNow;

        // 443: Gmail ignores dots and +tags, so the same person can exist twice for this agent under
        // variant spellings, and suppression is a per-ROW flag. An unsubscribe has to actually stop
        // the mail (CASL), so it is applied to every row that is the same person FOR THIS AGENT --
        // never to another adviser's row, whose consent is not ours to revoke. The rule is
        // gmail-only (CanonicalEmail); for any other domain this finds exact case-insensitive
        // duplicates only. The SQL narrows by domain so the in-memory canonical compare sees a
        // handful of rows, not the agent's whole book.
        var canonical = IPRO.Utility.CanonicalEmail.Canonical(client.Email);
        var isGmail = canonical.EndsWith("@gmail.com", StringComparison.Ordinal);
        var siblings = canonical.Length == 0
            ? new List<Client>()
            : (await _db.Clients
                .Where(c => c.AgentUserId == client.AgentUserId && c.Id != client.Id && c.EmailOptOutAt == null
                         && (isGmail
                             ? (c.Email.EndsWith("@gmail.com") || c.Email.EndsWith("@googlemail.com"))
                             : c.Email.ToLower() == canonical))
                .ToListAsync())
                .Where(c => IPRO.Utility.CanonicalEmail.Canonical(c.Email) == canonical)
                .ToList();

        var rows = new List<Client> { client };
        rows.AddRange(siblings);

        // Queued Did You Know mail is already scheduled and would otherwise still go out after they
        // unsubscribed. The dispatcher re-checks consent, but retiring the rows here means the Email
        // Activity screen shows the truth instead of a queue that silently never sends.
        var queued = new List<DidYouKnowEmailQueueItem>();
        // Same reasoning for drip campaigns: an active enrollment is a standing instruction to keep
        // mailing this client for weeks. Leaving it Active would show the agent a campaign that
        // appears to be running and silently sends nothing.
        var enrollments = new List<DripCampaignEnrollment>();

        foreach (var row in rows)
        {
            row.EmailOptOutAt = now;
            row.EmailOptOutSource = keptSource;
            row.GreetingsOptInAt = null;
            row.IsNewsletterSubscribed = false;
            row.UpdatedAt = now;

            queued.AddRange(await _db.DidYouKnowEmailQueueItems
                .Where(q => q.ClientId == row.Id && q.SentAtUtc == null)
                .ToListAsync());
            enrollments.AddRange(await _db.DripCampaignEnrollments
                .Where(e => e.ClientId == row.Id && e.Status == DripCampaignEnrollmentStatus.Active)
                .ToListAsync());
        }
        foreach (var item in queued)
        {
            item.SentAtUtc = now;
            item.Status = DidYouKnowQueueStatuses.Failed;
            item.FailureReason = "Recipient unsubscribed before this was sent.";
        }
        foreach (var enrollment in enrollments)
        {
            enrollment.Status = DripCampaignEnrollmentStatus.Cancelled;
            enrollment.CancelledAt = DateTime.UtcNow;   // M12: the CASL "when did we stop" answer
            enrollment.LastError = "Recipient unsubscribed from all email.";
        }

        await _db.SaveChangesAsync();

        _logger.LogInformation(
            "Client {ClientId} unsubscribed from all email via {Source}; {Siblings} same-person row(s) " +
            "suppressed with it, {Queued} queued item(s) retired, {Enrollments} drip enrollment(s) cancelled.",
            client.Id, source, siblings.Count, queued.Count, enrollments.Count);

        // Best effort, and deliberately last: an agent notification that fails must never make the
        // suppression itself fail. Suppression is the part with legal weight.
        foreach (var notifier in _notifiers)
        {
            try
            {
                await notifier.NotifyAgentAsync(client);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not notify agent {AgentId} that client {ClientId} unsubscribed. The unsubscribe itself succeeded.",
                    client.AgentUserId, client.Id);
            }
        }

        return new SuppressionResult(false, queued.Count, enrollments.Count);
    }

    public async Task<int> CancelSuppressedDripEnrollmentsAsync(int batchLimit = 500)
    {
        // SQL narrows (EmailOptOutAt is what suppression writes for every channel), IsSuppressed
        // DECIDES -- so if the drip channel's rule ever changes in the method above, this sweep
        // follows it instead of freezing today's rule into a query. M12: BOUNDED -- the sweep
        // runs at the top of every hourly drip tick, and an unbounded ToListAsync over every
        // suppressed enrollment ever created grows without limit; the remainder is simply next
        // tick's work.
        var candidates = await _db.DripCampaignEnrollments
            .Include(e => e.Client)
            .Where(e => e.Status == DripCampaignEnrollmentStatus.Active && e.Client.EmailOptOutAt != null)
            .OrderBy(e => e.Id)
            .Take(batchLimit)
            .ToListAsync();

        var cancelled = 0;
        foreach (var enrollment in candidates)
        {
            if (!IsSuppressed(enrollment.Client, EmailChannel.DripCampaign)) continue;
            enrollment.Status = DripCampaignEnrollmentStatus.Cancelled;
            enrollment.CancelledAt = DateTime.UtcNow;   // M12: the CASL "when did we stop" answer
            enrollment.LastError = "Client has unsubscribed; enrollment cancelled.";
            cancelled++;
        }

        if (cancelled > 0) await _db.SaveChangesAsync();
        return cancelled;
    }


    // Deliberately does NOT revive retired queue items or cancelled enrollments. Those were specific
    // sends the client was opted out of at the time; resubscribing is consent to receive future mail,
    // not a request to be sent the backlog they already missed.
    public async Task ResubscribeAsync(Client client)
    {
        if (client == null) return;

        client.EmailOptOutAt = null;
        client.EmailOptOutSource = string.Empty;
        client.GreetingsOptInAt = null;
        client.IsNewsletterSubscribed = true;
        client.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        _logger.LogInformation("Client {ClientId} resubscribed to email from the preferences page.", client.Id);
    }

    // 538. The newsletter flag is left alone on purpose: SuppressAllAsync cleared it, and whether this
    // person gets the newsletter again is the adviser's tick box on the same form, not ours to restore.
    // Retired queue items and cancelled enrollments stay retired, as with a resubscribe.
    public bool LiftBounceSuppression(Client client)
    {
        if (client == null || !client.EmailOptOutAt.HasValue) return false;
        if (EmailOptOut.ReasonOf(client) != EmailOptOutReason.Bounced) return false;

        client.EmailOptOutAt = null;
        client.EmailOptOutSource = string.Empty;
        client.UpdatedAt = DateTime.UtcNow;

        _logger.LogInformation("Client {ClientId}: the address that bounced was replaced, so the bounce suppression was lifted.", client.Id);
        return true;
    }

    public async Task<string> GetOrCreateTokenAsync(Client client)
    {
        if (!string.IsNullOrWhiteSpace(client.EmailPreferencesToken)) return client.EmailPreferencesToken;

        // 32 bytes of CSPRNG, URL-safe. This token is the only thing standing between a stranger and
        // unsubscribing someone else's client, so it is generated the same way as the other
        // security-sensitive tokens in this codebase rather than from Guid or Random.
        var bytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToBase64String(bytes)
            .Replace("+", "-").Replace("/", "_").TrimEnd('=');

        // 683 (audit 2026-11-26, L01-11): the token is written only where the row has none yet, and the stored one is
        // what this email uses. Two senders mailing one client for the first time at once each made a token and each
        // saved it; the later save won, and the email carrying the other had an unsubscribe link and a one-click
        // header that opened nothing.
        if (client.Id > 0)
        {
            var written = await _db.Clients
                .Where(c => c.Id == client.Id && c.EmailPreferencesToken == string.Empty)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.EmailPreferencesToken, token));
            if (written == 0)
            {
                var stored = await _db.Clients.AsNoTracking()
                    .Where(c => c.Id == client.Id)
                    .Select(c => c.EmailPreferencesToken)
                    .FirstOrDefaultAsync();
                if (!string.IsNullOrWhiteSpace(stored)) token = stored;
            }
        }

        client.EmailPreferencesToken = token;
        client.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return token;
    }

    // Built against the platform host, exactly like NewsLetterDispatcher.BuildUnsubscribeUrl. The
    // link must keep working after an agent changes or drops a custom domain -- a dead unsubscribe
    // link in mail already delivered is worse than a slightly less branded one.
    public string BuildPreferencesUrl(string token) =>
        $"{IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(_configuration)}/email-preferences?token={Uri.EscapeDataString(token)}";
}

// 683 (audit 2026-11-26, W05-08): who a GROUP action reaches, and the words the adviser reads about it.
//
// Enroll Group on a campaign, and Select all on the e-letter page, reached every member who had not opted out of
// all email, including contacts who never subscribed to the adviser's mailings (a website lead who did not tick
// the newsletter box). The owner's decision (2026-12-01, entry 2): a group action leaves the non-subscribers
// out, says how many, and lets the adviser include them, because the adviser knows which are their own clients.
//
// What this does NOT change: IsSuppressed above (one person picked by hand is reached as before, and the send
// itself asks the same question it always did), e-cards (a greeting is not a marketing mailing: their page is
// untouched), and the opt-out: someone who opted out of all email is never reached, included or not. That part
// is IsSuppressed's, at enrolment and again at every send.
//
// It sits in this file because it reads the two consent fields; the wording is here, once, because the words
// that let an adviser include non-subscribers may be reviewed by the owner's lawyer.
public static class GroupSendAudience
{
    // Opted out of all email. Never reached by a group action, whatever the adviser chooses.
    public static bool HasOptedOut(Client client) => client.EmailOptOutAt.HasValue;

    // Left out of a group action unless the adviser includes them: has an email address, has not opted out of all
    // email, and is not subscribed to the adviser's mailings. The flag's default is false, so this is "never
    // subscribed" as much as "said no": the adviser is the one who knows which.
    public static bool IsNotSubscribed(Client client) =>
        !string.IsNullOrWhiteSpace(client.Email) && !HasOptedOut(client) && !client.IsNewsletterSubscribed;

    // "14 of these 40 have not subscribed to your mailings" -- {0} left out, {1} the people the action could reach.
    // Two forms so that a page's script can fill the numbers in itself (the e-letter page counts as boxes are ticked).
    public const string NotSubscribedOne = "{0} of these {1} has not subscribed to your mailings";
    public const string NotSubscribedMany = "{0} of these {1} have not subscribed to your mailings";

    public static string NotSubscribedSentence(int notSubscribed, int total) =>
        string.Format(notSubscribed == 1 ? NotSubscribedOne : NotSubscribedMany, notSubscribed, total);

    // Beside the button that includes them. The judgement is the adviser's.
    public const string IncludeAdvice = "You know your own contacts: include them only if they agreed to receive your emails.";

    // The one way to include them, on each page.
    public const string EnrollThemToo = "Enroll them too";
    public const string SelectThemToo = "Select them too";
}
