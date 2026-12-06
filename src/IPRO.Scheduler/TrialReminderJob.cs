using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

public class TrialReminderJob
{
    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<TrialReminderJob> _logger;

    public TrialReminderJob(IPRODbContext db, IEmailService email, IConfiguration configuration, ILogger<TrialReminderJob> logger)
    {
        _db = db;
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    // 683 (S01-09): how many days after the grace ended the last notice may still go (a missed daily run or two),
    // and the count stored once it has gone.
    public const int NoticeCatchUpDays = 7;
    public const int AllNoticesSent = 1000;

    public async Task RunAsync()
    {
        // 683 (audit 2026-11-26, S01-18): the stages are judged against this moment, not the UTC date (see below).
        var now = DateTime.UtcNow;

        // 683 (audit 2026-11-26, S01-10): read without tracking. The count is now written by one conditional
        // statement per adviser (below), never by a save of these rows.
        var trialAgents = await _db.AgentUsers.AsNoTracking()
            .Where(a => a.IsActive && a.TrialEndsAt != null)
            .ToListAsync();
        if (trialAgents.Count == 0) return;

        var agentIds = trialAgents.Select(a => a.Id).ToList();
        // 641 (the fresh sweep, 2026-11-20): an adviser who EVER subscribed is past the trial, not only one whose
        // subscription is active today. TrialEndsAt is never cleared, so an adviser who subscribed during the trial
        // and cancelled later (still paid through) was told "Your IPRO portal access is now limited".
        // 683 (audit 2026-11-26, B01-18): a cancelled row counts only if it was ever a subscription (paid through a date,
        // or with a paid invoice). A checkout the adviser abandoned at PayPal, or one PayPal never started, is closed as
        // Cancelled too, and it ended the trial notices of an adviser who never subscribed.
        var subscribedAgentIds = (await _db.Billings
            .Where(b => agentIds.Contains(b.AgentUserId)
                        && (b.Status == BillingStatus.Active || b.Status == BillingStatus.Cancelled || b.Status == BillingStatus.Expired)
                        && (b.Status == BillingStatus.Active || b.PaidThroughAt != null || _db.Invoices.Any(i => i.BillingId == b.Id && i.IsPaid)))
            .Select(b => b.AgentUserId)
            .ToListAsync())
            .ToHashSet();

        var settings = await _db.TrialSettings.FirstOrDefaultAsync(s => s.Id == 1);
        var graceDays = settings?.GracePeriodDays ?? 1;

        var packagesById = (await _db.BillingRules.ToListAsync()).ToDictionary(p => p.Id);

        foreach (var agent in trialAgents)
        {
            if (subscribedAgentIds.Contains(agent.Id)) continue;

            try
            {
                // 683 (audit 2026-11-26, S01-18): the stages compared the UTC DATE of the trial's end with today's, while
                // access is shut at the exact time (PackageEntitlementService.IsAccessGatedAsync). A trial ending at 8 p.m.
                // was told "Your trial has ended" at midnight, 20 hours early, and "access is now limited" a day before
                // it was. Each stage is now due only once its moment has passed: the days left are counted up (20 hours
                // left is "1 day"), and the trial and the grace end at their exact times.
                var trialEndsAt = agent.TrialEndsAt!.Value;
                var graceEndsAt = trialEndsAt.AddDays(graceDays);
                var daysRemaining = (int)Math.Ceiling((trialEndsAt - now).TotalDays);

                // One shared, monotonically-increasing "stage" counter covers all three kinds of
                // notification (pre-expiry reminders, trial-ended, grace-ended) using the same
                // catch-up-safe comparison already used for the reminders alone: if a run is missed
                // and multiple stages become due at once, exactly one email fires -- reflecting the
                // most current state -- rather than none (a bare "==" check would silently skip it
                // forever) or a replay of every missed intermediate stage.
                var offsets = ParseOffsets(packagesById.TryGetValue(agent.PackageId, out var package) ? package.TrialReminderDayOffsets : null);
                var reminderDue = offsets.Count(o => daysRemaining <= o);
                var trialEndedDue = now >= trialEndsAt ? 1 : 0;
                var graceEndedDue = now >= graceEndsAt ? 1 : 0;
                var dueCount = reminderDue + trialEndedDue + graceEndedDue;

                // 683 (S01-09): the last notice ("access is now limited") is owed once, soon after the grace ends.
                // The stage count rises with the NUMBER of reminder days on the package, so adding a reminder day
                // in SuperAdmin (7,3,1 becomes 14,7,3,1) made one more stage "due" for every adviser whose trial
                // had lapsed, however long ago, and each was told again that their access is now limited. Later
                // than NoticeCatchUpDays after the grace ended nothing more is said: the count is brought up to
                // date without an email.
                if (graceEndedDue == 1 && (now - graceEndsAt).Days > NoticeCatchUpDays)
                {
                    if (dueCount > agent.TrialRemindersSentCount)
                    {
                        await MoveCountAsync(agent.Id, agent.TrialRemindersSentCount, dueCount);
                    }
                    continue;
                }

                if (dueCount > agent.TrialRemindersSentCount)
                {
                    // 683 (audit 2026-11-26, S01-10): the count is moved BEFORE the notice goes, by one statement
                    // that only succeeds while the count is still the one this run read. It was saved after the
                    // send, so a second copy of this job running beside the first (Hangfire hands a job that has
                    // run for a long time to another worker; "Trigger now" starts one beside the daily run) sent
                    // every adviser the same notice again. The run that moves the count sends; the other finds
                    // it moved and goes on to the next adviser.
                    // 683 (S01-09): after the last notice there is no later stage, whatever the package's reminder
                    // days become inside the catch-up days.
                    var previousCount = agent.TrialRemindersSentCount;
                    var newCount = graceEndedDue == 1 ? AllNoticesSent : dueCount;
                    if (!await MoveCountAsync(agent.Id, previousCount, newCount)) continue;

                    bool sent;
                    try
                    {
                        sent = graceEndedDue == 1 ? await SendGraceEndedEmailAsync(agent)
                            : trialEndedDue == 1 ? await SendTrialEndedEmailAsync(agent, graceDays)
                            : await SendReminderEmailAsync(agent, daysRemaining);
                    }
                    catch
                    {
                        // The send threw before it answered: the count goes back, as for a notice that was not sent.
                        await MoveCountAsync(agent.Id, newCount, previousCount);
                        throw;
                    }
                    // 641: the counter moves only when the notice went out; a deferred or refused send used to
                    // lose that notice for good. Tomorrow's run tries again. (683, S01-10: the count taken above
                    // is put back.)
                    if (!sent)
                    {
                        await MoveCountAsync(agent.Id, newCount, previousCount);
                        _logger.LogWarning("Trial notice for agent {AgentId} was not sent; it will be tried again on the next run.", agent.Id);
                        continue;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Trial reminder processing failed for agent {AgentId}", agent.Id);
            }
        }
    }

    // 683 (audit 2026-11-26, S01-10): moves one adviser's notice count from the value this run holds to another,
    // and says whether it did. One UPDATE with the old value in its WHERE: of two runs, the database lets one through.
    private async Task<bool> MoveCountAsync(int agentId, int heldCount, int newCount) =>
        await _db.AgentUsers
            .Where(a => a.Id == agentId && a.TrialRemindersSentCount == heldCount)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.TrialRemindersSentCount, newCount)) == 1;

    private static List<int> ParseOffsets(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new List<int>();
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var n) ? n : (int?)null)
            .Where(n => n.HasValue && n.Value > 0)
            .Select(n => n!.Value)
            .Distinct()
            .OrderByDescending(n => n)
            .ToList();
    }

    private async Task<bool> SendReminderEmailAsync(AgentUser agent, int daysRemaining)
    {
        var url = BuildBillingUrl();
        var dayWord = daysRemaining == 1 ? "day" : "days";
        var html = $"""
            <div style="font-family:Arial,sans-serif;max-width:640px;margin:auto;color:#17223a">
              <div style="padding:22px;background:#1457d9;color:white"><h1 style="margin:0;font-size:24px">IPRO Advisers</h1></div>
              <div style="padding:24px;border:1px solid #dce4ef;border-top:0">
                <p>Your free trial ends in <strong>{daysRemaining} {dayWord}</strong>.</p>
                <p>Subscribe any time before then to keep uninterrupted access to your portal.</p>
                <p><a href="{url}" style="display:inline-block;padding:11px 18px;background:#1457d9;color:white;text-decoration:none;border-radius:6px">Subscribe Now</a></p>
              </div>
            </div>
            """;
        return (await _email.SendDetailedAsync(agent.Email, $"{agent.FirstName} {agent.LastName}".Trim(),
            $"Your IPRO trial ends in {daysRemaining} {dayWord}", html)).Success;
    }

    private async Task<bool> SendTrialEndedEmailAsync(AgentUser agent, int graceDays)
    {
        var url = BuildBillingUrl();
        var graceWord = graceDays == 1 ? "day" : "days";
        var html = $"""
            <div style="font-family:Arial,sans-serif;max-width:640px;margin:auto;color:#17223a">
              <div style="padding:22px;background:#1457d9;color:white"><h1 style="margin:0;font-size:24px">IPRO Advisers</h1></div>
              <div style="padding:24px;border:1px solid #dce4ef;border-top:0">
                <p>Your free trial has ended. You have <strong>{graceDays} {graceWord}</strong> to subscribe before your portal access is limited to Billing &amp; Subscription.</p>
                <p><a href="{url}" style="display:inline-block;padding:11px 18px;background:#1457d9;color:white;text-decoration:none;border-radius:6px">Subscribe Now</a></p>
              </div>
            </div>
            """;
        return (await _email.SendDetailedAsync(agent.Email, $"{agent.FirstName} {agent.LastName}".Trim(),
            "Your IPRO trial has ended", html)).Success;
    }

    private async Task<bool> SendGraceEndedEmailAsync(AgentUser agent)
    {
        var url = BuildBillingUrl();
        var html = $"""
            <div style="font-family:Arial,sans-serif;max-width:640px;margin:auto;color:#17223a">
              <div style="padding:22px;background:#c9182b;color:white"><h1 style="margin:0;font-size:24px">IPRO Advisers</h1></div>
              <div style="padding:24px;border:1px solid #dce4ef;border-top:0">
                <p>Your portal access is now limited until you subscribe. Everything else is paused, but your data is safe and waiting.</p>
                <p><a href="{url}" style="display:inline-block;padding:11px 18px;background:#1457d9;color:white;text-decoration:none;border-radius:6px">Subscribe Now</a></p>
              </div>
            </div>
            """;
        return (await _email.SendDetailedAsync(agent.Email, $"{agent.FirstName} {agent.LastName}".Trim(),
            "Your IPRO portal access is now limited", html)).Success;
    }

    private string BuildBillingUrl()
    {
        // 492 (audit SO-MIN-7): one base-URL helper for the whole platform, no private copy here.
        var baseUrl = IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(_configuration);
        return $"{baseUrl.TrimEnd('/')}/Billing";
    }
}
