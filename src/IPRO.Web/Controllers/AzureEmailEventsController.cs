using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

// TODO 433 -- the second half of the ACS migration. This is the Event Grid counterpart to the old
// NewsletterController.SendGridEvents, which was removed with SendGrid in batch 32 (683, X06-13).
//
// THE STRUCTURAL DIFFERENCE. SendGrid echoed our own ids back to us in custom args, so the webhook
// could read newsletter_recipient_id and route directly. ACS returns only its own messageId, so
// correlation goes the other way: every dispatcher already persists the send's ProviderMessageId on
// its recipient row, and we look the row up by that id across all six senders. Miss one table and
// that sender's events are silently discarded -- the exact bug that left the Card & Letter
// "Delivered" columns blank for their entire existence until 2026-08-08.
//
// WHAT ACS DOES NOT SEND, AND WHY IT MATTERS. Two event types, seven statuses, and NONE of them is
// a spam complaint or an unsubscribe. Under SendGrid, "mark as spam" in Gmail reached us as
// spamreport and suppressed the client across every channel; ACS will never tell us. Our own
// unsubscribe links are provider-independent and still carry consent, so the legal path is intact
// -- but the complaint-driven path is genuinely gone. Recorded as a known gap in TODO 433 rather
// than pretended away.
//
// THE COMPENSATION (owner-approved 2026-08-31). A hard bounce now suppresses, which nothing did
// before: SendGrid's bounce set a status and stopped there. A months-long bounce rate is precisely
// what got the SendGrid account terminated, so continuing to mail an address that does not exist is
// the behaviour that destroys sender reputation. Quarantined and FilteredSpam deliberately do NOT
// suppress -- those are the RECEIVING ORGANISATION's filter, not the person's choice, and cutting
// someone off because their employer's filter caught one newsletter would be actively wrong.
[AllowAnonymous]
public class AzureEmailEventsController : Controller
{
    // 531: the message-id correlation, the recording and the hard-bounce suppression are shared with
    // the Amazon SES endpoint (EmailEventCorrelation), so both providers' reports land the same way.
    private readonly EmailEventCorrelation _correlation;
    private readonly IPRODbContext _db;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AzureEmailEventsController> _logger;

    public AzureEmailEventsController(
        IPRODbContext db,
        INewsLetterService newsletters,
        IEmailDeliveryTracker deliveryTracker,
        IEmailConsentService consent,
        IConfiguration configuration,
        ILogger<AzureEmailEventsController> logger)
    {
        _correlation = new EmailEventCorrelation(db, newsletters, deliveryTracker, consent, logger);
        _db = db;
        _configuration = configuration;
        _logger = logger;
    }

    internal const string MissDoor = "azure-email-events";

    private const string DeliveryReportEvent = "Microsoft.Communication.EmailDeliveryReportReceived";
    private const string EngagementEvent = "Microsoft.Communication.EmailEngagementTrackingReportReceived";
    private const string ValidationEvent = "Microsoft.EventGrid.SubscriptionValidationEvent";

    [HttpPost]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Index()
    {
        // Event Grid cannot authenticate as a user, so this action is anonymous and must carry its
        // own secret. Compared in fixed time: a length-or-prefix comparison on a shared secret is
        // a timing oracle.
        var expected = _configuration["Email:AzureEventWebhookSecret"];
        if (string.IsNullOrWhiteSpace(expected))
        {
            // 683 (audit 2026-11-26, X02-05): said once in EndpointRateLimits.RefusalLogQuiet, not for every call.
            if (EndpointRateLimits.FirstRefusalInQuietPeriod(MissDoor + " not-configured", DateTime.UtcNow))
                _logger.LogWarning("Rejected ACS email event call: Email:AzureEventWebhookSecret is not configured. (Said once an hour.)");
            return Unauthorized();
        }
        var presented = Request.Query["secret"].ToString();
        if (!FixedTimeEquals(presented, expected))
        {
            // 683 (audit 2026-11-26, X02-05): no limit counts this address (Event Grid reports from shared addresses,
            // in bursts), so a stranger posting a wrong secret in a loop was served every time and wrote a warning
            // every time, among which a real rejected report was lost. A wrong secret is now logged once per
            // address in EndpointRateLimits.RefusalLogQuiet, and past MissLimit.WrongSecretsAMinute from one address
            // the answer is 429. A call with the right secret never comes here, so it is never counted or refused.
            var now = DateTime.UtcNow;
            var visitor = MissLimit.KeyFor(MissDoor, HttpContext);
            var over = MissLimit.Miss(visitor, MissLimit.WrongSecretsAMinute, now);
            if (EndpointRateLimits.FirstRefusalInQuietPeriod(visitor, now))
                _logger.LogWarning("Rejected ACS email event call from {Visitor}: shared secret did not match. (Further ones from this address are not logged for an hour.)", IPRO.Utility.RateLimitVisitor.Key(HttpContext));
            return over ? MissLimit.Refused(Response) : Unauthorized();
        }

        string rawBody;
        using (var reader = new StreamReader(Request.Body))
        {
            rawBody = await reader.ReadToEndAsync();
        }

        JsonDocument document;
        try { document = JsonDocument.Parse(rawBody); }
        catch (JsonException) { return BadRequest(); }

        using (document)
        {
            var events = document.RootElement;
            if (events.ValueKind != JsonValueKind.Array) return BadRequest();

            var suppressionEventFailed = false;

            foreach (var item in events.EnumerateArray())
            {
                var eventType = ReadString(item, "eventType");

                // The handshake. Event Grid will not deliver a single real event until the endpoint
                // echoes this back, and it arrives in the same array shape as everything else.
                if (string.Equals(eventType, ValidationEvent, StringComparison.OrdinalIgnoreCase))
                {
                    var code = item.TryGetProperty("data", out var vd) ? ReadValidationCode(eventType, vd.GetRawText()) : null;
                    if (code is not null)
                    {
                        _logger.LogInformation("ACS email events: completed the Event Grid subscription validation handshake.");
                        return Ok(new { validationResponse = code });
                    }
                    continue;
                }

                // Read the status OUTSIDE the guard: the catch has to know whether what just failed
                // was the event class that drives suppression, and it cannot ask afterwards (H8).
                string statusForClassification = string.Empty;
                try
                {
                    if (item.TryGetProperty("data", out var d0))
                        statusForClassification = ReadString(d0, "status");
                }
                catch { /* classification is best-effort */ }

                try
                {
                    if (!item.TryGetProperty("data", out var data)) continue;

                    var messageId = ReadString(data, "messageId");
                    if (string.IsNullOrWhiteSpace(messageId)) continue;

                    string? mapped;
                    string reason;
                    DateTime occurredAt;
                    var isDelivery = string.Equals(eventType, DeliveryReportEvent, StringComparison.OrdinalIgnoreCase);

                    if (isDelivery)
                    {
                        var status = ReadString(data, "status");
                        mapped = MapDeliveryStatus(status);
                        reason = data.TryGetProperty("deliveryStatusDetails", out var det)
                            ? ReadString(det, "statusMessage")
                            : string.Empty;
                        occurredAt = ReadTimestamp(data, "deliveryAttemptTimeStamp");
                    }
                    else if (string.Equals(eventType, EngagementEvent, StringComparison.OrdinalIgnoreCase))
                    {
                        mapped = MapEngagementType(ReadString(data, "engagementType"));
                        reason = string.Empty;
                        occurredAt = ReadTimestamp(data, "userActionTimeStamp");
                    }
                    else
                    {
                        continue; // an event type we do not consume
                    }

                    // An unrecognised status is IGNORED, never coerced: writing "dropped" for
                    // something Microsoft adds later would mark good mail as failed.
                    if (mapped is null) continue;

                    var match = await _correlation.ResolveByMessageIdAsync(messageId);
                    if (match is null)
                    {
                        // Normal and harmless: transactional mail (receipts, reminders, lead
                        // notifications) has no tracked recipient row.
                        continue;
                    }

                    // TODO 736 (9) (2026-12-06, review BE-7; 683, W06-13): an open or a click the provider reports from
                    // the first minute after the send is the receiving mail system checking the email as it arrives,
                    // not a person. iPro's own pixel and links have left those out since 545 and W06-13; the provider's
                    // report was recorded whenever it came, and its write-once stamp then hid the reader's real open.
                    if (!isDelivery && await IsArrivalCheckAsync(_db, match.Value, occurredAt)) continue;

                    // 683 (audit 2026-11-26, W06-14): the suppression goes first, and the provider's reason is clipped to
                    // the column. A long diagnostic used to fail the record's save, and the suppression after it never ran.
                    if (isDelivery && ShouldSuppressOnStatus(ReadString(data, "status")))
                    {
                        await _correlation.SuppressForHardBounceAsync(match.Value, messageId, "acs");
                    }

                    await _correlation.RecordAsync(match.Value, mapped, messageId, SesEmailEventsController.ClipReason(reason), occurredAt, "acs");
                }
                catch (Exception ex)
                {
                    // 683 (audit 2026-11-26, W06-14): let go of whatever the failed event left in the context. A row that
                    // failed to save stays tracked as changed, and every later event in the batch failed on its save.
                    _db.ChangeTracker.Clear();
                    if (ShouldSuppressOnStatus(statusForClassification))
                    {
                        suppressionEventFailed = true;
                        _logger.LogError(ex,
                            "ACS email events: a HARD BOUNCE could not be processed. Withholding the " +
                            "acknowledgement so Event Grid redelivers -- duplicated delivery statistics " +
                            "are recoverable, an address we keep mailing after it bounced is what ends " +
                            "a sending account.");
                    }
                    else
                    {
                        _logger.LogError(ex, "ACS email events: one event in the batch could not be processed and was skipped.");
                    }
                }
            }

            if (!ShouldAcknowledge(suppressionEventFailed))
            {
                // 503, not 500: "try me again", not "this request was malformed".
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }

        return Ok();
    }

    // ---- the pure decisions, testable without a request ---------------------------------------

    // ACS's seven delivery statuses onto the vocabulary the recorders already speak. Anything
    // unrecognised returns null and is skipped rather than guessed at.
    public static string? MapDeliveryStatus(string? acsStatus) => acsStatus?.Trim().ToLowerInvariant() switch
    {
        "delivered" => "delivered",
        "bounced" => "bounce",          // hard bounce: the address or domain does not exist
        "suppressed" => "dropped",      // ACS refused to send: this address hard-bounced before
        "failed" => "dropped",          // terminal non-delivery
        "quarantined" => "dropped",     // the receiver quarantined it as spam/bulk/phishing
        "filteredspam" => "dropped",    // the receiver rejected it as spam
        "expanded" => "processed",      // distribution group expanded; delivery still in flight
        _ => null
    };

    public static string? MapEngagementType(string? engagementType) => engagementType?.Trim().ToLowerInvariant() switch
    {
        "view" => "open",
        "click" => "click",
        _ => null
    };

    // TODO 736 (9): true when the provider's open or click happened inside EmailTrackingController.ArrivalCheckWindow
    // of the row's own send time (or before it was stamped). A row with no send time is recorded as before. The time
    // compared is the provider's own time of the action, not the time its report arrived: reports come late.
    public static async Task<bool> IsArrivalCheckAsync(IPRODbContext db, EmailEventCorrelation.TrackedMatch match, DateTime occurredAt)
    {
        var id = match.Id;
        var sentAt = match.Kind switch
        {
            EmailEventCorrelation.TrackedKind.Newsletter => await db.NewsLetterRecipients.AsNoTracking().Where(r => r.Id == id).Select(r => r.SentAt).FirstOrDefaultAsync(),
            EmailEventCorrelation.TrackedKind.DripStep => await db.DripCampaignStepSends.AsNoTracking().Where(r => r.Id == id).Select(r => r.SentAt).FirstOrDefaultAsync(),
            EmailEventCorrelation.TrackedKind.ECard => await db.ECardRecipients.AsNoTracking().Where(r => r.Id == id).Select(r => r.SentAt).FirstOrDefaultAsync(),
            EmailEventCorrelation.TrackedKind.ELetter => await db.ELetterRecipients.AsNoTracking().Where(r => r.Id == id).Select(r => r.SentAt).FirstOrDefaultAsync(),
            EmailEventCorrelation.TrackedKind.Poll => await db.PollRecipients.AsNoTracking().Where(r => r.Id == id).Select(r => r.SentAt).FirstOrDefaultAsync(),
            EmailEventCorrelation.TrackedKind.DidYouKnow => await db.DidYouKnowEmailQueueItems.AsNoTracking().Where(r => r.Id == id).Select(r => r.SentAtUtc).FirstOrDefaultAsync(),
            EmailEventCorrelation.TrackedKind.Invoice => await db.ClientInvoiceEmails.AsNoTracking().Where(r => r.Id == id).Select(r => r.SentAt).FirstOrDefaultAsync(),
            _ => (DateTime?)null
        };
        return sentAt.HasValue && occurredAt - sentAt.Value < EmailTrackingController.ArrivalCheckWindow && sentAt.Value - occurredAt < ArrivalCheckBeforeSend;
    }

    // Review fix (batch 24, finding 9): "before it was stamped" is the moment between the provider taking the email and
    // the row getting its send time. An action timed further back than this is not that moment, and is recorded.
    public static readonly TimeSpan ArrivalCheckBeforeSend = TimeSpan.FromMinutes(5);

    // ONLY a hard bounce. Quarantined and FilteredSpam are the receiving organisation's filter, not
    // the recipient's decision -- see the header comment.
    // 683 (audit 2026-11-26, W06-19): Suppressed is Azure refusing an address it already holds a hard bounce for, often
    // from a message iPro keeps no row of; it suppresses the client the same way, so the adviser is told to fix the address.
    public static bool ShouldSuppressOnStatus(string? acsStatus) =>
        string.Equals(acsStatus?.Trim(), "Bounced", StringComparison.OrdinalIgnoreCase)
        || string.Equals(acsStatus?.Trim(), "Suppressed", StringComparison.OrdinalIgnoreCase);

    // 200 tells Event Grid "recorded -- never send it again". Only an unprocessed event that drives
    // suppression may withhold it.
    public static bool ShouldAcknowledge(bool suppressionEventFailed) => !suppressionEventFailed;

    public static string? ReadValidationCode(string? eventType, string? dataJson)
    {
        if (!string.Equals(eventType, ValidationEvent, StringComparison.OrdinalIgnoreCase)) return null;
        if (string.IsNullOrWhiteSpace(dataJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            return doc.RootElement.TryGetProperty("validationCode", out var v) ? v.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static bool FixedTimeEquals(string presented, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(presented ?? string.Empty),
            Encoding.UTF8.GetBytes(expected ?? string.Empty));

    private static string ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static DateTime ReadTimestamp(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(value.GetString(), out var parsed)
            ? parsed.UtcDateTime
            : DateTime.UtcNow;
}
