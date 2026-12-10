using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SendGrid;
using SendGrid.Helpers.Mail;

namespace IPRO.Email;

public class SendGridEmailService : IEmailService
{
    private readonly EmailSettings _settings;
    private readonly ILogger<SendGridEmailService> _logger;

    public SendGridEmailService(IOptions<EmailSettings> settings, ILogger<SendGridEmailService> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    // H7 test seam, mirroring PublicHostGuard.ResolveHook: production always builds the real
    // client; tests substitute a stub HTTP conversation so the REAL classification below is what
    // gets exercised, not a copy of it living in the test.
    internal Func<string, ISendGridClient> ClientFactory = key => new SendGridClient(key);

    public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
        (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

    public async Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
    {
        try
        {
            if (!IsConfigured())
            {
                // H7: configuration is an ACCOUNT-level condition, not a verdict on this email.
                // An admin sets the key and every queued send should then proceed; classifying
                // this as permanent turned "the key is missing right now" into "kill the work
                // forever" — one bad deploy of app settings failed every due drip enrollment
                // with no way back.
                // 683 (audit 2026-11-26, X04-02): no recipient address in a Warning or Error line (EmailSendText.Recipient).
                // X04-03: the adviser reads a plain sentence; the setting to check is in Detail, for logs and SuperAdmin.
                _logger.LogWarning("SendGrid email is not configured. Email to {Recipient} was not sent.", EmailSendText.Recipient(toEmail, customArgs));
                return EmailSendResult.FailedTransient(EmailSendText.NotAvailable, "SendGrid is not configured. Check Email__SendGridApiKey in Azure app settings.");
            }

            if (string.IsNullOrWhiteSpace(_settings.FromEmail))
            {
                // H7: same reasoning — a missing sender is fixed in config, not by discarding work.
                _logger.LogWarning("The sender email is missing (Email__FromEmail). Email to {Recipient} was not sent.", EmailSendText.Recipient(toEmail, customArgs));
                return EmailSendResult.FailedTransient(EmailSendText.NotAvailable, "Sender email is missing. Check Email__FromEmail in Azure app settings.");
            }

            if (string.IsNullOrWhiteSpace(toEmail))
            {
                return EmailSendResult.Failed(EmailSendText.NoRecipient);
            }

            var client = ClientFactory(_settings.SendGridApiKey);
            var msg = MailHelper.CreateSingleEmail(
                new EmailAddress(_settings.FromEmail, _settings.FromName),
                new EmailAddress(toEmail, toName),
                // 683 (audit 2026-11-26, X03-01): the subject on one line, with no control characters.
                EmailSendText.CleanSubject(subject), IPRO.Entities.EmailPlainText.Ensure(textBody, htmlBody), htmlBody);   // 542: a text part, the caller's or read out of the HTML
            // Same rule as AzureEmailService: the caller's Reply-To (the adviser's own address) as given,
            // the support address only when none is given (480). Email:Provider can flip back to
            // SendGrid at any time, so the two seams must not drift.
            if (!string.IsNullOrWhiteSpace(replyToEmail))
            {
                msg.SetReplyTo(new EmailAddress(replyToEmail, string.IsNullOrWhiteSpace(replyToName) ? null : replyToName));
            }
            else if (!string.IsNullOrWhiteSpace(_settings.ReplyToEmail))
            {
                msg.SetReplyTo(new EmailAddress(_settings.ReplyToEmail));
            }
            if (customArgs != null)
            {
                foreach (var arg in customArgs.Where(a => !string.IsNullOrWhiteSpace(a.Key)))
                {
                    msg.AddCustomArg(arg.Key, arg.Value ?? string.Empty);
                }
            }
            if (!string.IsNullOrWhiteSpace(listUnsubscribeUrl))
            {
                // RFC 8058 one-click unsubscribe - required by Gmail/Yahoo for bulk senders to
                // avoid spam-folder placement, and a strong deliverability signal regardless.
                msg.AddHeader("List-Unsubscribe", $"<{listUnsubscribeUrl}>");
                msg.AddHeader("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
            }

            var response = await client.SendEmailAsync(msg);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Body.ReadAsStringAsync();
                _logger.LogWarning("SendGrid rejected email to {Recipient}. Status: {StatusCode}. Body: {Body}", EmailSendText.Recipient(toEmail, customArgs), response.StatusCode, body);
                // 683 (X04-03): SendGrid's own answer is the Detail; the adviser's sentence goes by the kind of failure.
                var detail = $"SendGrid rejected the email. Status: {(int)response.StatusCode} {response.StatusCode}. {SummarizeBody(body)}";
                // JOBS-5/8: 429 and 5xx are "not right now", not "never" -- transient, retryable.
                // H7: 401 and 403 join them. They mean the ACCOUNT is broken (rotated/revoked
                // key, exhausted credits, unverified sender) — the recipient was never the
                // problem, and the account being fixed is exactly the outcome to wait for.
                // Classifying them permanent meant one key rotation marked every due drip
                // enrollment Failed on its first attempt, and recovery was re-enrolling — which
                // re-sends every prior step. What stays permanent: the recipient/payload 4xxs
                // (400 bad payload, 413 too large...), where retrying the same send IS spam.
                var statusCode = (int)response.StatusCode;
                if (statusCode == 429) return EmailSendResult.FailedTransient(EmailSendText.Busy, detail);
                if (statusCode is 401 or 403) return EmailSendResult.FailedTransient(EmailSendText.NotAvailable, detail);
                return statusCode >= 500
                    ? EmailSendResult.FailedTransient(EmailSendText.NoAnswer, detail)
                    : EmailSendResult.Failed(EmailSendText.Refused, detail);
            }

            var messageId = response.Headers.TryGetValues("X-Message-Id", out var values)
                ? values.FirstOrDefault()
                : null;
            return EmailSendResult.Sent(messageId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send email to {Recipient}", EmailSendText.Recipient(toEmail, customArgs));
            // The HTTP conversation itself failed (timeout, DNS, socket): outcome unknown, retryable.
            return EmailSendResult.FailedTransient(EmailSendText.NoAnswer, $"Email send failed: {SummarizeBody(ex.Message)}");
        }
    }

    public async Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null)
    {
        try
        {
            if (!IsConfigured())
            {
                _logger.LogWarning("SendGrid email is not configured. Bulk email to {Count} recipients was not sent.", recipients.Count());
                return false;
            }

            var client = ClientFactory(_settings.SendGridApiKey);
            var from = new EmailAddress(_settings.FromEmail, _settings.FromName);
            var tos = recipients.Select(r => new EmailAddress(r.Email, r.Name)).ToList();
            var msg = MailHelper.CreateSingleEmailToMultipleRecipients(
                from, tos, EmailSendText.CleanSubject(subject), IPRO.Entities.EmailPlainText.Ensure(textBody, htmlBody), htmlBody);   // 542
            var response = await client.SendEmailAsync(msg);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Body.ReadAsStringAsync();
                _logger.LogWarning("SendGrid rejected bulk email to {Count} recipients. Status: {StatusCode}. Body: {Body}", recipients.Count(), response.StatusCode, body);
            }

            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send bulk email to {Count} recipients", recipients.Count());
            return false;
        }
    }

    public async Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData)
    {
        try
        {
            if (!IsConfigured())
            {
                _logger.LogWarning("SendGrid email is not configured. Template email {TemplateId} to {Recipient} was not sent.", templateId, EmailSendText.Recipient(toEmail));
                return false;
            }

            var client = ClientFactory(_settings.SendGridApiKey);
            var msg = new SendGridMessage
            {
                From = new EmailAddress(_settings.FromEmail, _settings.FromName),
                TemplateId = templateId
            };
            msg.AddTo(new EmailAddress(toEmail, toName));
            msg.SetTemplateData(templateData);
            var response = await client.SendEmailAsync(msg);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Body.ReadAsStringAsync();
                _logger.LogWarning("SendGrid rejected template email {TemplateId} to {Recipient}. Status: {StatusCode}. Body: {Body}", templateId, EmailSendText.Recipient(toEmail), response.StatusCode, body);
            }

            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send template email {TemplateId} to {Recipient}", templateId, EmailSendText.Recipient(toEmail));
            return false;
        }
    }

    private bool IsConfigured() =>
        !string.IsNullOrWhiteSpace(_settings.SendGridApiKey)
        && !_settings.SendGridApiKey.Contains("YOUR_SENDGRID_KEY", StringComparison.OrdinalIgnoreCase)
        && _settings.SendGridApiKey.StartsWith("SG.", StringComparison.Ordinal);

    private static string SummarizeBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "No response body was returned.";
        }

        body = body.ReplaceLineEndings(" ").Trim();
        return body.Length > 500 ? body[..500] : body;
    }
}
