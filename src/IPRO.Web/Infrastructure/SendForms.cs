namespace IPRO.Web.Infrastructure;

// 683 (W05-11): the e-card and e-letter forms post one value per ticked client, and the framework reads at most
// 1,024 values from a form unless told otherwise. This is the "otherwise" for those two forms: room for the largest
// contact list a plan allows, and still a limit.
public static class SendForms
{
    public const int MostFormValues = 20_000;
}

// 691: the most a payment provider's notice may weigh. Stripe's and PayPal's webhooks are open to anyone and must
// read the whole body before they can check its signature; without a size of their own the server's general 30 MB
// applied. A real notice is a few KB (Stripe's largest events are well under 1 MB).
public static class WebhookBodies
{
    public const int MostBytes = 1_000_000;
}

// 694: what a send form posted, kept for the page that is drawn again when the server refuses the send ("select
// at least one client"). The form used to come back from its template: the letter the adviser had written, the
// ticked clients and the date were gone. `Design` is the e-card's design key or the e-letter's template key; `Text`
// is the letter's body or the card's message. Nothing here is stored: it lives for the one response.
public sealed record PostedSend(string Design, string Subject, string Text, IReadOnlySet<int> ClientIds, bool SendNow, DateTime? ScheduledAt)
{
    public static PostedSend Of(string? design, string? subject, string? text, IEnumerable<int>? clientIds, bool sendNow, DateTime scheduledAt) =>
        new(design ?? string.Empty, subject ?? string.Empty, text ?? string.Empty,
            new HashSet<int>(clientIds ?? Array.Empty<int>()), sendNow,
            scheduledAt == default ? null : scheduledAt);

    // The value a datetime-local box takes; null leaves the form's own default (an hour from now).
    public string? ScheduledAtValue => ScheduledAt?.ToString("yyyy-MM-ddTHH:mm");
}
