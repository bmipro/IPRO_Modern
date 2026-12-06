using System.Security.Cryptography;
using System.Text.Json;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// Decision 39 (2026-12-06, audit 683 W01-21): an adviser's new login email, typed on their Profile, takes effect only when
// they click the link iPro emails to the NEW address (AccountController.ConfirmEmailChange). A typo used to move every reset
// link and emailed code to a stranger's inbox at once. Until the link is clicked the old address keeps working.
//
// Nothing secret is stored: the link carries the request, sealed with Data Protection (so it cannot be made or changed outside
// iPro), for this adviser, the new address, the login email it was asked from and the password it was asked under. It
// works for ValidFor; it stops working once the login email or the password changes (so it is used once: after it, the
// login email is no longer the one it names). SuperAdmin's change (Agents > Edit) still takes effect at once.
public static class EmailChangeLinks
{
    public const string Purpose = "IPRO.Web.EmailChange.v1";
    public static readonly TimeSpan ValidFor = TimeSpan.FromHours(24);

    // At most this many links an hour per adviser (AdviserSendAllowances): each one takes the password, but a session
    // must not be a way to send iPro's email to any address over and over.
    public const string AllowancePurpose = "email-change-link";
    public const int MostAnHour = 5;

    // What the Profile says when the link did not go; the login email stays as it was.
    public const string NotSent =
        "Your profile is saved, but we could not send the link to your new email address, so your login email has not changed. Check the address and try again in a few minutes.";
    public const string TooMany =
        "Your profile is saved, but we have already sent you 5 links this hour, so your login email has not changed. Use the newest link, or try again in an hour.";

    public static string Sent(string newEmail) =>
        $"Your profile is saved. To change your login email, click the link we emailed to {newEmail} within 24 hours. Until then, your login email stays as it was.";

    // A: the adviser; N: the new address; O: the login email when it was asked; P: the password's fingerprint
    // (TwoStepGate.Fingerprint); T: when, in UTC ticks.
    public sealed record Request(int A, string N, string O, string P, long T);

    public static string Issue(IDataProtectionProvider protection, AgentUser agent, string newEmail, DateTime nowUtc) =>
        protection.CreateProtector(Purpose).Protect(JsonSerializer.Serialize(new Request(
            agent.Id, newEmail.Trim().ToLowerInvariant(), (agent.Email ?? string.Empty).Trim(), TwoStepGate.Fingerprint(agent.PasswordHash), nowUtc.Ticks)));

    // Review fix (batch 23): when the adviser's login email last changed through a link, kept as the LastSentAt of an
    // allowance row (no new table). A link asked before that change is dead even if the email has come back to the one
    // it names (A to B, then B to A: the first link would otherwise move it to B again).
    public const string ChangedPurpose = "email-change-done";

    public static Task MarkChangedAsync(IPRODbContext db, int agentId, DateTime nowUtc) =>
        AdviserSendAllowances.TryTakeAsync(db, agentId, ChangedPurpose, TimeSpan.Zero, int.MaxValue, ValidFor, nowUtc);

    public static async Task<bool> AskedBeforeTheLastChangeAsync(IPRODbContext db, Request request)
    {
        var last = await db.AdviserSendAllowances.AsNoTracking()
            .Where(a => a.AgentUserId == request.A && a.Purpose == ChangedPurpose)
            .Select(a => a.LastSentAt).FirstOrDefaultAsync();
        return last != null && new DateTime(request.T, DateTimeKind.Utc) <= last.Value;
    }

    // The request a link carries, or null when it is not one iPro made.
    public static Request? Open(IDataProtectionProvider? protection, string? token)
    {
        if (protection == null || string.IsNullOrWhiteSpace(token)) return null;
        try
        {
            var request = JsonSerializer.Deserialize<Request>(protection.CreateProtector(Purpose).Unprotect(token.Trim()));
            return request == null || string.IsNullOrWhiteSpace(request.N) ? null : request;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    // True when the link may change this adviser's login email now: theirs, within ValidFor, and asked under the login
    // email and the password the account still has.
    public static bool StillGood(Request request, AgentUser agent, DateTime nowUtc)
    {
        if (request.A != agent.Id || !agent.IsActive) return false;
        if (!string.Equals(request.O, (agent.Email ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(request.P, TwoStepGate.Fingerprint(agent.PasswordHash), StringComparison.Ordinal)) return false;
        var age = nowUtc - new DateTime(request.T, DateTimeKind.Utc);
        return age <= ValidFor && age >= TimeSpan.FromMinutes(-5);
    }
}
