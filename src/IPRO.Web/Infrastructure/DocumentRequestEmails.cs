using System.Net;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;

namespace IPRO.Web.Infrastructure;

// 660: the one email a document request sends, first time and as a reminder: what is still missing, and a button to the
// adviser's client portal. A client who has no portal sign-in yet gets their invitation in the same email (decision 69:
// the client signs in to upload), so the button works for everybody.
public static class DocumentRequestEmails
{
    public enum Kind { First, Reminder, BeforeDue }

    // `request` with its Items, and `client` (tracked, with its AgentUser): a new invitation is saved on the client
    // before the email goes. The caller keeps LastEmailedAt and its own counts.
    public static async Task<EmailSendResult> SendAsync(IPRODbContext db, IEmailService email, IConfiguration configuration,
        ClientDocumentRequest request, Client client, Kind kind, DateTime nowUtc)
    {
        var missing = request.Items.Where(i => i.Status == DocumentRequestItemStatus.Waiting)
            .OrderBy(i => i.SortOrder).ThenBy(i => i.Id).ToList();
        var adviser = client.AgentUser;
        var business = AdviserSender.BusinessName(adviser);
        var portal = await ClientPortalUrls.GetBaseUrlAsync(db, client.AgentUserId, configuration);

        var invited = client.PortalActivatedAt == null;
        string link;
        if (invited)
        {
            // The database keeps the token's hash only, so an invitation cannot be sent twice: each email carries a new
            // one, good for 7 days, and the one before it ends.
            var token = AccountLinkTokens.New();
            client.PortalInviteToken = AccountLinkTokens.Hash(token);
            client.PortalInviteTokenExpiresAt = nowUtc.AddDays(7);
            await db.SaveChangesAsync();
            link = ClientPortalUrls.ActivateUrl(portal, token);
        }
        else
        {
            link = ClientPortalUrls.LoginUrl(portal, client.AgentUserId, configuration);
        }

        var count = missing.Count == 1 ? "1 document" : $"{missing.Count} documents";
        var paragraphs = new List<string>
        {
            kind switch
            {
                Kind.First => $"{Encode(business)} needs {count} from you for \"{Encode(request.Title)}\"{By(request)}:",
                Kind.BeforeDue => $"A reminder that {Encode(business)} still needs {count} from you for \"{Encode(request.Title)}\"{By(request)}:",
                _ => $"{Encode(business)} is still waiting for {count} from you for \"{Encode(request.Title)}\"{By(request)}:"
            },
            string.Join("<br>", missing.Select(i => "&bull; " + Encode(i.Name)
                + (i.AskedAgainReason.Length > 0 ? $" (please send it again: {Encode(i.AskedAgainReason)})" : "")))
        };
        if (kind == Kind.First && request.Note.Length > 0) paragraphs.Add(Encode(request.Note).Replace("\n", "<br>"));
        paragraphs.Add(invited
            ? "The button below sets up your private client portal, where you upload them. You choose a password the first time. The button works for 7 days."
            : "Sign in to your client portal to upload them, or to say you don't have one of them.");
        paragraphs.Add("Please don't send these documents by email.");

        var subject = kind == Kind.First
            ? $"{business} needs {count} from you"
            : $"Reminder: {business} is waiting for {count} from you";
        var html = ClientLetter.Html(adviser, client.FirstName, paragraphs,
            invited ? "Set up my portal and upload" : "Upload my documents", link,
            ClientLetter.QuestionsLine(adviser), heading: business, accent: ClientLetter.Green);

        var result = await email.SendDetailedAsync(client.Email, $"{client.FirstName} {client.LastName}".Trim(), subject, html,
            customArgs: AdviserSender.Tags(adviser, EmailStreams.Notify, AdviserSender.ForClient(client.Id)),
            replyToEmail: AdviserSender.ReplyToEmail(adviser), replyToName: AdviserSender.ReplyToName(adviser));
        if (invited)
        {
            // The client's page shows these under Client Portal, as for an invitation sent on its own.
            client.PortalInviteEmailedAt = result.Success ? nowUtc : null;
            client.PortalInviteEmailError = result.Success ? null : Clip(result.Message);
            await db.SaveChangesAsync();
        }
        return result;
    }

    // Why no email can go to this client, in words for the adviser; null when one can.
    public static string? WhyNot(Client client) =>
        string.IsNullOrWhiteSpace(client.Email) ? "This client has no email address on file."
        : AppointmentMoveNotifier.AddressBounced(client) ? "Email to this client's address has been returned. Correct the address on the client's page first."
        : null;

    public static string Clip(string? message)
    {
        var text = message ?? string.Empty;
        return text.Length <= 500 ? text : text[..500];
    }

    private static string By(ClientDocumentRequest request) =>
        request.DueDate is { } due ? $" by {due:MMMM d, yyyy}" : "";

    private static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);
}
