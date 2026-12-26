using System.Security.Claims;
using IPRO.DataAccess;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// Pre-launch audit, 2026-08-30. The third and last instance of one defect: an 8-hour SLIDING
// cookie that nothing ever re-checked against the database. Admin got ValidatePrincipal on
// 2026-08-20 (ADMIN-7), the agent portal on 2026-08-27 (M8, AgentCookieRevalidator) -- the CLIENT
// portal never did, so "Revoke portal access" nulled the password hash, told the agent "Portal
// access revoked", and changed nothing for a client already signed in.
//
// What that client kept: every document under /ClientPortalDocuments -- INCLUDING documents the
// agent uploaded after the revocation -- invoices, appointment requests, messages into the agent's
// inbox, and writes to their own contact record. Because the session slides, anyone who touched a
// portal page inside each 8-hour window held it indefinitely, and the agent had no way to end it.
//
// One primary-key lookup per authenticated request, plus one for the owning agent. Same trade the
// other two schemes made: correctness of revocation is worth more than a cached claim.
public class ClientPortalCookieRevalidator : CookieAuthenticationEvents
{
    // 683 (audit 2026-11-26, W11-02): the fingerprint of the portal password the session was made under, as an
    // adviser's session carries one (PortalSignIn.PasswordClaimType). Revoke and a new invitation both clear the
    // password, but a session made before them passed every check again once the client had activated anew:
    // the only way to reset a client's password did not end the sessions made with the old one.
    public const string PasswordClaimType = "cpw";

    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var db = context.HttpContext.RequestServices.GetRequiredService<IPRODbContext>();

        // 804: a session that was signed out is over, whoever still holds a copy of its cookie.
        if (await EndedSessions.IsEndedAsync(db, context.Principal?.FindFirstValue(EndedSessions.ClaimType)))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync("ClientPortal");
            return;
        }

        var clientIdClaim = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var agentIdClaim = context.Principal?.FindFirstValue("AgentUserId");

        // 678 (audit A-2): the address the session signed in with; a session from before the email changed ends.
        var emailClaim = context.Principal?.FindFirstValue(ClaimTypes.Email);
        var passwordClaim = context.Principal?.FindFirstValue(PasswordClaimType);
        if (await EvaluateAsync(db, clientIdClaim, agentIdClaim, emailClaim, passwordClaim) == Verdict.Reject)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync("ClientPortal");
        }
    }

    public enum Verdict { Ok, Reject }

    // The decision itself, separated so tests drive the whole matrix without cookies -- the shape
    // AdminCookieRevalidator and AgentCookieRevalidator established.
    //
    // Rejected when:
    //   - the client row is gone (deleted, or erased with their agent)
    //   - portal access was revoked: RevokePortal nulls PortalPasswordHash, which is precisely
    //     "this person may no longer sign in", so it must also mean "and may no longer stay in"
    //   - the owning agent is gone or deactivated -- a client's access is their agent's, the same
    //     rule team members already live under
    //   - the cookie's AgentUserId is not the client's real owner (defensive: a claim must never
    //     be usable to ride another agent's tenancy)
    //   - 683 (W11-02): the session does not carry the fingerprint of the password as it is now: it was made
    //     under an earlier password (before a Revoke or a new invitation), or before sessions carried one
    //     (every client signed in at that release signs in once more)
    public static async Task<Verdict> EvaluateAsync(IPRODbContext db, string? clientIdClaim, string? agentIdClaim, string? emailClaim, string? passwordClaim)
    {
        if (!int.TryParse(clientIdClaim, out var clientId)) return Verdict.Reject;
        if (!int.TryParse(agentIdClaim, out var agentId)) return Verdict.Reject;

        var client = await db.Clients.AsNoTracking()
            .Where(c => c.Id == clientId)
            .Select(c => new { c.Id, c.AgentUserId, c.PortalPasswordHash, c.Email })
            .FirstOrDefaultAsync();
        if (client is null) return Verdict.Reject;
        // 678 (audit A-2): signed in under an address the client no longer has (they changed it, or the adviser did).
        if (emailClaim != null && IPRO.Utility.CanonicalEmail.Canonical(emailClaim) != IPRO.Utility.CanonicalEmail.Canonical(client.Email ?? string.Empty))
            return Verdict.Reject;
        if (string.IsNullOrEmpty(client.PortalPasswordHash)) return Verdict.Reject;
        if (string.IsNullOrEmpty(passwordClaim)
            || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(TwoStepGate.Fingerprint(client.PortalPasswordHash)),
                System.Text.Encoding.ASCII.GetBytes(passwordClaim)))
            return Verdict.Reject;
        if (client.AgentUserId != agentId) return Verdict.Reject;

        var agent = await db.AgentUsers.AsNoTracking()
            .Where(a => a.Id == client.AgentUserId)
            .Select(a => new { a.Id, a.IsActive })
            .FirstOrDefaultAsync();
        if (agent is null || !agent.IsActive) return Verdict.Reject;

        return Verdict.Ok;
    }
}
