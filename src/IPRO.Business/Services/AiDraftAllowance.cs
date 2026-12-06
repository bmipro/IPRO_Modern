using IPRO.DataAccess;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Business.Services;

// 678 (audit 2026-11-24 F-4): "Draft with AI" (newsletters, articles, social posts) sent whatever topic was posted,
// up to the 4 MB form limit, as often as one address could post: one account could run up the Anthropic bill by tens
// of dollars a minute, and nothing showed which. Now a topic is at most MaxTopicLength characters, each account has
// a number of drafts a day (counted before the call, so a burst cannot run past it), and what each account used is
// recorded (AiAdviserDailyUsages) beside the platform's total (AiUsageDailyLog). A spend limit in the Anthropic
// console is the outer fence (the owner's setting).
//
// 679 (the owner, 2026-11-25: "one number for everyone", set in SuperAdmin): the number a day is
// AiBillingSettings.DraftsPerAccountPerDay, on SuperAdmin's AI Usage page (DefaultPerDay until changed). The day is the
// account's own (its time zone), and a draft the AI service did not answer is given back.
//
// 683 (audit 2026-11-26, DAT-4; the owner, 2026-12-01): every failed draft was given back, the ones Anthropic ran and
// billed included, so the number a day did not cap what an account could cost. Now the first FreeFailuresPerDay
// failed drafts of an account's day are given back as before; after that a failure iPro may have been charged for
// (AiFailure.MayBeBilled) uses a draft, and one that never ran is still always given back (FailedAsync). The worst
// case for an account's day is its number plus FreeFailuresPerDay.
//
// 683 (audit 2026-11-26, L01-06; TODO 702 item 6): SuperAdmin can switch AI off for one account (AgentUser.AiDisabled).
// Every drafting page takes its draft here before anything is sent, so this is where the switch is kept: an account
// with AI off is refused in TryTakeAsync, and nothing of its topic leaves iPro.
public static class AiDraftAllowance
{
    public const int MaxTopicLength = 500;
    public const int DefaultPerDay = 40;
    public const int MinPerDay = 1;
    public const int MaxPerDay = 1000;
    public const int FreeFailuresPerDay = 3;

    public const string AiOffMessage = "AI features are switched off for this account. Contact iPro to turn them back on.";

    // AiOff: refused because SuperAdmin switched AI off for the account; Limit is then 0, which no real limit is.
    // 683 (audit 2026-11-26, DAT-7): Day is the account's day the draft was taken in. FinishAsync and FailedAsync are
    // given it, so a draft that starts before the account's midnight and ends after it is finished on the day it was
    // counted in (they worked the day out again, found the next day's row or none, and the draft was not given back).
    public sealed record Allowance(bool Allowed, int Limit, bool AiOff = false, DateTime? Day = null);

    public static string? TopicProblem(string? topic) =>
        string.IsNullOrWhiteSpace(topic) ? "Enter a topic first, then draft with AI."
        : topic.Trim().Length > MaxTopicLength ? $"Keep the topic under {MaxTopicLength} characters: a sentence or two is plenty."
        : null;

    // What a refused TryTakeAsync tells the adviser. The drafting pages call it with the allowance's limit: an account
    // with AI switched off has none (0), and is told that instead.
    public static string UsedUpMessage(int limit) =>
        limit < MinPerDay
            ? AiOffMessage
            : $"You have used today's {limit} AI drafts. More are available tomorrow; meanwhile you can write it yourself.";

    // What the adviser is told when a failed draft was counted (FailedAsync answered true): that it was, and why.
    // "what" is the thing being drafted: "article", "newsletter", "post".
    public static string CountedFailureMessage(string what) =>
        $"The AI service did not finish this draft, or its answer could not be read. It was counted as one of today's AI drafts, " +
        $"because the request reached the AI service and iPro may be charged for it (the first {FreeFailuresPerDay} failed drafts in a day are not counted). " +
        $"Try again in a moment, or write the {what} yourself.";

    // SuperAdmin's switch for one account. Read fresh each time: it must hold from the moment it is set.
    public static Task<bool> IsAiOffAsync(IPRODbContext db, int agentUserId) =>
        db.AgentUsers.AsNoTracking().Where(a => a.Id == agentUserId).Select(a => a.AiDisabled).FirstOrDefaultAsync();

    public static string? LimitProblem(int perDay) =>
        perDay is < MinPerDay or > MaxPerDay ? $"Enter a number from {MinPerDay} to {MaxPerDay}." : null;

    // SuperAdmin's number, or the default when it was never set.
    public static async Task<int> LimitAsync(IPRODbContext db)
    {
        var limit = await db.AiBillingSettings.AsNoTracking().Where(s => s.Id == 1).Select(s => (int?)s.DraftsPerAccountPerDay).FirstOrDefaultAsync();
        return limit is >= MinPerDay and <= MaxPerDay ? limit.Value : DefaultPerDay;
    }

    // The account's own date today (its time zone), which is the day its drafts are counted in.
    public static async Task<DateTime> DayAsync(IPRODbContext db, int agentUserId, DateTime nowUtc)
    {
        var zone = await db.AgentUsers.AsNoTracking().Where(a => a.Id == agentUserId).Select(a => a.TimeZone).FirstOrDefaultAsync();
        return AgentLocalTime.FromUtc(nowUtc, zone).Date;
    }

    // Takes one of the account's drafts for its day, or refuses when the day's are used.
    public static async Task<Allowance> TryTakeAsync(IPRODbContext db, int agentUserId, DateTime nowUtc)
    {
        // 683 (audit 2026-11-26, L01-06): AI switched off for this account in SuperAdmin: no draft is taken, and the
        // page that asked sends nothing to the AI service.
        if (await IsAiOffAsync(db, agentUserId)) return new Allowance(false, 0, AiOff: true);

        var limit = await LimitAsync(db);
        var day = await DayAsync(db, agentUserId, nowUtc);
        await db.Database.ExecuteSqlInterpolatedAsync($@"INSERT INTO `AiAdviserDailyUsages`
            (`AgentUserId`, `Date`, `CallCount`, `FailedCount`, `InputTokens`, `OutputTokens`, `UpdatedAt`)
            VALUES ({agentUserId}, {day}, 1, 0, 0, 0, {nowUtc})
            ON DUPLICATE KEY UPDATE `CallCount` = `CallCount` + 1, `UpdatedAt` = {nowUtc}");
        var count = await db.AiAdviserDailyUsages.AsNoTracking()
            .Where(u => u.AgentUserId == agentUserId && u.Date == day)
            .Select(u => u.CallCount)
            .FirstOrDefaultAsync();
        if (count <= limit) return new Allowance(true, limit, Day: day);
        await GiveBackAsync(db, agentUserId, day, nowUtc);   // a refused try is not a draft
        return new Allowance(false, limit, Day: day);
    }

    // After the call: what it used, for the account's row and the platform's day; a call the AI service did not
    // answer (nothing used) gives its draft back.
    // takenOn (683, DAT-7): the Allowance's Day; without it the day is worked out from nowUtc, as before.
    public static async Task FinishAsync(IPRODbContext db, int agentUserId, long inputTokens, long outputTokens, DateTime nowUtc, DateTime? takenOn = null)
    {
        var day = takenOn ?? await DayAsync(db, agentUserId, nowUtc);
        if (inputTokens <= 0 && outputTokens <= 0)
        {
            await GiveBackAsync(db, agentUserId, day, nowUtc);
            return;
        }
        await db.AiAdviserDailyUsages
            .Where(u => u.AgentUserId == agentUserId && u.Date == day)
            .ExecuteUpdateAsync(u => u
                .SetProperty(x => x.InputTokens, x => x.InputTokens + inputTokens)
                .SetProperty(x => x.OutputTokens, x => x.OutputTokens + outputTokens)
                .SetProperty(x => x.UpdatedAt, nowUtc));
        await AiUsageRecorder.RecordAsync(db, 1, inputTokens, outputTokens);
        await db.SaveChangesAsync();
    }

    // 683 (audit 2026-11-26, DAT-4): after a call that gave the adviser no draft. Every failed draft of the account's
    // day is counted (FailedCount). The draft taken for it is given back when the request never ran (always), and for
    // the first FreeFailuresPerDay failures of the day whatever they were; from the next one on, a failure that may
    // have been billed keeps its draft. True: this failed draft was counted, and the adviser is to be told
    // (CountedFailureMessage). What the answer is known to have used is recorded either way: it was spent.
    // Two failed drafts of one account finishing in the same moment can both read the higher count, so the later of
    // the free ones may be counted: the error is on the side of the limit, and needs two at once.
    public static async Task<bool> FailedAsync(IPRODbContext db, int agentUserId, IPRO.Business.Interfaces.AiFailure failure, long inputTokens, long outputTokens, DateTime nowUtc, DateTime? takenOn = null)
    {
        var day = takenOn ?? await DayAsync(db, agentUserId, nowUtc);   // 683 (DAT-7): the day the draft was taken in
        await db.AiAdviserDailyUsages
            .Where(u => u.AgentUserId == agentUserId && u.Date == day)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.FailedCount, x => x.FailedCount + 1).SetProperty(x => x.UpdatedAt, nowUtc));
        var failures = await db.AiAdviserDailyUsages.AsNoTracking()
            .Where(u => u.AgentUserId == agentUserId && u.Date == day)
            .Select(u => u.FailedCount)
            .FirstOrDefaultAsync();

        var counted = failure == IPRO.Business.Interfaces.AiFailure.MayBeBilled && failures > FreeFailuresPerDay;
        if (!counted) await GiveBackAsync(db, agentUserId, day, nowUtc);

        if (inputTokens > 0 || outputTokens > 0)
        {
            await db.AiAdviserDailyUsages
                .Where(u => u.AgentUserId == agentUserId && u.Date == day)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.InputTokens, x => x.InputTokens + inputTokens)
                    .SetProperty(x => x.OutputTokens, x => x.OutputTokens + outputTokens)
                    .SetProperty(x => x.UpdatedAt, nowUtc));
            await AiUsageRecorder.RecordAsync(db, 1, inputTokens, outputTokens);
            await db.SaveChangesAsync();
        }
        return counted;
    }

    private static Task<int> GiveBackAsync(IPRODbContext db, int agentUserId, DateTime day, DateTime nowUtc) =>
        db.AiAdviserDailyUsages
            .Where(u => u.AgentUserId == agentUserId && u.Date == day && u.CallCount > 0)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.CallCount, x => x.CallCount - 1).SetProperty(x => x.UpdatedAt, nowUtc));
}
