using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPRO.Web.Controllers;

// 488 (2026-09-14): the receiving end of the platform's own open and click tracking. See
// EmailTrackingLinks for why it exists and how the links are built.
//
//   GET /t/o/{kind}/{token}.gif   the pixel  -> stamps OpenedAt, answers with a 1x1 GIF, always
//   GET /t/c/{kind}/{token}?u&s   the redirect -> checks the signature, stamps ClickedAt, 302s to u
//
// Anonymous by nature (a mail client loads the pixel, a reader follows the link) and reserved on
// every host in Program.cs (IsNeverShadowedPrefix "t"), because these addresses sit in people's
// inboxes for years and must keep working whatever an agent later names a page.
//
// Recording goes through the SAME two recorders the provider webhooks feed, with the same event
// names ("open" / "click"), so Email Activity, the roll-ups and the SendGrid rollback path all stay
// one vocabulary. A hit on a token that matches nothing is not an error and is not reported to the
// caller: the pixel is served regardless, so the endpoint cannot be used to discover which tokens
// exist, and a broken-image glyph never appears in a card.
[AllowAnonymous]
[Route("t")]
public class EmailTrackingController : Controller
{
    // A 1x1 transparent GIF, 43 bytes. The smallest thing every mail client will load.
    private static readonly byte[] Gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");

    private readonly IPRODbContext _db;
    private readonly INewsLetterService _newsletters;
    private readonly IEmailDeliveryTracker _tracker;
    private readonly IConfiguration _configuration;
    private readonly ILogger<EmailTrackingController> _logger;

    public EmailTrackingController(
        IPRODbContext db,
        INewsLetterService newsletters,
        IEmailDeliveryTracker tracker,
        IConfiguration configuration,
        ILogger<EmailTrackingController> logger)
    {
        _db = db;
        _newsletters = newsletters;
        _tracker = tracker;
        _configuration = configuration;
        _logger = logger;
    }

    [HttpGet("o/{kind}/{token}.gif")]
    public async Task<IActionResult> Open(string kind, string token)
    {
        NeverCache();
        // 678 (audit 2026-11-24 D-2): only on iPro's own address, where every email's links are made.
        if (!IPRO.Web.Infrastructure.PortalUrlHelper.IsTrackingHost(Request.Host.Host, _configuration)) return NotFound();
        // 683 (audit 2026-11-26, X02-01): no limit counts this address (mail apps load the pixel for every reader
        // through a few proxy addresses), so a visitor asking for one invented token after another had a database
        // read each time, as often as they liked. Tokens that match no email are counted per visitor (MissLimit), and
        // past the allowance the read is left out, until the minute is over. A token that matches is never counted,
        // and takes a miss back. The miss itself is still served the picture, as always: the answer does not say
        // which tokens exist. (The link below is not counted: a wrong signature costs no read, and a reader's signed
        // link must never be refused.)
        // The review of batch 31: past the allowance the answer was 429 with a sentence, which a mail app shows as a
        // broken picture in a real reader's email (readers share the proxy's address with whoever is guessing). The
        // picture is now served all the same, with the same headers as any open; only the read and the record are
        // left out, so an open in that minute is not counted. Nobody sees a broken picture.
        var visitor = IPRO.Web.Infrastructure.MissLimit.KeyFor(MissDoor, HttpContext);
        var now = DateTime.UtcNow;
        if (IPRO.Web.Infrastructure.MissLimit.IsOver(visitor, IPRO.Web.Infrastructure.MissLimit.TrackingMissesAMinute, now))
            return File(Gif, "image/gif");

        if (await RecordSafelyAsync(kind, token, "open", "platform pixel"))
            IPRO.Web.Infrastructure.MissLimit.Hit(visitor, now);
        else
            IPRO.Web.Infrastructure.MissLimit.Miss(visitor, IPRO.Web.Infrastructure.MissLimit.TrackingMissesAMinute, now);
        return File(Gif, "image/gif");
    }

    internal const string MissDoor = "email-tracking";

    [HttpGet("c/{kind}/{token}")]
    public async Task<IActionResult> Click(string kind, string token, string? u, string? s)
    {
        NeverCache();

        // 678 (audit 2026-11-24 D-2): every email's links are made on iPro's own address (WebAppUrlHelper), but /t
        // answered on every host, and the signature does not cover the host: one adviser's signed link redirected from
        // any other adviser's domain, or any free address, turning them into a redirect for phishing their clients.
        if (!IPRO.Web.Infrastructure.PortalUrlHelper.IsTrackingHost(Request.Host.Host, _configuration)) return NotFound();

        // Signed by the platform at send time, or it does not redirect: without this check the
        // endpoint would be an open redirector on app.iproadvisers.com. IsTrackable is the same
        // rule that decided what was rewritten, so a target that could never have been signed is
        // refused even before the signature is looked at.
        // 493: verified against the signing key AND the previous one (Email__TrackingSigningKeyPrevious),
        // so the key can be rotated without every link already in an inbox answering "not valid".
        var keys = EmailTrackingLinks.VerificationKeys(_configuration);
        if (string.IsNullOrWhiteSpace(u)
            || keys.Count == 0
            || !EmailTrackingLinks.IsTrackable(u)
            || !EmailTrackingLinks.VerifySignature(kind ?? string.Empty, token ?? string.Empty, u, s, keys))
        {
            return BadRequest("This link is not valid.");
        }

        // 632 M-1 (2026-11-24): a signed link opens only while the email it came in is still on record.
        // The signature never expires (an expiry would break real links in old emails), so until now a
        // link worked forever, whatever became of the account that sent it -- and anyone with an
        // account could send themselves a signed link to any address. A token that matches no
        // recipient row (the adviser's data erased, the client erased, the send gone) is refused.
        // If the database cannot be read the reader still gets the page: that is not the link's fault.
        if (!await RecordSafelyAsync(kind, token, "click", "platform redirect"))
        {
            return StatusCode(StatusCodes.Status410Gone, "This link is no longer available.");
        }
        // 683 (audit 2026-11-26, W06-12): the address in the Location header must be ASCII. A link to an accented page
        // (example.ca/a-propos with an accent) answered 500, because the server refuses a header with such a character.
        return Redirect(AsciiLocation(u));
    }

    // 683 (W06-12): the same address in the form a browser sends: the host in Punycode, the rest percent-encoded.
    // An all-ASCII address goes out exactly as it was signed, character for character.
    public static string AsciiLocation(string target)
    {
        if (IsAscii(target)) return target;
        var trimmed = target.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return EscapeNonAscii(trimmed);

        var userInfo = uri.GetComponents(UriComponents.UserInfo, UriFormat.UriEscaped);
        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        var built = uri.Scheme + "://"
            + (userInfo.Length > 0 ? userInfo + "@" : string.Empty)
            + host
            + (uri.IsDefaultPort ? string.Empty : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))
            + uri.GetComponents(UriComponents.PathAndQuery | UriComponents.Fragment, UriFormat.UriEscaped);
        // Whatever Uri left as it was is percent-encoded here, so the header can never carry a non-ASCII character.
        return EscapeNonAscii(built);
    }

    private static bool IsAscii(string value)
    {
        foreach (var ch in value)
        {
            if (ch > 0x7F) return false;
        }
        return true;
    }

    private static string EscapeNonAscii(string value)
    {
        var sb = new System.Text.StringBuilder(value.Length);
        var i = 0;
        while (i < value.Length)
        {
            if (value[i] <= 0x7F)
            {
                sb.Append(value[i]);
                i++;
                continue;
            }
            var start = i;
            while (i < value.Length && value[i] > 0x7F) i++;
            foreach (var b in System.Text.Encoding.UTF8.GetBytes(value.Substring(start, i - start)))
            {
                sb.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        return sb.ToString();
    }

    // Mail clients and their image proxies cache aggressively; a cached pixel is an open that is
    // never seen. Likewise a cached redirect would skip the click.
    private void NeverCache()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, max-age=0, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
    }

    // Recording must never break the response: the reader still gets the image or the page even
    // if the database is having a moment. The loss is one open or click, logged.
    // 632 M-1: answers whether the token belongs to an email on record -- true when the database could
    // not be read, so an outage never turns a real link away.
    private async Task<bool> RecordSafelyAsync(string? kind, string? token, string eventName, string reason)
    {
        // The column default is '' on rows that were never sent or pre-date 488. An empty token in
        // the URL must not match them -- the same trap EmailPreferencesController guards against.
        if (string.IsNullOrWhiteSpace(token)) return false;

        try
        {
            return await RecordAsync((kind ?? string.Empty).Trim().ToLowerInvariant(), token.Trim(), eventName, reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Platform tracking could not record '{Event}' for a {Kind} token.", eventName, kind);
            return true;
        }
    }

    // One lookup per kind, on the indexed TrackingToken column of that kind's table. The kind is
    // in the URL, so no cross-table search is needed (unlike the ACS webhook, which only has a
    // message id). The provider message id already on the row is passed through so the recorders
    // behave exactly as they do for a provider event.
    // 632 M-1: true when a row of that kind carries the token (recorded or not), false otherwise.
    private async Task<bool> RecordAsync(string kind, string token, string eventName, string reason)
    {
        var now = DateTime.UtcNow;
        switch (kind)
        {
            case "newsletter":
            {
                var row = await _db.NewsLetterRecipients.AsNoTracking()
                    .Where(r => r.TrackingToken == token)
                    .Select(r => new { r.Id, r.SendGridMessageId, r.OpenedAt, r.ClickedAt, Sent = r.SentAt }).FirstOrDefaultAsync();
                if (row != null && !AlreadyRecorded(eventName, row.OpenedAt, row.ClickedAt) && !IsArrivalCheck(eventName, row.Sent, now))
                    await _newsletters.RecordRecipientEventAsync(row.Id, eventName, NullIfEmpty(row.SendGridMessageId), reason, now);
                return row != null;
            }
            case "drip":
            {
                var row = await _db.DripCampaignStepSends.AsNoTracking()
                    .Where(r => r.TrackingToken == token)
                    .Select(r => new { r.Id, r.SendGridMessageId, r.OpenedAt, r.ClickedAt, Sent = r.SentAt }).FirstOrDefaultAsync();
                if (row != null && !AlreadyRecorded(eventName, row.OpenedAt, row.ClickedAt) && !IsArrivalCheck(eventName, row.Sent, now))
                    await _newsletters.RecordDripStepEventAsync(row.Id, eventName, NullIfEmpty(row.SendGridMessageId), reason, now);
                return row != null;
            }
            case "ecard":
            {
                var row = await _db.ECardRecipients.AsNoTracking()
                    .Where(r => r.TrackingToken == token)
                    .Select(r => new { r.Id, r.SendGridMessageId, r.OpenedAt, r.ClickedAt, Sent = r.SentAt }).FirstOrDefaultAsync();
                if (row != null && !AlreadyRecorded(eventName, row.OpenedAt, row.ClickedAt) && !IsArrivalCheck(eventName, row.Sent, now))
                    await _tracker.RecordAsync("ecard", row.Id, eventName, NullIfEmpty(row.SendGridMessageId), reason, now);
                return row != null;
            }
            case "eletter":
            {
                var row = await _db.ELetterRecipients.AsNoTracking()
                    .Where(r => r.TrackingToken == token)
                    .Select(r => new { r.Id, r.SendGridMessageId, r.OpenedAt, r.ClickedAt, Sent = r.SentAt }).FirstOrDefaultAsync();
                if (row != null && !AlreadyRecorded(eventName, row.OpenedAt, row.ClickedAt) && !IsArrivalCheck(eventName, row.Sent, now))
                    await _tracker.RecordAsync("eletter", row.Id, eventName, NullIfEmpty(row.SendGridMessageId), reason, now);
                return row != null;
            }
            case "poll":
            {
                var row = await _db.PollRecipients.AsNoTracking()
                    .Where(r => r.TrackingToken == token)
                    .Select(r => new { r.Id, r.SendGridMessageId, r.OpenedAt, r.ClickedAt, Sent = r.SentAt }).FirstOrDefaultAsync();
                if (row != null && !AlreadyRecorded(eventName, row.OpenedAt, row.ClickedAt) && !IsArrivalCheck(eventName, row.Sent, now))
                    await _tracker.RecordAsync("poll", row.Id, eventName, NullIfEmpty(row.SendGridMessageId), reason, now);
                return row != null;
            }
            case "didyouknow":
            {
                var row = await _db.DidYouKnowEmailQueueItems.AsNoTracking()
                    .Where(r => r.TrackingToken == token)
                    .Select(r => new { r.Id, r.SendGridMessageId, r.OpenedAt, r.ClickedAt, Sent = r.SentAtUtc }).FirstOrDefaultAsync();
                if (row != null && !AlreadyRecorded(eventName, row.OpenedAt, row.ClickedAt) && !IsArrivalCheck(eventName, row.Sent, now))
                    await _tracker.RecordAsync("didyouknow", row.Id, eventName, NullIfEmpty(row.SendGridMessageId), reason, now);
                return row != null;
            }
            // Anything else (a mistyped or invented kind) is served the image and recorded nowhere.
        }
        return false;
    }

    // 493: opens and clicks are write-once milestones. A replayed pixel -- a mail client re-fetching
    // it, or anyone who has the URL -- costs the one indexed read above and nothing else: never the
    // recorder's read-modify-write of the row and the roll-up recount of the whole send again.
    private static bool AlreadyRecorded(string eventName, DateTime? openedAt, DateTime? clickedAt) =>
        eventName == "click" ? clickedAt != null : openedAt != null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    // 545 (2026-10-03): an image load in the first minute after the send is the receiving mail system
    // checking the email as it arrives, not a person reading it. On the Amazon pilot the owner's two
    // birthday cards each read "Opened" two seconds after they were sent -- a load from a server in San
    // Francisco, before anyone had looked -- and since an open is write-once, his own opens a minute
    // later (through Gmail's image servers) never showed: "I could delete the email without reading it
    // ... but the agent thinks it was read." Such a load is not recorded; the reader's later load is.
    // 683 (audit 2026-11-26, W06-13): a click in that first minute is not recorded either. Mail gateways follow every
    // link of an email as it arrives, and a click also stamps the open, so the email read "Opened" and "Clicked" two
    // seconds after sending though nobody looked, and the write-once stamps then hid the real open. The link still
    // opens its page; only the record waits for a later click.
    public static readonly TimeSpan ArrivalCheckWindow = TimeSpan.FromSeconds(60);

    private static bool IsArrivalCheck(string eventName, DateTime? sentAt, DateTime now) =>
        (eventName == "open" || eventName == "click") && sentAt.HasValue && now - sentAt.Value < ArrivalCheckWindow;
}
