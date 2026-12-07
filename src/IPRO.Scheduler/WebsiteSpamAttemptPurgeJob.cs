using System.Diagnostics;
using IPRO.DataAccess;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// Decision 48 (2026-12-06; 683, audit 2026-11-26, W07-15, second half). Every form post a website turned down as spam
// (the hidden field filled in, sent too fast, the security question wrong) leaves a WebsiteSpamAttempts row with the
// sender's IP address, and nothing ever deleted one but the erasure of a whole account. Once a night the rows older
// than KeepDays days are removed, for every adviser's site. Rows inside the 90 days stay as they are; leads, contacts
// and every other table are not touched. What goes is gone for good.
//
// A little at a time, as PageViewRetentionJob does it:
//   - each DELETE takes at most BatchRows rows and is its own short transaction;
//   - the table has no index on CreatedAt alone, so it is cleared adviser by adviser through
//     IX_WebsiteSpamAttempts_AgentUserId_CreatedAt (every row belongs to an adviser). Which advisers have a row that
//     old is one read of that same index;
//   - the whole run stops after TimeBudget, and the next night goes on where this one stopped.
// Running it twice does no harm: the second run finds nothing older than the cutoff. A failure is logged and ends the
// run; nothing here is needed by anything else.
public class WebsiteSpamAttemptPurgeJob
{
    public const int KeepDays = 90;
    public const int BatchRows = 2000;
    public static readonly TimeSpan TimeBudget = TimeSpan.FromMinutes(2);

    private readonly IPRODbContext _db;
    private readonly ILogger<WebsiteSpamAttemptPurgeJob> _logger;

    public WebsiteSpamAttemptPurgeJob(IPRODbContext db, ILogger<WebsiteSpamAttemptPurgeJob> logger)
    {
        _db = db; _logger = logger;
    }

    public static DateTime Cutoff(DateTime nowUtc) => nowUtc.AddDays(-KeepDays);

    // Returns how many rows were removed.
    public Task<int> RunAsync() => RunAsync(DateTime.UtcNow, TimeBudget);

    public async Task<int> RunAsync(DateTime nowUtc, TimeSpan budget)
    {
        var cutoff = Cutoff(nowUtc);
        var started = Stopwatch.GetTimestamp();
        bool OutOfTime() => Stopwatch.GetElapsedTime(started) >= budget;
        var rows = 0;
        var finished = true;
        try
        {
            var agentIds = await _db.WebsiteSpamAttempts.AsNoTracking()
                .Where(a => a.CreatedAt < cutoff)
                .Select(a => a.AgentUserId)
                .Distinct()
                .OrderBy(id => id)
                .ToListAsync();
            foreach (var agentId in agentIds)
            {
                while (true)
                {
                    if (OutOfTime()) { finished = false; break; }
                    var removed = await _db.Database.ExecuteSqlRawAsync(
                        $"DELETE FROM `WebsiteSpamAttempts` WHERE `AgentUserId` = {{0}} AND `CreatedAt` < {{1}} LIMIT {BatchRows}", agentId, cutoff);
                    rows += removed;
                    if (removed < BatchRows) break;
                }
                if (!finished) break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Spam-attempt clean-up stopped after removing {Rows} blocked form post(s) older than {Cutoff:yyyy-MM-dd}; the next run goes on.",
                rows, cutoff);
            return rows;
        }

        if (!finished)
        {
            _logger.LogWarning("Spam-attempt clean-up used its {Minutes} minutes: {Rows} blocked form post(s) older than {Cutoff:yyyy-MM-dd} removed so far; the next run goes on.",
                budget.TotalMinutes, rows, cutoff);
        }
        else if (rows > 0)
        {
            _logger.LogInformation("Spam-attempt clean-up: removed {Rows} blocked form post(s) older than {Cutoff:yyyy-MM-dd} ({Days} days).",
                rows, cutoff, KeepDays);
        }
        return rows;
    }
}
