using Azure;
using Azure.Communication.Email;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPRO.Email;

// Azure Communication Services implementation of IEmailService, adopted 2026-08-30 after Twilio
// suspended the SendGrid account without notice mid-runway (TODO item 431). SendGridEmailService
// stays in the tree; Program.cs switches on EmailSettings.Provider so a provider incident is a
// config flip, not a deploy.
//
// The transient/permanent classification below is the SAME contract the SendGrid implementation
// earned through H7 and JOBS-5/8: account-level failures (401/403/429/5xx, missing config) are
// "not right now" and the send deserves another attempt; payload/recipient 4xxs are permanent
// because retrying the same send IS spam. The drip and newsletter retry machinery depends on
// this split staying identical across providers.
public class AzureEmailService : IEmailService
{
    private readonly EmailSettings _settings;
    private readonly ILogger<AzureEmailService> _logger;
    private readonly EmailSendGate _gate;

    public AzureEmailService(IOptions<EmailSettings> settings, ILogger<AzureEmailService> logger, EmailSendGate gate)
    {
        _settings = settings.Value;
        _logger = logger;
        _gate = gate;
    }

    // Same seam pattern as SendGridEmailService.ClientFactory: production builds the real client;
    // tests substitute a stub so the REAL classification below is what gets exercised.
    internal Func<string, EmailClient> ClientFactory = connectionString => new EmailClient(connectionString);

    // 493: the longest any send waits at the gate. Past this the answer is Deferred, and the caller
    // decides -- a blast loop pauses and resumes on a later pass, a web request answers honestly.
    private TimeSpan MaxSlotWait => TimeSpan.FromSeconds(Math.Max(1, _settings.MaxSlotWaitSeconds));

    public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
        (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

    public async Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
    {
        try
        {
            if (!IsConfigured())
            {
                // 683 (audit 2026-11-26, X04-02): no recipient address in a Warning or Error line (EmailSendText.Recipient).
                // X04-03: the adviser reads a plain sentence; the setting to check is in Detail, for logs and SuperAdmin.
                _logger.LogWarning("Azure email is not configured. Email to {Recipient} was not sent.", EmailSendText.Recipient(toEmail, customArgs));
                return EmailSendResult.FailedTransient(EmailSendText.NotAvailable, "Azure email is not configured. Check Email__AzureCommunicationConnectionString in Azure app settings.");
            }

            if (string.IsNullOrWhiteSpace(_settings.FromEmail))
            {
                // X04-03: logged here, because the sentence the caller gets no longer says what is missing.
                _logger.LogWarning("The sender email is missing (Email__FromEmail). Email to {Recipient} was not sent.", EmailSendText.Recipient(toEmail, customArgs));
                return EmailSendResult.FailedTransient(EmailSendText.NotAvailable, "Sender email is missing. Check Email__FromEmail in Azure app settings.");
            }

            if (string.IsNullOrWhiteSpace(toEmail))
            {
                return EmailSendResult.Failed(EmailSendText.NoRecipient);
            }

            var message = BuildMessage(new[] { new EmailRecipient(toEmail, toName) }, subject, htmlBody, textBody);
            // Reply-To is whatever the caller gave, which on every client-facing channel is the sending
            // adviser's own address: a client's reply must reach their adviser. 440 (2026-09-01) had
            // swapped a free-webmail address for the support one to dodge SpamAssassin's
            // FREEMAIL_FORGED_REPLYTO (+2.5); 480 (2026-09-12) took that back, because replies from
            // every client of every adviser on Gmail were landing at support, to be relayed by hand.
            // The support address is only the fallback when no Reply-To is given at all.
            if (!string.IsNullOrWhiteSpace(replyToEmail))
            {
                message.ReplyTo.Add(new EmailAddress(replyToEmail, string.IsNullOrWhiteSpace(replyToName) ? null : replyToName));
            }
            else if (!string.IsNullOrWhiteSpace(_settings.ReplyToEmail))
            {
                message.ReplyTo.Add(new EmailAddress(_settings.ReplyToEmail));
            }
            if (customArgs != null)
            {
                // SendGrid echoed custom args back in its events; ACS does not, so the event wave
                // correlates on the operation id instead. The tags still ride as headers so the
                // message itself stays self-describing (and nothing is lost if ACS grows echo
                // support later). Header names must be token-safe, hence the x-ipro- prefix.
                foreach (var arg in customArgs.Where(a => !string.IsNullOrWhiteSpace(a.Key)))
                {
                    message.Headers[$"x-ipro-{arg.Key}"] = arg.Value ?? string.Empty;
                }
            }
            if (!string.IsNullOrWhiteSpace(listUnsubscribeUrl))
            {
                // RFC 8058 one-click unsubscribe - required by Gmail/Yahoo for bulk senders to
                // avoid spam-folder placement, and a strong deliverability signal regardless.
                message.Headers["List-Unsubscribe"] = $"<{listUnsubscribeUrl}>";
                message.Headers["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click";
            }

            // 491: every Azure send waits here for a slot inside the subscription's limits (30 a minute,
            // 100 an hour on the defaults), bulk mail behind the transactional reserve. A blast is
            // slowed to the cap instead of being rejected by it.
            // 493: but never for longer than the bound. A slot that would not free inside it comes back
            // as Deferred -- transient, so a blast loop pauses and resumes on a later pass, and a web
            // request answers with the wait instead of hanging until Azure's 230-second cut-off.
            var deferred = await _gate.TryWaitForSlotAsync(EmailSendGate.IsBulk(customArgs), MaxSlotWait);
            if (deferred is { } wait)
            {
                _logger.LogInformation("Azure email to {Recipient} deferred: no send slot within {Bound}s, the next opens in about {Wait}.",
                    EmailSendText.Recipient(toEmail, customArgs), MaxSlotWait.TotalSeconds, wait);
                return EmailSendResult.Deferred(wait);
            }

            var client = ClientFactory(_settings.AzureCommunicationConnectionString);
            // WaitUntil.Started: we want the accepted operation id, not a poll to final delivery --
            // delivery outcomes arrive through the event pipeline, exactly as they did for SendGrid.
            var operation = await client.SendAsync(WaitUntil.Started, message);
            return EmailSendResult.Sent(operation.Id);
        }
        catch (RequestFailedException ex)
        {
            // 683 (X04-02): the send is named by its masked address and its ids, never by the address.
            _logger.LogWarning(ex, "Azure email rejected send to {Recipient}. Status: {Status}", EmailSendText.Recipient(toEmail, customArgs), ex.Status);
            // 491: a 429 that got past the gate holds every send for the provider's Retry-After (a
            // minute when it does not say), so the next hundred attempts are not a hundred more 429s.
            if (ex.Status == 429) _gate.ReportThrottled(RetryAfter(ex));
            // 683 (X04-03): Azure's own answer is the Detail; the adviser's sentence goes by the kind of failure.
            var detail = $"Azure email rejected the send. Status: {ex.Status}. {Summarize(ex.Message)}";
            if (ex.Status == 429) return EmailSendResult.FailedTransient(EmailSendText.Busy, detail);
            if (ex.Status is 401 or 403 || IsSenderLevelRejection(ex)) return EmailSendResult.FailedTransient(EmailSendText.NotAvailable, detail);
            return ex.Status >= 500 || ex.Status == 0
                ? EmailSendResult.FailedTransient(EmailSendText.NoAnswer, detail)
                : EmailSendResult.Failed(EmailSendText.Refused, detail);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send email to {Recipient}", EmailSendText.Recipient(toEmail, customArgs));
            // The HTTP conversation itself failed (timeout, DNS, socket): outcome unknown, retryable.
            return EmailSendResult.FailedTransient(EmailSendText.NoAnswer, $"Email send failed: {Summarize(ex.Message)}");
        }
    }

    public async Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null)
    {
        var recipientList = recipients.ToList();
        try
        {
            if (!IsConfigured())
            {
                _logger.LogWarning("Azure email is not configured. Bulk email to {Count} recipients was not sent.", recipientList.Count);
                return false;
            }

            // ONE MESSAGE PER RECIPIENT. Pre-launch audit 2026-08-30: this method originally
            // handed the whole list to a single EmailMessage, whose EmailRecipients collection is
            // the To header -- so every recipient would have seen every other recipient's name and
            // address. SendGrid's CreateSingleEmailToMultipleRecipients defaults showAllRecipients
            // to FALSE and quietly emitted one personalization each, so the provider swap turned a
            // private notice into a disclosure of the customer list. ACS has no personalization
            // concept; separate sends are the equivalent. (The one caller fans out across TENANTS
            // -- SuperAdmin retiring a template mails every affected agent -- so the leak would
            // have been cross-tenant and unrecallable.)
            var client = ClientFactory(_settings.AzureCommunicationConnectionString);
            var allSent = true;
            var sent = 0;
            foreach (var recipient in recipientList)
            {
                try
                {
                    // 493: this was the one send path 491 did not pace. Transactional (a notice to
                    // agents), and it stops at the first deferral: every recipient behind it would get
                    // the same answer, and the caller is told the batch did not complete.
                    var deferred = await _gate.TryWaitForSlotAsync(bulk: false, MaxSlotWait);
                    if (deferred is { } wait)
                    {
                        _logger.LogWarning("Bulk email stopped before {Recipient}: no send slot within {Bound}s (the next opens in about {Wait}); {Sent} of {Count} sent.",
                            EmailSendText.Recipient(recipient.Email), MaxSlotWait.TotalSeconds, wait, sent, recipientList.Count);   // 683 (X04-02)
                        allSent = false;
                        break;
                    }
                    var message = BuildMessage(new[] { recipient }, subject, htmlBody, textBody);
                    await client.SendAsync(WaitUntil.Started, message);
                    sent++;
                }
                catch (RequestFailedException ex)
                {
                    if (ex.Status == 429) _gate.ReportThrottled(RetryAfter(ex));
                    _logger.LogError(ex, "Bulk email to {Recipient} failed; continuing with the rest of the batch.", EmailSendText.Recipient(recipient.Email));   // 683 (X04-02)
                    allSent = false;
                }
                catch (Exception ex)
                {
                    // One bad address must not silently swallow the batch, nor abort the rest:
                    // the remaining recipients still get their copy and the caller still learns
                    // the batch was not fully delivered.
                    _logger.LogError(ex, "Bulk email to {Recipient} failed; continuing with the rest of the batch.", EmailSendText.Recipient(recipient.Email));
                    allSent = false;
                }
            }
            return allSent;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send bulk email to {Count} recipients", recipientList.Count);
            return false;
        }
    }

    public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData)
    {
        // Provider-hosted templates were a SendGrid feature this product never adopted (zero
        // callers when the migration happened); every email body is built in our own code. Honest
        // failure beats a silent pretend-send if a caller ever appears.
        _logger.LogWarning("SendTemplateAsync is not supported by the Azure email provider (template {TemplateId} to {Recipient} was not sent). Build the body in code and use SendAsync.", templateId, EmailSendText.Recipient(toEmail));   // 683 (X04-02)
        return Task.FromResult(false);
    }

    private EmailMessage BuildMessage(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody)
    {
        // 542: a plain-text part beside the HTML -- the caller's, or one read out of the HTML.
        // 683 (audit 2026-11-26, X03-01): the subject on one line, with no control characters (EmailSendText.CleanSubject).
        var content = new EmailContent(EmailSendText.CleanSubject(subject)) { Html = htmlBody, PlainText = IPRO.Entities.EmailPlainText.Ensure(textBody, htmlBody) };
        var to = recipients.Select(r => new EmailAddress(r.Email, r.Name)).ToList();
        return new EmailMessage(_settings.FromEmail, new EmailRecipients(to), content);
    }

    private bool IsConfigured() =>
        !string.IsNullOrWhiteSpace(_settings.AzureCommunicationConnectionString)
        && _settings.AzureCommunicationConnectionString.Contains("endpoint=", StringComparison.OrdinalIgnoreCase);

    // 683 (audit 2026-11-26, W06-18): a fault in iPro's own sending set-up, not in the recipient, so the send waits for the fix
    // instead of failing every recipient for good. Azure answers 404 when the sender domain is not linked to the account
    // (DomainNotLinked), and names a sender it does not know (InvalidSenderUserName); both are fixed in settings, like a
    // missing key. Every other 4xx stays the recipient's or the message's, as before.
    private static readonly HashSet<string> SenderLevelErrorCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DomainNotLinked",
        "InvalidSenderUserName",
    };

    internal static bool IsSenderLevelRejection(RequestFailedException ex) =>
        ex.Status == 404 || (!string.IsNullOrWhiteSpace(ex.ErrorCode) && SenderLevelErrorCodes.Contains(ex.ErrorCode));

    // The Retry-After header on a throttled response, in seconds; null when absent or unreadable.
    private static TimeSpan? RetryAfter(RequestFailedException ex)
    {
        try
        {
            var response = ex.GetRawResponse();
            if (response != null && response.Headers.TryGetValue("Retry-After", out var value)
                && int.TryParse(value, out var seconds) && seconds > 0)
            {
                return TimeSpan.FromSeconds(seconds);
            }
        }
        catch
        {
            // Reading a header must never turn a throttle into an exception.
        }
        return null;
    }

    private static string Summarize(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "No detail was returned.";
        message = message.ReplaceLineEndings(" ").Trim();
        return message.Length > 500 ? message[..500] : message;
    }
}
