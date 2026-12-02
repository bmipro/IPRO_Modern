using System.Security.Cryptography;
using System.Text;

namespace IPRO.Business.Services;

// 683 (audit 2026-11-26, D03-04): the adviser's password-reset token and the client's portal-invitation
// token were stored as they are emailed, so anyone who could read the database (a leaked copy, an
// injection) could ask for a reset, read the token from the row and set a password. Now the columns
// (AgentUsers.PasswordResetToken, Clients.PortalInviteToken) hold only the SHA-256 of the token, the way
// TeamMember.SignInLinkHash and EmailSignupConfirmation.TokenHash do; the token itself exists only in the
// email, or on the screen at the moment it is issued.
public static class AccountLinkTokens
{
    // 32 random bytes, written so it needs no escaping in a link (43 characters).
    public static string New() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace("+", "-").Replace("/", "_").TrimEnd('=');

    // What the column holds: 64 lower-case hex characters (the columns are varchar(80)).
    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    // A token made before this change: Guid.NewGuid().ToString("N"), 32 hex characters.
    public static bool IsEarlierForm(string token)
    {
        if (token.Length != 32) return false;
        foreach (var c in token)
            if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    // What a token from a link is looked up by. Null when it cannot be a token at all (missing, or far
    // too long to be one), so a lookup never compares a column with null or an empty text.
    // - Hash: what every row holds from this release on. Start-up also replaced the tokens already
    //   stored with their hash (StartupSchemaRepair), so a link emailed before the release still opens.
    // - Earlier: only for a token in the earlier form (32 hex characters), the token itself; otherwise
    //   the hash again, so the query never carries a second meaning. It can match only a row written by
    //   the previous release in the minutes while the new one was starting (the start-up step has
    //   already run by then). A stored hash is 64 characters, so it can never be presented this way.
    //   To be taken out once every such row has run out (invitations last 7 days).
    public static LookupForms? ForLookup(string? token)
    {
        var trimmed = token?.Trim() ?? string.Empty;
        if (trimmed.Length < 20 || trimmed.Length > 100) return null;
        if (!IsEarlierForm(trimmed)) return new LookupForms(Hash(trimmed), Hash(trimmed));
        // The database compared the earlier form without regard to case; the stored ones are lower-case.
        var lower = trimmed.ToLowerInvariant();
        return new LookupForms(Hash(lower), lower);
    }

    public sealed record LookupForms(string Hash, string Earlier);
}
