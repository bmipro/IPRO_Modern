using IPRO.DataAccess;
using IPRO.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

public class NewsLetterDispatchJob
{
    private readonly IPRODbContext _db;
    private readonly NewsLetterDispatcher _dispatcher;
    private readonly ILogger<NewsLetterDispatchJob> _logger;

    public NewsLetterDispatchJob(IPRODbContext db, NewsLetterDispatcher dispatcher, ILogger<NewsLetterDispatchJob> logger)
    {
        _db = db; _dispatcher = dispatcher; _logger = logger;
    }

    public async Task RunAsync()
    {
        var now = DateTime.UtcNow;

        var retired = await SendClaims.RetireExhaustedAsync(_db, now, _logger);
        if (retired > 0)
        {
            _logger.LogWarning("{Count} abandoned send(s) were retired this pass.", retired);
        }

        // IDs only, untracked. This job used to load whole NewsLetterSend entities through the
        // repository, which tracks -- and the dispatcher shares this scoped context, so those
        // pre-claim copies would have been written back over the claim by the first per-recipient
        // save. Selecting ids is not an optimisation here, it is required for correctness.
        // 641: only advisers who may send (SendingAdvisers): a suspended or lapsed adviser's mail is held, not sent.
        var maySend = await SendingAdvisers.WhoMaySendAsync(_db, now);
        var due = await SendClaims.DueNewsletterSends(_db, now)
            .Where(s => maySend.Contains(s.AgentUserId))
            .AsNoTracking()
            .OrderBy(s => s.ScheduledAt)
            .Select(s => s.Id)
            .ToListAsync();

        foreach (var sendId in due)
        {
            try
            {
                _logger.LogInformation("Dispatching newsletter send {SendId}", sendId);
                await _dispatcher.DispatchSendAsync(sendId);
            }
            catch (Exception ex)
            {
                // 683 (audit 2026-11-26, S01-12): the dispatcher shares this context and lets a failed
                // recipient save escape with its rows still tracked; every later send in the pass then
                // failed at its own save. Start the next send clean; the dispatcher loads afresh.
                _db.ChangeTracker.Clear();
                // The claim stays set on purpose so the sweep can resume this send.
                _logger.LogError(ex, "Newsletter send {SendId} failed", sendId);
            }
        }
    }
}
