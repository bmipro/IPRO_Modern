using IPRO.Entities;

namespace IPRO.Email;

// 683 (audit 2026-11-26, W06-15): why a card or letter was not sent to someone, in the words Email Activity shows the
// adviser. Every skip read "Recipient has unsubscribed from these emails.": a client whose address had bounced, who
// had reported an earlier email as spam, whose email had been cleared, or who had been deleted was reported as having
// opted out, which they had not. The reason now comes from what is actually on the client's row (EmailOptOut.ReasonOf).
public static class SkippedRecipientReasons
{
    public const string ClientGone = "Client no longer exists.";
    public const string NoEmail = "The client no longer has an email address.";
    public const string Unsubscribed = "Recipient has unsubscribed from these emails.";
    public const string Bounced = "The client's email address bounced (it does not accept mail). Correct the address on the client's page to email them again.";
    public const string Complaint = "The client reported an earlier email as spam, so they are not sent more.";

    // The reason for a client the consent check refused (EmailConsentService.IsSuppressed answered true).
    public static string OptedOut(Client client) => EmailOptOut.ReasonOf(client) switch
    {
        EmailOptOutReason.Bounced => Bounced,
        EmailOptOutReason.Complaint => Complaint,
        _ => Unsubscribed
    };

    // Null: nothing stops the send. Otherwise why it does not go: deleted, no address, then the consent check.
    public static string? For(Client? client, bool suppressed) =>
        client == null ? ClientGone
        : string.IsNullOrWhiteSpace(client.Email) ? NoEmail
        : suppressed ? OptedOut(client)
        : null;
}
