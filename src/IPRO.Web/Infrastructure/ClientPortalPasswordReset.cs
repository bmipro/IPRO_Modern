using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;

namespace IPRO.Web.Infrastructure;

// TODO 798 (decision 77, the owner 2026-12-23): a client whose portal is already set up gets a link to choose a new
// password. Until then the only way was Revoke Access and a new invitation. A reset link is an invitation link by
// another name: the same column holds its SHA-256, the same page (ClientPortalAccount/Activate) takes the new
// password. What differs is what it leaves alone: the password in use and the "active since" date stay until the
// client chooses the new one, so a link nobody asked for (or nobody opens) changes nothing, and Revoke Access is
// still how an adviser ends a client's access.
public static class ClientPortalPasswordReset
{
    // A reset link is for now, not for the week an invitation gets.
    public const int LinkHours = 24;

    public const string Sent = "If that email has a client portal account, a link to choose a new password is on its way. It works for 24 hours.";

    public sealed record Outcome(bool Emailed, string? Problem);

    // True for a client who has a portal password today: the only kind a reset is for. A client who was never
    // invited, is still to accept an invitation, or was revoked gets an invitation from their adviser instead.
    public static bool Applies(Client client) =>
        client.PortalActivatedAt != null && !string.IsNullOrEmpty(client.PortalPasswordHash) && !string.IsNullOrWhiteSpace(client.Email);

    // The link on a pending row is a reset (not a first invitation) when the client already has a password.
    public static bool IsReset(Client client) =>
        client.PortalActivatedAt != null && !string.IsNullOrEmpty(client.PortalPasswordHash);

    // Makes the link, stores its hash and emails it. client.AgentUser must be loaded. The caller has already asked
    // the two limits (the same client two minutes ago; the adviser's invitations this hour).
    public static async Task<Outcome> SendAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, Client client, DateTime now)
    {
        var token = IPRO.Business.Services.AccountLinkTokens.New();
        client.PortalInviteToken = IPRO.Business.Services.AccountLinkTokens.Hash(token);
        client.PortalInviteTokenExpiresAt = now.AddHours(LinkHours);
        await db.SaveChangesAsync();

        var url = ClientPortalUrls.ActivateUrl(await ClientPortalUrls.GetBaseUrlAsync(db, client.AgentUserId, configuration), token);
        var business = AdviserSender.BusinessName(client.AgentUser);
        var html = ClientLetter.Html(client.AgentUser, client.FirstName,
            new[]
            {
                $"Here is the link to choose a new password for your client portal with {System.Net.WebUtility.HtmlEncode(business.TrimEnd('.', ' '))}.",
                $"It works for {LinkHours} hours. Your current password keeps working until you choose a new one.",
                "If you did not ask for this, you can ignore this email: nothing has changed."
            },
            "Choose a New Password", url, ClientLetter.QuestionsLine(client.AgentUser),
            heading: $"{business} Client Portal", accent: ClientLetter.Green);
        var result = await email.SendDetailedAsync(client.Email, $"{client.FirstName} {client.LastName}".Trim(),
            AdviserSender.Subject(client.AgentUser, "choose a new password for your client portal"), html,
            customArgs: AdviserSender.Tags(client.AgentUser, EmailStreams.Notify, AdviserSender.ForClient(client.Id)),
            replyToEmail: AdviserSender.ReplyToEmail(client.AgentUser), replyToName: AdviserSender.ReplyToName(client.AgentUser));
        if (result.Success)
        {
            // The two-minute gap between emails to one client is counted from here (TooSoonForSameRecipient).
            client.PortalInviteEmailedAt = now;
            await db.SaveChangesAsync();
        }
        return new Outcome(result.Success, result.Success ? null : result.Message);
    }
}
