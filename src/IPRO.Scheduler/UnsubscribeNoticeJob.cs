using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// 683 (audit 2026-11-26, W06-04; the owner's decision of 2026-12-01, entry 10): at most one notice email an hour per
// adviser when clients' email stops (an unsubscribe, a bounce, a spam report).
//
// Before: one email per client, sent at once from inside the mail provider's report to us. A newsletter to a list
// with 120 dead addresses sent the adviser 120 emails within a minute and used up the hour's allowance that sign-in
// codes and password resets share, for every adviser.
//
// Now: UnsubscribeNotifier only marks the client's row (Client.EmailOptOutNoticeOwedAt). This job runs once an hour
// and sends each adviser who is owed anything ONE email listing everyone since the last one, each with its reason
// and what to do (UnsubscribeNotifier.Compose; a list longer than MostListed names is cut, with a line saying where
// the rest are). 120 bounces arrive together in one email.
//
// Never twice: the adviser's hour is claimed first, in one statement (AdviserSendAllowances), so two runs at the same
// time cannot both send. The markers are cleared only after the provider accepted the email; a refusal or a "not
// now" keeps them, is written to the log at Warning, and the next hourly run tries again.
public class UnsubscribeNoticeJob
{
    // The claim on an adviser's hour. A little under the hour, so that a run that starts a few seconds earlier than
    // the last one (the schedule is hourly; start times wander by seconds) is not refused.
    public const string AllowancePurpose = "unsubscribe-notice";
    public static readonly TimeSpan AtMostEvery = TimeSpan.FromMinutes(50);

    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<UnsubscribeNoticeJob> _logger;

    public UnsubscribeNoticeJob(IPRODbContext db, IEmailService email, IConfiguration configuration, ILogger<UnsubscribeNoticeJob> logger)
    {
        _db = db;
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task RunAsync()
    {
        var now = DateTime.UtcNow;
        var adviserIds = await _db.Clients.AsNoTracking()
            .Where(c => c.EmailOptOutNoticeOwedAt != null && c.EmailOptOutNoticeOwedAt <= now)
            .Select(c => c.AgentUserId)
            .Distinct()
            .ToListAsync();

        foreach (var adviserId in adviserIds)
        {
            try
            {
                // False: the provider has no send slot for now. Every adviser after this one would get the same
                // answer; they keep their markers and the next hourly run sends.
                if (!await NotifyAdviserAsync(adviserId, now)) break;
            }
            catch (Exception ex)
            {
                // One adviser's failure must not stop the others. Their markers are still set (they are cleared
                // only after a send), so the next run tries again.
                _logger.LogError(ex, "The hourly email-stopped notice for adviser {AdviserId} failed; it is tried again next hour.", adviserId);
            }
        }
    }

    // Sends one adviser's notice. Returns false only when the provider deferred the send (stop the run).
    private async Task<bool> NotifyAdviserAsync(int adviserId, DateTime now)
    {
        var owed = await _db.Clients.AsNoTracking()
            .Where(c => c.AgentUserId == adviserId && c.EmailOptOutNoticeOwedAt != null && c.EmailOptOutNoticeOwedAt <= now)
            .OrderBy(c => c.EmailOptOutNoticeOwedAt).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.FirstName, c.LastName, c.Email, c.EmailOptOutAt, c.EmailOptOutSource })
            .ToListAsync();
        if (owed.Count == 0) return true;
        var owedIds = owed.Select(c => c.Id).ToList();

        var adviser = await _db.AgentUsers.AsNoTracking()
            .Where(a => a.Id == adviserId)
            .Select(a => new { a.Email, a.FirstName, a.LastName, a.IsActive })
            .FirstOrDefaultAsync();

        // Nobody to tell: the account is gone or has no address. The markers go, or they would be read every hour for ever.
        if (adviser == null || string.IsNullOrWhiteSpace(adviser.Email))
        {
            await ClearAsync(owedIds, now);
            return true;
        }
        // A deactivated account is not emailed. Its markers stay: if it is reinstated, the next run tells it.
        if (!adviser.IsActive) return true;

        // A client who has been switched back on since (resubscribed, or the bounced address was corrected) is not listed.
        var stopped = owed
            .Where(c => c.EmailOptOutAt != null)
            .Select(c => UnsubscribeNotifier.StoppedOf(c.FirstName, c.LastName, c.Email, c.EmailOptOutSource))
            .ToList();
        if (stopped.Count == 0)
        {
            await ClearAsync(owedIds, now);
            return true;
        }

        // The adviser's hour, claimed before the send: only the run whose claim changed the row sends.
        if (!await AdviserSendAllowances.TryTakeAsync(_db, adviserId, AllowancePurpose, AtMostEvery, 1, AtMostEvery, now))
            return true;

        var clientsUrl = $"{IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(_configuration)}/portal/Clients?newsletter=no";
        var (subject, html, text) = UnsubscribeNotifier.Compose(stopped, clientsUrl);
        var name = $"{adviser.FirstName} {adviser.LastName}".Trim();
        var result = await _email.SendDetailedAsync(
            adviser.Email,
            string.IsNullOrWhiteSpace(name) ? adviser.Email : name,
            subject,
            html,
            text,
            customArgs: new Dictionary<string, string> { ["ipro_entity"] = UnsubscribeNotifier.BulkEntity });

        if (!result.Success)
        {
            // The markers stay, so nothing is lost: the next hourly run sends the same list (and anyone added since).
            _logger.LogWarning(
                "The hourly email-stopped notice for adviser {AdviserId} ({Count} client(s)) was not sent: {Reason}. It is tried again next hour.",
                adviserId, stopped.Count, result.DetailOrMessage);   // TODO 748 (X04-03): the provider's own answer, for support
            return !result.IsDeferred;
        }

        await ClearAsync(owedIds, now);
        return true;
    }

    // Clears the markers of exactly the rows this run read (and only if still owed from before the run's start): a
    // marker set while the email was being sent belongs to the next notice.
    private async Task ClearAsync(List<int> clientIds, DateTime now)
    {
        foreach (var chunk in clientIds.Chunk(1000))
        {
            var ids = chunk.ToList();
            await _db.Clients
                .Where(c => ids.Contains(c.Id) && c.EmailOptOutNoticeOwedAt != null && c.EmailOptOutNoticeOwedAt <= now)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.EmailOptOutNoticeOwedAt, (DateTime?)null));
        }
    }
}
