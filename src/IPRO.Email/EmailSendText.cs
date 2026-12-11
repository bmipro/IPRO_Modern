using System.Globalization;
using System.Text;

namespace IPRO.Email;

// 683 (audit 2026-11-26; X03-01, X04-02, X04-03): the three texts every email provider class writes the same way.
//
//   CleanSubject   what goes to the provider as the subject: one line, no control characters
//   Recipient      how a log line names who a send was for, without the address itself
//   the sentences  what an adviser reads when a send did not go; the provider's own words go in
//                  EmailSendResult.Detail, which only logs and SuperAdmin read
public static class EmailSendText
{
    // X03-01: a subject is built from names a visitor or a client types ("New lead: <first name>", "[First Name]"
    // in an e-letter subject), and those are only trimmed at the ends. A line break or another control character
    // inside one made the provider refuse the message for good, or read the rest of the line as a header. Each one
    // becomes a space, in the one place every send passes: where the provider's message is built.
    public static string CleanSubject(string? subject)
    {
        if (string.IsNullOrEmpty(subject)) return string.Empty;
        var text = new StringBuilder(subject.Length);
        foreach (var c in subject)
        {
            text.Append(IsLineOrControl(c) ? ' ' : c);
        }
        return text.ToString().Trim();
    }

    // Control characters (CR, LF, tab, NUL, the C1 range) and Unicode's own line and paragraph separators.
    private static bool IsLineOrControl(char c) =>
        char.IsControl(c)
        || char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    // X04-02: Warning and Error lines reach Application Insights and the container log, where erasing a client later
    // does not reach, so a recipient's address is never written there. What is written instead: the first character
    // and the mail domain ("p***@example.com": enough to see that one mail service is refusing), and the ids the
    // send carries in its tags (adviser, client, the newsletter or invoice row), which is how a failure is traced.
    public static string Recipient(string? toEmail, IDictionary<string, string>? tags = null)
    {
        var text = new StringBuilder(Mask(toEmail));
        if (tags != null)
        {
            var shown = tags
                .Where(t => IsTagName(t.Key) && IsSafeTagValue(t.Key, t.Value))
                .OrderBy(t => t.Key, StringComparer.Ordinal)
                .Take(8)
                .Select(t => $"{t.Key}={t.Value}")
                .ToList();
            if (shown.Count > 0) text.Append(" [").Append(string.Join(", ", shown)).Append(']');
        }
        return text.ToString();
    }

    private static string Mask(string? email)
    {
        var value = (email ?? string.Empty).Trim();
        var at = value.LastIndexOf('@');
        if (at <= 0 || at == value.Length - 1) return "(no address)";
        var domain = new string(value[(at + 1)..].Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-').Take(100).ToArray());
        return domain.Length == 0 ? "(no address)" : $"{value[0]}***@{domain}";
    }

    private static bool IsTagName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= 40 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    // A number (an id) under any name; a short plain word only under iPro's own names (ipro_stream, ipro_entity).
    // Anything else a caller might tag a send with is left out, so no name or address arrives here by accident.
    private static bool IsSafeTagValue(string name, string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 40) return false;
        if (value.All(char.IsAsciiDigit)) return true;
        return name.StartsWith("ipro_", StringComparison.Ordinal) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    }

    // X04-03: EmailSendResult.Message is printed to advisers (the invoice, invite, appointment and testimonial
    // screens) and kept on recipient rows they can open. It used to carry the provider's own answer and the names
    // of iPro's settings. It is now one of these sentences, by the kind of failure; each is a whole sentence,
    // because the screens put their own words before and after it.

    // iPro's own set-up or account with the provider: a missing or refused key, a sender that is not linked, sending paused.
    public const string NotAvailable = "The email service is not available right now. Nothing was sent; please try again later.";
    // The provider's sending limit.
    public const string Busy = "The email service is busy right now. Nothing was sent; please try again in a few minutes.";
    // No usable answer: a timeout, a dropped connection, an error on the provider's side.
    public const string NoAnswer = "The email service did not answer. Please try again in a few minutes.";
    // The provider refused this message or this address, and sending the same thing again would be refused again.
    // Decision 64 (2026-12-10): the sentence says what the adviser can do about it, which is most often a typo in the address.
    public const string Refused = "The email service did not accept this email. Please check the email address.";
    public const string NoRecipient = "Recipient email is missing.";
}

// 683 (audit 2026-11-26, X06-13): which provider sends iPro's own email (Email:Provider). It used to be "Azure, or
// anything else means SendGrid": a mistyped value, or a new app without the setting, started cleanly on the retired
// SendGrid account, and every sign-in code, password reset and invoice failed. Now: no value means Azure (what
// production uses), and in Production a value that is not one of Known stops the app at start-up, saying so.
// (Amazon SES is not a value here: it is switched on stream by stream with Email:Ses:Streams, in front of this
// provider. "Folder" is the developer's-PC provider, taken in Development only.)
// Batch 32 (X06-13): SendGrid's sending code is removed, so Azure is the one provider left; a production app still
// set to "SendGrid" stops at start-up with the message below rather than starting without a way to send.
public static class EmailProviderChoice
{
    public const string Azure = "Azure";
    public static readonly IReadOnlyList<string> Known = new[] { Azure };

    // The provider to register: Azure, in that spelling.
    public static string Resolve(string? configured, bool isProduction)
    {
        var value = (configured ?? string.Empty).Trim();
        if (value.Length == 0) return Azure;
        foreach (var known in Known)
        {
            if (string.Equals(value, known, StringComparison.OrdinalIgnoreCase)) return known;
        }
        if (isProduction)
        {
            // The value is shown as typed (letters, digits and a few marks only, and no more than 40 of them): it is a
            // provider's name, never a secret, and seeing the slip is what gets it fixed.
            var shown = new string(value.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ' ').Take(40).ToArray());
            throw new InvalidOperationException(
                $"Email:Provider is \"{shown}\", which is not an email provider iPro knows. Set Email__Provider to one of: {string.Join(", ", Known)} " +
                "(or remove the setting, which means Azure). iPro does not start in Production with any other value, because no email would be sent.");
        }
        // A developer's PC or a test host: the default provider, which sends nothing without its connection string.
        return Azure;
    }
}
