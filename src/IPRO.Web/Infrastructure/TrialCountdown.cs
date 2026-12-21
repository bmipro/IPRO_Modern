using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 791 (the owner, 2026-12-21): an adviser on a free trial was told when it ends only on Billing; the Dashboard and
// every other screen said nothing, and reminder emails go out only on the days set on the package. This works out
// what to say on every screen: the days left, counted in the adviser's own days (their time zone), and the date.
// It only reads: opening a screen must never start a billing change (701, 6).
public static class TrialCountdown
{
    // The colour turns to a warning for the last days.
    public const int LastDays = 3;

    // A trial that ended longer ago than this is not spoken of here: the account has either subscribed or is limited
    // to Billing, which says so itself. It also spares every later screen the subscription look-up.
    public const int SilentAfterDays = 30;

    public sealed record Notice(int DaysLeft, DateTime EndsLocal, bool Ended)
    {
        public bool Soon => !Ended && DaysLeft <= LastDays;

        public string Sentence => Ended
            ? $"Your free trial ended on {EndsLocal:MMMM d}."
            : DaysLeft <= 0 ? "Your free trial ends today."
            : DaysLeft == 1 ? $"Your free trial ends tomorrow, {EndsLocal:MMMM d}."
            : $"Your free trial ends in {DaysLeft} days, on {EndsLocal:MMMM d}.";

        public string Short => Ended ? "Free trial ended"
            : DaysLeft <= 0 ? "Free trial: ends today"
            : DaysLeft == 1 ? "Free trial: 1 day left"
            : $"Free trial: {DaysLeft} days left";
    }

    public static Notice? Describe(DateTime? trialEndsUtc, string? timeZone, DateTime nowUtc)
    {
        if (trialEndsUtc is not { } ends) return null;
        if (ends < nowUtc.AddDays(-SilentAfterDays)) return null;
        var endsLocal = AgentTimeZoneHelper.FromUtc(ends, timeZone);
        var nowLocal = AgentTimeZoneHelper.FromUtc(nowUtc, timeZone);
        var ended = ends <= nowUtc;
        var days = ended ? 0 : Math.Max(0, (endsLocal.Date - nowLocal.Date).Days);
        return new Notice(days, endsLocal, ended);
    }

    // Null for an account that is not on a trial: never had one, has a subscription, or still holds days it paid for.
    public static async Task<Notice?> ForAsync(IPRODbContext db, int agentId, DateTime nowUtc)
    {
        var agent = await db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId)
            .Select(a => new { a.TrialEndsAt, a.TimeZone }).FirstOrDefaultAsync();
        var notice = Describe(agent?.TrialEndsAt, agent?.TimeZone, nowUtc);
        if (notice == null) return null;
        var paying = await db.Billings.AsNoTracking().AnyAsync(b => b.AgentUserId == agentId
            && (b.Status == BillingStatus.Active
                || ((b.Status == BillingStatus.Cancelled || b.Status == BillingStatus.Expired) && b.PaidThroughAt != null && b.PaidThroughAt > nowUtc)));
        return paying ? null : notice;
    }
}
