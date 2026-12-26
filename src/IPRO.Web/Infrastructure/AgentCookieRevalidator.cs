using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using IPRO.DataAccess;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// M8 (2026-08-27). ADMIN-7 gave the Admin app a ValidatePrincipal on 2026-08-20 so a demoted or
// deactivated ADMIN lost their powers immediately instead of at cookie expiry. The agent portal
// never got the same treatment -- the audit's words were "fixed in Admin only" -- so an agent's
// 8-hour SLIDING cookie kept full portal access no matter what the database said. Deactivating an
// agent changed a row and nothing else; and because the session slides, an agent who kept using
// the portal could hold that access indefinitely.
//
// The case that makes it urgent: an agent DELETED through the eraser. Their rows are shredded,
// their site serves the not-published page -- and their cookie is still walking around the portal
// until it expires, against an account that no longer exists.
//
// One primary-key lookup per authenticated request (two when a team member is signed in). The
// same trade Admin made and for the same reason: correctness of revocation is worth far more than
// a cached claim.
public class AgentCookieRevalidator : CookieAuthenticationEvents
{
    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        // Decision 46 (2026-12-06): first, and without the database: a session past its fixed end is over.
        var age = EvaluateAge(context.Principal, context.Properties, DateTimeOffset.UtcNow);
        if (age.Verdict == AgeVerdict.Ended)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        var db = context.HttpContext.RequestServices.GetRequiredService<IPRODbContext>();

        // 804: a session that was signed out is over, whoever still holds a copy of its cookie.
        if (await EndedSessions.IsEndedAsync(db, context.Principal?.FindFirstValue(EndedSessions.ClaimType)))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        var agentIdClaim = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var teamMemberClaim = context.Principal?.FindFirstValue("TeamMemberId");

        if (await EvaluateAsync(db, agentIdClaim, teamMemberClaim) == Verdict.Reject)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        // 593: two-step sign-in. A session made before it was turned on (a "Remember me" week included),
        // or before it was turned off or reset, or before the password last changed, ends here; an account
        // required to have it, without it, may only set it up (Program.cs sends every other page there).
        switch (await EvaluateSignInAsync(db, agentIdClaim, teamMemberClaim, context.Principal?.FindFirstValue(TwoStepGate.ClaimType),
                    context.Principal?.FindFirstValue(PortalSignIn.PasswordClaimType)))
        {
            case TwoStepVerdict.Reject:
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            case TwoStepVerdict.SetupRequired:
                context.HttpContext.Items[TwoStepGate.SetupRequiredItem] = true;
                break;
        }

        // Decision 46: a session from before it goes on with the time its cookie was issued as its sign-in time. A cookie
        // that is renewed as it is used is written again with that time in it (once: after this it carries the claim);
        // a "Remember me" cookie is never renewed and ends by its own date, so it is only read that way.
        if (age.Verdict == AgeVerdict.StampNow && context.Principal != null)
        {
            context.ReplacePrincipal(PortalSignIn.WithSessionStamp(context.Principal, age.SignedInAt, age.Remembered));
            if (!age.Remembered) context.ShouldRenew = true;
        }
    }

    public enum AgeVerdict { Ok, Ended, StampNow }

    public readonly record struct SessionAge(AgeVerdict Verdict, DateTimeOffset SignedInAt, bool Remembered);

    // Decision 46 (2026-12-06): an adviser's or team member's sign-in ends 24 hours after it began, or 7 days after
    // with "Remember me", however much it is used (PortalSignIn.Ended). The 8-hour cookie begins again with every use,
    // so before this a session in use never ended, and a copied cookie could be kept alive for months.
    //
    // A cookie made before this has no sign-in time in it. What its ticket says stands in for it: the time it was
    // issued. For a "Remember me" cookie that IS the sign-in (it is never renewed). For the others it is the last time
    // the cookie was renewed, the latest the sign-in can have been: such a session gets at most 24 hours from then,
    // instead of every adviser at work being signed out in the middle of the release. A ticket with no issued time
    // at all (the cookie handler always writes one) ends now.
    public static SessionAge EvaluateAge(ClaimsPrincipal? principal, AuthenticationProperties? properties, DateTimeOffset now)
    {
        if (PortalSignIn.SignedInAt(principal) is { } signedInAt)
        {
            var remembered = PortalSignIn.Remembered(principal);
            return new SessionAge(PortalSignIn.Ended(signedInAt, remembered, now) ? AgeVerdict.Ended : AgeVerdict.Ok, signedInAt, remembered);
        }
        if (properties?.IssuedUtc is not { } issued) return new SessionAge(AgeVerdict.Ended, now, false);
        var kept = properties.IsPersistent && properties.AllowRefresh == false;
        return new SessionAge(PortalSignIn.Ended(issued, kept, now) ? AgeVerdict.Ended : AgeVerdict.StampNow, issued, kept);
    }

    public enum Verdict { Ok, Reject }

    // The decision itself, separated so tests can drive the whole matrix without cookies -- the
    // shape AdminCookieRevalidator.Evaluate established.
    //
    // A team member signs in with their own email and acts AS the agent: NameIdentifier holds the
    // AGENT's id, with a TeamMemberId marker claim alongside. So a session can be revoked from
    // either end, and both are checked:
    //   - the agent must exist and be active (covers deletion, deactivation, and takes the whole
    //     team down with the account, which is correct -- the team's access is the agent's)
    //   - when the marker claim is present, that team member must also exist, be active, and
    //     still belong to THIS agent (the last guard is defensive: a marker claim must never be
    //     usable to ride another agent's session)
    public static async Task<Verdict> EvaluateAsync(IPRODbContext db, string? agentIdClaim, string? teamMemberIdClaim)
    {
        if (!int.TryParse(agentIdClaim, out var agentId)) return Verdict.Reject;

        var agent = await db.AgentUsers.AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => new { a.Id, a.IsActive, a.TeamOverLimitSince })
            .FirstOrDefaultAsync();
        if (agent is null || !agent.IsActive) return Verdict.Reject;

        if (string.IsNullOrEmpty(teamMemberIdClaim)) return Verdict.Ok;

        if (!int.TryParse(teamMemberIdClaim, out var teamMemberId)) return Verdict.Reject;

        var member = await db.TeamMembers.AsNoTracking()
            .Where(m => m.Id == teamMemberId)
            .Select(m => new { m.Id, m.IsActive, m.AgentUserId })
            .FirstOrDefaultAsync();
        if (member is null || !member.IsActive || member.AgentUserId != agentId) return Verdict.Reject;

        // Decision 36 (2026-12-06): once the account's 14 days above its package's seats are over, a member above the seats
        // is refused at sign-in, and a session they opened before (a "Remember me" week) ends here too. The seats are
        // counted only when the date read above is set and past, so every other request costs nothing more.
        var now = DateTime.UtcNow;
        if (TeamSeats.GraceOver(agent.TeamOverLimitSince, now)
            && await TeamSeats.SignInRefusalAsync(db, agentId, teamMemberId, now) != null)
            return Verdict.Reject;

        return Verdict.Ok;
    }

    public enum TwoStepVerdict { Ok, Reject, SetupRequired }

    // 593. The session against the person (the adviser, or the team member signed in as themself):
    //   - the password: the session must carry the fingerprint of the password hash as it is now -- a new
    //     password since the session began ends it (PortalSignIn.PasswordClaimType);
    //   - two-step on: the session must carry the current stamp -- it passed the second step since the
    //     last time two-step was turned on (or its recovery codes were made new);
    //   - two-step off: a session carrying a stamp is from before it was turned off or reset, and ends;
    //   - off but required for the account (SuperAdmin): the session may only set it up.
    // One round trip (indexed lookups as subqueries of the agent's row), on every request.
    public static async Task<TwoStepVerdict> EvaluateSignInAsync(IPRODbContext db, string? agentIdClaim, string? teamMemberIdClaim,
        string? twoStepClaim, string? passwordClaim)
    {
        if (!int.TryParse(agentIdClaim, out var agentId)) return TwoStepVerdict.Reject;
        var memberId = 0;
        if (!string.IsNullOrEmpty(teamMemberIdClaim) && !int.TryParse(teamMemberIdClaim, out memberId)) return TwoStepVerdict.Reject;

        var state = await db.AgentUsers.AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => new
            {
                AdviserHash = a.PasswordHash,
                MemberHash = db.TeamMembers.Where(m => m.Id == memberId && m.AgentUserId == agentId).Select(m => m.PasswordHash).FirstOrDefault(),
                Stamp = db.TwoStepSignIns.Where(t => t.AgentUserId == agentId && t.TeamMemberId == memberId).Select(t => t.Stamp).FirstOrDefault(),
                Required = db.TwoStepRequirements.Any(r => r.AgentUserId == agentId)
            })
            .FirstOrDefaultAsync();
        if (state == null) return TwoStepVerdict.Reject;
        var passwordHash = memberId == 0 ? state.AdviserHash : state.MemberHash;
        if (passwordHash == null || string.IsNullOrEmpty(passwordClaim)
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(TwoStepGate.Fingerprint(passwordHash)), Encoding.ASCII.GetBytes(passwordClaim)))
            return TwoStepVerdict.Reject;
        if (state.Stamp != null)
            return string.Equals(state.Stamp, twoStepClaim, StringComparison.Ordinal) ? TwoStepVerdict.Ok : TwoStepVerdict.Reject;
        if (!string.IsNullOrEmpty(twoStepClaim)) return TwoStepVerdict.Reject;
        return state.Required ? TwoStepVerdict.SetupRequired : TwoStepVerdict.Ok;
    }
}
