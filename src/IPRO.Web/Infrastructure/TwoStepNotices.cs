using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 593 (2026-10-20): the emails two-step sign-in sends (wording: TwoStepLetters). A code is sent while the
// person waits (they need it, and must be told if it did not go); the notices -- turned on, turned off,
// reset by the account owner, a recovery code used -- after the answer, as the sign-in lock email is.
public interface ITwoStepNotices
{
    // The emailed code; false when it could not be sent (the page says so).
    Task<bool> SendCodeAsync(TwoStepAccount account, string code, bool forSetup);

    void Queue(TwoStepAccount account, TwoStepNotice notice, string? detail = null);
}

// EmailChanged: to the OLD address (`detail`), when the login email changes.
public enum TwoStepNotice { TurnedOn, TurnedOff, ResetByOwner, RecoveryCodeUsed, EmailChanged }

public sealed class TwoStepNotices : ITwoStepNotices
{
    private readonly IServiceScopeFactory _scopes;

    public TwoStepNotices(IServiceScopeFactory scopes) => _scopes = scopes;

    public async Task<bool> SendCodeAsync(TwoStepAccount account, string code, bool forSetup)
    {
        using var scope = _scopes.CreateScope();
        var services = scope.ServiceProvider;
        var logger = services.GetRequiredService<ILogger<TwoStepNotices>>();
        try
        {
            var person = await PersonAsync(services.GetRequiredService<IPRODbContext>(), account);
            if (person == null || string.IsNullOrWhiteSpace(person.Email)) return false;
            var letter = TwoStepLetters.Code(person, code, forSetup);
            var result = await services.GetRequiredService<IEmailService>().SendDetailedAsync(letter.To, letter.ToName, letter.Subject, letter.Html);
            if (!result.Success)
                // TODO 748 (X04-03): the log gets the provider's own answer, not the sentence an adviser reads.
                logger.LogWarning("Two-step sign-in code email to {Account} was not sent: {Message}", Describe(account), result.DetailOrMessage);
            return result.Success;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Two-step sign-in code email to {Account} failed", Describe(account));
            return false;
        }
    }

    // 683 (audit 2026-11-26, W12-15): the notice was sent from a task nobody waited for, so a deploy, a recycle or a crash
    // before it finished dropped it with no retry: the email people rely on to notice a takeover was best effort. It is now
    // a Hangfire job (TwoStepNoticeJob), stored before the answer and run by the job server, which survives a restart; the
    // answer still does not wait for the send. Where no job can be stored (no job client, or the store failed) it is sent in
    // the background as before rather than not at all. `queuedAtUtc` is when it happened, for the letter that says when.
    public void Queue(TwoStepAccount account, TwoStepNotice notice, string? detail = null)
    {
        var queuedAtUtc = DateTime.UtcNow;
        if (TryEnqueue(account, notice, detail, queuedAtUtc)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var services = scope.ServiceProvider;
                var logger = services.GetRequiredService<ILogger<TwoStepNotices>>();
                try
                {
                    await SendNoticeAsync(services.GetRequiredService<IPRODbContext>(), services.GetRequiredService<IEmailService>(), logger,
                        account, notice, detail, queuedAtUtc);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Two-step sign-in notice {Notice} to {Account} failed", notice, Describe(account));
                }
            }
            catch
            {
                // As SignInLockNotices.Queue: the scope or the logger itself could not be had.
            }
        });
    }

    // 683 (audit 2026-11-26, W12-15): sealed with Data Protection, so the job's stored arguments (kept in the job
    // tables and shown on the Hangfire dashboard) do not hold the previous email address as plain text.
    public const string DetailPurpose = "IPRO.Web.TwoStepNotice.Detail.v1";

    // True when the notice is stored as a job.
    private bool TryEnqueue(TwoStepAccount account, TwoStepNotice notice, string? detail, DateTime queuedAtUtc)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var services = scope.ServiceProvider;
            // 683 (audit 2026-11-26, W12-15): an instance with Jobs:RecurringDisabled runs no job server, so a job stored
            // there may wait for another instance or for nobody; it sends in the background as before.
            if (services.GetService<IConfiguration>()?.GetValue<bool>("Jobs:RecurringDisabled") == true) return false;
            var jobs = services.GetService<Hangfire.IBackgroundJobClient>();
            if (jobs == null) return false;
            var sealedDetail = detail;
            if (notice == TwoStepNotice.EmailChanged && detail != null)
            {
                var protection = services.GetService<IDataProtectionProvider>();
                if (protection == null) return false;
                sealedDetail = protection.CreateProtector(DetailPurpose).Protect(detail);
            }
            var agentUserId = account.AgentUserId;
            var teamMemberId = account.TeamMemberId;
            Hangfire.BackgroundJobClientExtensions.Enqueue<TwoStepNoticeJob>(jobs,
                job => job.RunAsync(agentUserId, teamMemberId, notice, sealedDetail, queuedAtUtc));
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                scope.ServiceProvider.GetService<ILogger<TwoStepNotices>>()?
                    .LogWarning(ex, "Two-step sign-in notice {Notice} to {Account} could not be stored as a job; it is sent in the background", notice, Describe(account));
            }
            catch
            {
                // Nothing to log with; the background send below still goes.
            }
            return false;
        }
    }

    // The notice itself, from the job (TwoStepNoticeJob) or the background send above.
    public static async Task SendNoticeAsync(IPRODbContext db, IEmailService email, ILogger logger,
        TwoStepAccount account, TwoStepNotice notice, string? detail, DateTime queuedAtUtc)
    {
        var person = await PersonAsync(db, account);
        if (person == null || string.IsNullOrWhiteSpace(person.Email)) return;
        if (notice == TwoStepNotice.TurnedOn && account.IsTeamMember)
        {
            // 593: the adviser hears too -- a team member's set-up needs their session and inbox only.
            var adviser = await PersonAsync(db, TwoStepAccount.Adviser(account.AgentUserId));
            if (adviser != null && !string.IsNullOrWhiteSpace(adviser.Email))
            {
                var told = TwoStepLetters.MemberTurnedOn(adviser, person.FullName, person.Email);
                await SendOneAsync(email, logger, told, "the adviser of " + Describe(account));
            }
        }
        var letter = notice switch
        {
            TwoStepNotice.TurnedOn => TwoStepLetters.TurnedOn(person, detail ?? TwoStepMethods.App),
            TwoStepNotice.TurnedOff => TwoStepLetters.TurnedOff(person),
            TwoStepNotice.ResetByOwner => TwoStepLetters.Reset(person, byOwner: true),
            TwoStepNotice.RecoveryCodeUsed => TwoStepLetters.RecoveryCodeUsed(person, int.TryParse(detail, out var left) ? left : 0),
            // Decision 35 (2026-12-06): the notice to the previous address says when the change was made.
            TwoStepNotice.EmailChanged when !string.IsNullOrWhiteSpace(detail) => TwoStepLetters.EmailChanged(person, detail, queuedAtUtc),
            _ => null
        };
        if (letter == null) return;
        await SendOneAsync(email, logger, letter, notice + " to " + Describe(account));
    }

    // 683 (audit 2026-11-26, W12-15): one letter's send. A send that throws is logged here and not thrown, so a
    // job retried for it does not send the other letter again; only a database failure above makes the job retry.
    private static async Task SendOneAsync(IEmailService email, ILogger logger, TwoStepLetters.Letter letter, string what)
    {
        try
        {
            var result = await email.SendDetailedAsync(letter.To, letter.ToName, letter.Subject, letter.Html);
            if (!result.Success)
                // TODO 748 (X04-03): the same for the notices.
                logger.LogWarning("Two-step sign-in notice {What} was not sent: {Message}", what, result.DetailOrMessage);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Two-step sign-in notice {What} failed", what);
        }
    }

    public static async Task<TwoStepLetters.Person?> PersonAsync(IPRODbContext db, TwoStepAccount account)
    {
        if (account.IsTeamMember)
        {
            var member = await db.TeamMembers.AsNoTracking().Include(t => t.AgentUser)
                .FirstOrDefaultAsync(t => t.Id == account.TeamMemberId && t.AgentUserId == account.AgentUserId);
            return member == null ? null : TwoStepLetters.ForTeamMember(member, member.AgentUser);
        }
        var agent = await db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == account.AgentUserId);
        return agent == null ? null : TwoStepLetters.ForAdviser(agent);
    }

    // For the log: never an email address, only the account.
    public static string Describe(TwoStepAccount account) =>
        account.IsTeamMember ? $"TeamMember {account.TeamMemberId}" : $"Adviser {account.AgentUserId}";
}
