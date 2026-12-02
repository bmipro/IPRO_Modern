using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Email;

// Tells the agent that one of their clients has unsubscribed.
//
// This lives in IPRO.Email rather than in EmailConsentService because the dependency only runs one
// way: IPRO.Email references IPRO.Business, so IPRO.Business cannot reach IEmailService. The consent
// service declares IUnsubscribeNotifier and this satisfies it.
//
// The body moved verbatim from EmailPreferencesController.NotifyAgentAsync. It used to fire only
// when someone clicked the unsubscribe link on the preferences page; now that every suppression
// path funnels through EmailConsentService.SuppressAllAsync, a spam complaint or an unsubscribe
// reported by SendGrid notifies the agent too -- which is the case an adviser most wants to know
// about and previously never heard.
//
// 683 (audit 2026-11-26, W06-04; the owner's decision of 2026-12-01, entry 10): at most one notice email an hour
// per adviser. Each unsubscribe, bounce or spam report used to send the adviser one email at once, from inside the
// mail provider's own report to us: a newsletter to a list with 120 dead addresses sent 120 notices within a minute,
// held the provider's calls open while each waited for a send slot, and used up the hour's allowance that sign-in
// codes and password resets share. Now this class only RECORDS that a notice is owed (one small update on the
// client's row, Client.EmailOptOutNoticeOwedAt), and UnsubscribeNoticeJob sends each adviser ONE email an hour
// listing everyone since the last one, each with its reason and what to do. That email is tagged as bulk mail
// (BulkEntity, known to EmailSendGate), so it cannot use the slots kept back for sign-in mail.
public class UnsubscribeNotifier : IUnsubscribeNotifier
{
    // The "ipro_entity" tag on the hourly notice: EmailSendGate counts it as bulk mail, behind the reserve.
    public const string BulkEntity = "unsubscribe_notice";

    // A long list is cut in the email at this many names, with a line saying where the rest are.
    public const int MostListed = 200;

    private readonly IPRODbContext _db;

    // The email service is no longer used here (the hourly job sends); the parameter stays so that the
    // registration and every caller that builds this class keep working.
    public UnsubscribeNotifier(IPRODbContext db, IEmailService email)
    {
        _db = db;
        _ = email;
    }

    // Records that the adviser is owed a notice about this client. No email is sent here. The value is set on the
    // object as well as in the database: a caller that later saves this same tracked client with every column
    // marked modified must not write the marker away again.
    public async Task NotifyAgentAsync(Client client)
    {
        var now = DateTime.UtcNow;
        var clientId = client.Id;
        client.EmailOptOutNoticeOwedAt = now;
        await _db.Clients
            .Where(c => c.Id == clientId && c.EmailOptOutAt != null)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.EmailOptOutNoticeOwedAt, (DateTime?)now));
    }

    // One client whose email has stopped, as the hourly notice lists it.
    public sealed record Stopped(string Name, string Address, EmailOptOutReason Reason);

    public static Stopped StoppedOf(string? firstName, string? lastName, string? email, string? optOutSource)
    {
        var name = $"{firstName} {lastName}".Trim();
        if (string.IsNullOrWhiteSpace(name)) name = email ?? string.Empty;
        return new Stopped(name, email ?? string.Empty, EmailOptOut.ReasonOf(optOutSource));
    }

    // The hourly notice for one adviser. One client: the same email as before this change (538's three wordings).
    // Several: one email with a section per reason, each with its own what-to-do. clientsUrl is where the adviser
    // finds the clients in the portal; it is named when the list is cut at MostListed.
    public static (string Subject, string Html, string? Text) Compose(IReadOnlyList<Stopped> stopped, string clientsUrl)
    {
        if (stopped.Count == 1)
        {
            // 538: the same suppression has three causes, and the adviser is told which.
            var only = stopped[0];
            var (oneSubject, oneHtml) = only.Reason switch
            {
                EmailOptOutReason.Bounced => BouncedNotice(only.Name, only.Address),
                EmailOptOutReason.Complaint => ComplaintNotice(only.Name),
                _ => UnsubscribedNotice(only.Name)
            };
            return (oneSubject, oneHtml, null);
        }

        static string E(string value) => System.Net.WebUtility.HtmlEncode(value);
        var total = stopped.Count;
        var listed = stopped.Take(MostListed).ToList();
        var unsubscribed = listed.Where(s => s.Reason == EmailOptOutReason.Unsubscribed).ToList();
        var bounced = listed.Where(s => s.Reason == EmailOptOutReason.Bounced).ToList();
        var complained = listed.Where(s => s.Reason == EmailOptOutReason.Complaint).ToList();

        var html = new System.Text.StringBuilder();
        var text = new System.Text.StringBuilder();
        html.Append($"<p>Email to {total} of your clients has stopped since the last notice. Each is listed below with the reason and what you can do.</p>");
        text.AppendLine($"Email to {total} of your clients has stopped since the last notice. Each is listed below with the reason and what you can do.");

        if (unsubscribed.Count > 0)
        {
            html.Append($"<h3 style=\"font-size:16px;margin:18px 0 6px;\">Unsubscribed ({unsubscribed.Count})</h3><ul>");
            text.AppendLine().AppendLine($"UNSUBSCRIBED ({unsubscribed.Count})");
            foreach (var s in unsubscribed) { html.Append($"<li>{E(s.Name)}</li>"); text.AppendLine($"- {s.Name}"); }
            html.Append("</ul><p style=\"color:#475569;\">They unsubscribed from your emails and will no longer receive your newsletter, e-letters, polls or website follow-ups. If they chose to keep receiving birthday and anniversary greetings, those will still go out. You can still contact them directly; this only affects the marketing emails sent from your iPro portal.</p>");
            text.AppendLine("They unsubscribed from your emails and will no longer receive your newsletter, e-letters, polls or website follow-ups. If they chose to keep receiving birthday and anniversary greetings, those will still go out. You can still contact them directly; this only affects the marketing emails sent from your iPro portal.");
        }

        if (bounced.Count > 0)
        {
            html.Append($"<h3 style=\"font-size:16px;margin:18px 0 6px;\">Address bounced ({bounced.Count})</h3><ul>");
            text.AppendLine().AppendLine($"ADDRESS BOUNCED ({bounced.Count})");
            foreach (var s in bounced) { html.Append($"<li>{E(s.Name)} at <strong>{E(s.Address)}</strong></li>"); text.AppendLine($"- {s.Name} at {s.Address}"); }
            html.Append("</ul><p style=\"color:#475569;\">An email to each of them bounced: the address does not exist or cannot receive mail. Your newsletter, e-letters, cards, polls and campaigns to these clients are on hold, because mail to an address that bounces harms the delivery of all your other email. If an address is mistyped, open the client in your iPro portal and correct it. Saving the corrected address switches their email back on.</p>");
            text.AppendLine("An email to each of them bounced: the address does not exist or cannot receive mail. Your newsletter, e-letters, cards, polls and campaigns to these clients are on hold, because mail to an address that bounces harms the delivery of all your other email. If an address is mistyped, open the client in your iPro portal and correct it. Saving the corrected address switches their email back on.");
        }

        if (complained.Count > 0)
        {
            html.Append($"<h3 style=\"font-size:16px;margin:18px 0 6px;\">Reported as spam ({complained.Count})</h3><ul>");
            text.AppendLine().AppendLine($"REPORTED AS SPAM ({complained.Count})");
            foreach (var s in complained) { html.Append($"<li>{E(s.Name)}</li>"); text.AppendLine($"- {s.Name}"); }
            html.Append("</ul><p style=\"color:#475569;\">They marked one of your emails as spam. That is treated as a request to stop: they will no longer receive your newsletter, e-letters, cards, polls or campaigns, and only they can change that. You can still contact them directly; this only affects the marketing emails sent from your iPro portal.</p>");
            text.AppendLine("They marked one of your emails as spam. That is treated as a request to stop: they will no longer receive your newsletter, e-letters, cards, polls or campaigns, and only they can change that. You can still contact them directly; this only affects the marketing emails sent from your iPro portal.");
        }

        if (total > listed.Count)
        {
            var more = total - listed.Count;
            html.Append($"<p><strong>This email lists the first {listed.Count} of {total}.</strong> The other {more} are in your iPro portal: open <a href=\"{E(clientsUrl)}\">Clients</a> and choose \"Not subscribed\"; each client's page says whether their email has stopped and why.</p>");
            text.AppendLine().AppendLine($"This email lists the first {listed.Count} of {total}. The other {more} are in your iPro portal: open Clients ({clientsUrl}) and choose \"Not subscribed\"; each client's page says whether their email has stopped and why.");
        }

        return ($"Email to {total} of your clients has stopped", html.ToString(), text.ToString());
    }

    private static (string Subject, string Html) UnsubscribedNotice(string clientName) =>
        ($"{clientName} unsubscribed from your emails",
         $"""
            <p>{System.Net.WebUtility.HtmlEncode(clientName)} has unsubscribed from your emails.</p>
            <p style="color:#475569;">They will no longer receive your newsletter, e-letters, polls
            or website follow-ups. If they chose to keep receiving birthday and anniversary
            greetings, those will still go out.</p>
            <p style="color:#475569;">You can still contact them directly — this only affects the
            marketing emails sent from your IPRO portal.</p>
            """);

    // Nobody decided anything: the address is wrong. What the adviser can do about it is the point.
    private static (string Subject, string Html) BouncedNotice(string clientName, string address) =>
        ($"An email to {clientName} bounced",
         $"""
            <p>An email to {System.Net.WebUtility.HtmlEncode(clientName)} at
            <strong>{System.Net.WebUtility.HtmlEncode(address)}</strong> bounced:
            the address does not exist or cannot receive mail.</p>
            <p style="color:#475569;">Your newsletter, e-letters, cards, polls and campaigns to this
            client are on hold, because mail to an address that bounces harms the delivery of all
            your other email.</p>
            <p style="color:#475569;">If the address is mistyped, open the client in your IPRO portal
            and correct it. Saving the corrected address switches their email back on.</p>
            """);

    private static (string Subject, string Html) ComplaintNotice(string clientName) =>
        ($"{clientName} reported one of your emails as spam",
         $"""
            <p>{System.Net.WebUtility.HtmlEncode(clientName)} marked one of your emails as spam.</p>
            <p style="color:#475569;">That is treated as a request to stop: they will no longer
            receive your newsletter, e-letters, cards, polls or campaigns, and only they can change
            that.</p>
            <p style="color:#475569;">You can still contact them directly — this only affects the
            marketing emails sent from your IPRO portal.</p>
            """);
}
