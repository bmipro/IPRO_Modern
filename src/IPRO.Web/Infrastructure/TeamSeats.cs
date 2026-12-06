using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// Decision 36 (2026-12-06, W01-09): team members above the package's seats, for example after a move to a package with
// fewer seats (5 members, 3 seats). Nothing is deleted or deactivated:
//   - My Team shows the members above the limit in red, with a sentence, and no member can be added (Add and a
//     reactivation already refuse while every seat is in use);
//   - 14 days (GraceDays) after the account was first seen over the limit, only the OLDEST active members (by when they
//     were added) up to the limit can sign in; the others are refused at sign-in with a clear sentence;
//   - removing or deactivating members, or an upgrade, lifts it at once: every check counts afresh.
// The 14 days start at AgentUser.TeamOverLimitSince, written here (its own statement, never by a save of the row) the first
// time the account is seen over the limit (My Team, a team member's sign-in) and cleared the first time it is seen within it.
// Nothing older is stored that says when the seats fell short: a package change, a SuperAdmin edit of the package's seats
// and a billing row's dates do not cover each other.
public static class TeamSeats
{
    public const int GraceDays = 14;

    public const string SignInRefused =
        "Your sign-in is paused. The account's iPro package has fewer team member seats than it has team members, and only " +
        "the members added first can sign in. Nothing of yours is deleted. Ask the account owner to remove or deactivate a " +
        "team member, or to upgrade the package; you can then sign in straight away.";

    // What My Team and the sign-in need to know. `AboveLimit`: the active members past the oldest `Limit`, newest last.
    // `OverSince`: when the account was first seen over the limit (null while it is within it).
    public sealed record Check(int Limit, int ActiveCount, IReadOnlyList<int> AboveLimit, DateTime? OverSince)
    {
        public bool Over => AboveLimit.Count > 0;

        // From when only the oldest members up to the limit can sign in.
        public DateTime? EnforcedFrom => OverSince?.AddDays(GraceDays);

        public bool Enforced(DateTime nowUtc) => Over && EnforcedFrom is { } from && nowUtc >= from;
    }

    // The package's team member seats: the ACTIVE billing row is the authority on the adviser's current package, with the
    // sign-up PackageId as the fallback (as the Profile page). My Team's Add and reactivation count against the same number.
    public static async Task<int> LimitAsync(IPRODbContext db, int agentId)
    {
        var activeBilling = await db.Billings.AsNoTracking().FirstOrDefaultAsync(b =>
            b.AgentUserId == agentId && b.Status == BillingStatus.Active);
        var billingRuleId = activeBilling?.BillingRuleId
            ?? await db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId).Select(a => (int?)a.PackageId).FirstOrDefaultAsync()
            ?? 0;
        if (billingRuleId == 0) return 0;

        var feature = await db.PackageFeatures.AsNoTracking().FirstOrDefaultAsync(f =>
            f.BillingRuleId == billingRuleId && f.FeatureCode == PackageFeatureCodes.TeamMembers);
        return feature is { IsIncluded: true } ? feature.LimitValue ?? 0 : 0;
    }

    // Counts the account's seats now, and starts or ends its 14 days to match.
    public static async Task<Check> CheckAsync(IPRODbContext db, int agentId, DateTime nowUtc)
    {
        var limit = Math.Max(0, await LimitAsync(db, agentId));
        var active = await db.TeamMembers.AsNoTracking()
            .Where(t => t.AgentUserId == agentId && t.IsActive)
            .OrderBy(t => t.CreatedAt).ThenBy(t => t.Id)
            .Select(t => t.Id)
            .ToListAsync();
        var above = active.Skip(limit).ToList();
        var since = await db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.TeamOverLimitSince).FirstOrDefaultAsync();

        if (above.Count > 0 && since == null)
        {
            // The first time it is seen: the 14 days start now. Conditional, so two requests at once keep the first date.
            await db.AgentUsers.Where(a => a.Id == agentId && a.TeamOverLimitSince == null)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.TeamOverLimitSince, (DateTime?)nowUtc));
            since = await db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.TeamOverLimitSince).FirstOrDefaultAsync() ?? nowUtc;
        }
        else if (above.Count == 0 && since != null)
        {
            // Within the limit again (members removed or deactivated, or an upgrade): a later shortfall starts its own 14 days.
            await db.AgentUsers.Where(a => a.Id == agentId && a.TeamOverLimitSince != null)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.TeamOverLimitSince, (DateTime?)null));
            since = null;
        }

        return new Check(limit, active.Count, above, since);
    }

    // Null when the member may sign in; otherwise the sentence the sign-in page shows. Only a member above the limit, and
    // only once the 14 days are over.
    public static Task<string?> SignInRefusalAsync(IPRODbContext db, TeamMember member, DateTime nowUtc) =>
        SignInRefusalAsync(db, member.AgentUserId, member.Id, nowUtc);

    public static async Task<string?> SignInRefusalAsync(IPRODbContext db, int agentUserId, int memberId, DateTime nowUtc)
    {
        var check = await CheckAsync(db, agentUserId, nowUtc);
        return check.Enforced(nowUtc) && check.AboveLimit.Contains(memberId) ? SignInRefused : null;
    }

    // True when a date stored on the account (AgentUser.TeamOverLimitSince) means the 14 days are over: only then is a
    // signed-in team member's session worth counting the seats for (AgentCookieRevalidator, on every request).
    public static bool GraceOver(DateTime? overSince, DateTime nowUtc) =>
        overSince is { } since && nowUtc >= since.AddDays(GraceDays);

    // The sentence My Team shows above the list while the account is over the limit. `from`: EnforcedFrom, already in the
    // adviser's own time zone.
    public static string Explanation(Check check, DateTime from, bool enforced)
    {
        var seats = check.Limit == 0
            ? "Your package does not include team member logins"
            : $"Your package includes {check.Limit} team member seat{(check.Limit == 1 ? "" : "s")}";
        var above = check.AboveLimit.Count;
        var who = check.Limit == 0
            ? "no team member"
            : $"only the {(check.Limit == 1 ? "member" : check.Limit + " members")} you added first";
        // The time too: the 14 days end at the clock time they began, not at the start or the end of that day.
        var date = from.ToString("MMM d, yyyy 'at' h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        var when = enforced
            ? $"Since {date}, {who} can sign in; the {(above == 1 ? "member" : above + " members")} shown in red {(above == 1 ? "is" : "are")} refused at sign-in."
            : $"From {date} (14 days), {who} can sign in; the {(above == 1 ? "member" : above + " members")} shown in red will be refused at sign-in.";
        return $"{seats}, and {check.ActiveCount} team member{(check.ActiveCount == 1 ? " is" : "s are")} active. {when} " +
               "Nobody is deleted. Remove or deactivate members (you choose who stays), or upgrade your package, to fix it at once.";
    }
}
