using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Business.Services;

public static class AiUsageRecorder
{
    // Haiku 4.5 base pricing as of 2026-07-21 (platform.claude.com/docs/en/about-claude/pricing): $1/MTok input, $5/MTok output.
    private const decimal InputCostPerMillionTokens = 1.00m;
    private const decimal OutputCostPerMillionTokens = 5.00m;

    public static async Task RecordAsync(IPRODbContext db, int callCount, long inputTokens, long outputTokens)
    {
        if (callCount <= 0) return;

        var estimatedCost = (inputTokens / 1_000_000m) * InputCostPerMillionTokens
                           + (outputTokens / 1_000_000m) * OutputCostPerMillionTokens;

        // 683 (audit 2026-11-26, DAT-6): the day's row is added to in the database, in one statement. It was read,
        // changed in memory and saved later, so two calls finishing together each wrote their own total over the
        // other's (counts lost), and two first calls of a day both added a row: the second failed on the unique date
        // after its draft was made. Written now, not at the caller's next save.
        var now = DateTime.UtcNow;
        var today = now.Date;
        var updated = await db.AiUsageDailyLogs
            .Where(l => l.Date == today)
            .ExecuteUpdateAsync(u => u
                .SetProperty(l => l.CallCount, l => l.CallCount + callCount)
                .SetProperty(l => l.InputTokens, l => l.InputTokens + inputTokens)
                .SetProperty(l => l.OutputTokens, l => l.OutputTokens + outputTokens)
                .SetProperty(l => l.EstimatedCostUsd, l => l.EstimatedCostUsd + estimatedCost)
                .SetProperty(l => l.UpdatedAt, now));
        if (updated > 0) return;

        // The day's first call. If another one adds the row first, the unique date (IX_AiUsageDailyLogs_Date) turns
        // this insert into the same addition.
        await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO `AiUsageDailyLogs` (`Date`, `CallCount`, `InputTokens`, `OutputTokens`, `EstimatedCostUsd`, `UpdatedAt`)
VALUES ({today}, {callCount}, {inputTokens}, {outputTokens}, {estimatedCost}, {now})
ON DUPLICATE KEY UPDATE `CallCount` = `CallCount` + {callCount}, `InputTokens` = `InputTokens` + {inputTokens},
    `OutputTokens` = `OutputTokens` + {outputTokens}, `EstimatedCostUsd` = `EstimatedCostUsd` + {estimatedCost}, `UpdatedAt` = {now}");
    }
}
