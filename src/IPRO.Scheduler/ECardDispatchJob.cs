using IPRO.DataAccess;
using IPRO.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

public class ECardDispatchJob
{
    private readonly IPRODbContext _db;
    private readonly ECardDispatcher _dispatcher;
    private readonly ILogger<ECardDispatchJob> _logger;

    public ECardDispatchJob(IPRODbContext db, ECardDispatcher dispatcher, ILogger<ECardDispatchJob> logger)
    {
        _db = db;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    public async Task RunAsync()
    {
        var now = DateTime.UtcNow;

        // Retire first, so a send that has exhausted its retries is not selected again on this pass.
        // This is the half of the stuck-send problem that is about TELLING somebody: before it, a
        // card left Sending by a crashed process sat there indefinitely and no log line ever
        // mentioned it.
        var retired = await SendClaims.RetireExhaustedAsync(_db, now, _logger);
        if (retired > 0)
        {
            _logger.LogWarning("{Count} abandoned send(s) were retired this pass.", retired);
        }

        // IDs ONLY, and untracked. Materialising the card entities here would put pre-claim copies in
        // the change tracker that the dispatcher shares, and the first SaveChangesAsync inside the
        // send loop would write Status=Scheduled straight back over the claim.
        //
        // The predicate is SendClaims.DueECards rather than a local Where, so what the job picks up
        // and what the claim will accept cannot drift apart. It also now includes stale Sending rows
        // -- that IS the sweep; there is no separate recovery job.
        // 641: only advisers who may send (SendingAdvisers): a suspended or lapsed adviser's mail is held, not sent.
        var maySend = await SendingAdvisers.WhoMaySendAsync(_db, now);
        var due = await SendClaims.DueECards(_db, now)
            .Where(c => maySend.Contains(c.AgentUserId))
            .AsNoTracking()
            .OrderBy(c => c.ScheduledAt)
            .Select(c => c.Id)
            .ToListAsync();

        foreach (var cardId in due)
        {
            try
            {
                _logger.LogInformation("Dispatching e-card {ECardId}", cardId);
                await _dispatcher.DispatchAsync(cardId);
            }
            catch (Exception ex)
            {
                // 683 (audit 2026-11-26, S01-12): the dispatcher shares this context and lets a failed
                // recipient save escape with its rows still tracked; every later card in the pass then
                // failed at its own save (a resumed one after mailing its first recipient). Start the
                // next card clean; the dispatcher loads afresh per card.
                _db.ChangeTracker.Clear();
                // Per-item isolation: one bad card must not stop the rest of the pass. The claim it
                // holds is deliberately NOT released here -- leaving it set is what lets the sweep
                // pick the card up again in 15 minutes rather than losing it.
                _logger.LogError(ex, "E-card {ECardId} dispatch failed", cardId);
            }
        }
    }
}
