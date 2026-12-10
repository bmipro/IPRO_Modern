namespace IPRO.Email;

public interface IEmailService
{
    Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null);
    Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null);
    Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null);
    Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData);
}

public record EmailRecipient(string Email, string Name);
public record EmailSendResult(bool Success, string Message, string? ProviderMessageId = null)
{
    public static EmailSendResult Sent(string? providerMessageId = null) => new(true, "Email sent.", providerMessageId);
    public static EmailSendResult Failed(string message, string? detail = null) => new(false, message) { Detail = detail };

    // 683 (audit 2026-11-26, X04-03): Message is printed to advisers and kept on rows they can open, so from the
    // provider classes it is always one short sentence of EmailSendText, never the provider's own answer. That
    // answer (a status, the provider's exception text, the name of the setting to check) is here instead, for the
    // logs and SuperAdmin only. Null when there is nothing more to say than Message.
    public string? Detail { get; init; }
    // What a log line or a SuperAdmin screen shows: the provider's detail when there is one, else the sentence.
    public string DetailOrMessage => string.IsNullOrWhiteSpace(Detail) ? Message : Detail;

    // JOBS-5/JOBS-8 (2026-08-20): "SendGrid answered no" and "SendGrid never really answered" are
    // different outcomes. A 4xx rejection is permanent (bad address, bad payload) and retrying it
    // forever is spam; a timeout, socket error, 429 or 5xx is the network's problem and the send
    // deserves another attempt. Callers that retire work on failure must check IsTransient first.
    public static EmailSendResult FailedTransient(string message, string? detail = null) => new(false, message) { IsTransient = true, Detail = detail };
    public bool IsTransient { get; init; }

    // 493 (2026-09-17): the send gate would not free a slot inside its bound. Transient, so every
    // dispatcher takes the pause path it already has; IsDeferred, so the paths that count attempts
    // (Did You Know, drip) do not count this one -- waiting for quota is not a failure.
    public static EmailSendResult Deferred(TimeSpan retryAfter) =>
        new(false, DeferredMessage(retryAfter)) { IsTransient = true, IsDeferred = true, RetryAfter = retryAfter };
    public bool IsDeferred { get; init; }
    public TimeSpan? RetryAfter { get; init; }

    private static string DeferredMessage(TimeSpan wait)
    {
        var when = wait.TotalMinutes >= 1.5
            ? $"about {Math.Ceiling(wait.TotalMinutes):0} minutes"
            : $"about {Math.Max(1, Math.Ceiling(wait.TotalSeconds)):0} seconds";
        return $"Sending is paused for the email provider's hourly limit; the next slot opens in {when}. Nothing was sent; try again then.";
    }
}
