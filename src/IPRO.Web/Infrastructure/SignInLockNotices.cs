using System.Net;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 583 (2026-10-16): what the person sees when a sign-in is locked, and the one email the lock sends.
//
// On screen: one sentence per sign-in page, the same for every account on it and for a name that is
// no account at all (the lock must not tell a stranger which names exist).
public static class SignInMessages
{
    public const string PortalLocked =
        "Sign-in with this name is locked for 15 minutes after 5 wrong passwords in a row. To get in sooner, " +
        "reset your password with \"Forgot password?\" below. A team member asks the account owner to reset theirs.";

    public const string ClientPortalLocked =
        "Sign-in with this email is locked for 15 minutes after 5 wrong passwords in a row. If you have " +
        "forgotten your password, ask your advisor to send you a new invitation.";

    // Change Password checks the current password like a sign-in does, and counts the same way.
    public const string ChangePasswordLocked =
        "Your sign-in is locked for 15 minutes after 5 wrong passwords in a row, so your password cannot be " +
        "changed now. Try again after 15 minutes.";
}

public interface ISignInLockNotices
{
    // Sends the lock email after the sign-in has answered: the answer must not wait for it, or the
    // time it took would say the name was an account.
    void Queue(SignInAccount account);

    // 593: the email when wrong two-step codes lock the second step -- in other words: the password was
    // right. Its own once-a-day and its own 20 an hour (the review of 593: a password lock that day, or other
    // accounts' locks that hour, must not keep this one from going).
    void QueueCodeLock(TwoStepAccount account);
}

public sealed class SignInLockNotices : ISignInLockNotices
{
    // Lock emails share the provider's sending limits (EmailSendGate: 100 an hour on the current
    // service) with password resets, invoices and portal invitations. Someone locking many accounts at
    // once must not use them up: past this many in an hour, a lock is logged but not emailed.
    public const int MaxPerHour = 20;

    private readonly IServiceScopeFactory _scopes;
    private readonly Func<DateTime> _now;
    private readonly Queue<DateTime> _sentLastHour = new();
    private readonly Queue<DateTime> _codeLocksSentLastHour = new();

    public SignInLockNotices(IServiceScopeFactory scopes, Func<DateTime>? now = null)
    {
        _scopes = scopes;
        _now = now ?? (() => DateTime.UtcNow);
    }

    // One of this hour's MaxPerHour, or false when they are used up.
    public bool TryTakeHourlySlot() => TakeSlot(_sentLastHour);

    // 593: the two-step lock emails' own MaxPerHour.
    public bool TryTakeCodeLockHourlySlot() => TakeSlot(_codeLocksSentLastHour);

    private bool TakeSlot(Queue<DateTime> sent)
    {
        var now = _now();
        lock (sent)
        {
            while (sent.Count > 0 && sent.Peek() <= now.AddHours(-1)) sent.Dequeue();
            if (sent.Count >= MaxPerHour) return false;
            sent.Enqueue(now);
            return true;
        }
    }

    // 683 (audit 2026-11-26, W12-15; TODO 735 (2)): the email was sent from a task nobody waited for, so a deploy, a recycle
    // or a crash before it finished dropped it with no retry. It is now a Hangfire job (SignInLockNoticeJob), stored before
    // the answer, as TwoStepNotices.Queue does; the answer still does not wait for the send. Where no job can be stored (no
    // job client, an instance with no job server, or the store failed) it is sent in the background as before.
    public void Queue(SignInAccount account)
    {
        var kind = account.Kind;
        var id = account.Id;
        if (TryEnqueue(jobs => Hangfire.BackgroundJobClientExtensions.Enqueue<SignInLockNoticeJob>(jobs, job => job.RunAsync(kind, id)))) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var services = scope.ServiceProvider;
                var logger = services.GetRequiredService<ILogger<SignInLockNotices>>();
                try
                {
                    await SendAsync(services.GetRequiredService<IPRODbContext>(), services.GetRequiredService<IEmailService>(),
                        services.GetRequiredService<IConfiguration>(), logger, account, DateTime.UtcNow, TryTakeHourlySlot);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "The sign-in lock email for {Kind} {Id} failed", account.Kind, account.Id);
                }
            }
            catch
            {
                // As AccountController.QueuePasswordResetEmail: the scope or the logger itself could not be
                // had, so there is nothing to log with.
            }
        });
    }

    public void QueueCodeLock(TwoStepAccount account)
    {
        // 683 (W12-15; TODO 735 (2)): a job, as Queue above.
        var agentUserId = account.AgentUserId;
        var teamMemberId = account.TeamMemberId;
        if (TryEnqueue(jobs => Hangfire.BackgroundJobClientExtensions.Enqueue<SignInLockNoticeJob>(jobs, job => job.RunCodeLockAsync(agentUserId, teamMemberId)))) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var services = scope.ServiceProvider;
                var logger = services.GetRequiredService<ILogger<SignInLockNotices>>();
                try
                {
                    await SendCodeLockAsync(services.GetRequiredService<IPRODbContext>(), services.GetRequiredService<IEmailService>(),
                        services.GetRequiredService<IConfiguration>(), logger, account, DateTime.UtcNow, TryTakeCodeLockHourlySlot,
                        services.GetService<Hangfire.IBackgroundJobClient>());
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "The two-step lock email for {Account} failed", TwoStepNotices.Describe(account));
                }
            }
            catch
            {
                // As Queue above.
            }
        });
    }

    // 683 (audit 2026-11-26, W12-15; TODO 735 (2)): true when the email is stored as a job. As TwoStepNotices.TryEnqueue: an
    // instance with Jobs:RecurringDisabled runs no job server, so a job stored there may wait for another instance or for
    // nobody; it sends in the background instead.
    private bool TryEnqueue(Action<Hangfire.IBackgroundJobClient> enqueue)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var services = scope.ServiceProvider;
            if (services.GetService<IConfiguration>()?.GetValue<bool>("Jobs:RecurringDisabled") == true) return false;
            var jobs = services.GetService<Hangfire.IBackgroundJobClient>();
            if (jobs == null) return false;
            enqueue(jobs);
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                scope.ServiceProvider.GetService<ILogger<SignInLockNotices>>()?
                    .LogWarning(ex, "A sign-in lock email could not be stored as a job; it is sent in the background");
            }
            catch
            {
                // Nothing to log with; the background send still goes.
            }
            return false;
        }
    }

    // 683 (audit 2026-11-26, W12-09): a held letter that could not go (the provider failed, or this hour's slots
    // were used up) is tried again this long later by a one-off job (HeldCodeLockRetryJob), at most this many times
    // (six hours in all). A hold happens once, so nothing else would ever send it.
    public static readonly TimeSpan HeldRetryAfter = TimeSpan.FromMinutes(15);
    public const int HeldRetryMostPasses = 24;

    // 593: the two-step lock's email: one a day per person and 20 an hour, as the password lock's (SendAsync
    // below), but counted apart from it.
    // `jobs`, `pass`: where a held letter's retry is queued, and which retry this is (0 = the first try).
    public static async Task<EmailSendResult?> SendCodeLockAsync(IPRODbContext db, IEmailService email, IConfiguration configuration,
        ILogger logger, TwoStepAccount account, DateTime now, Func<bool>? hourlySlot = null,
        Hangfire.IBackgroundJobClient? jobs = null, int pass = 0)
    {
        var row = await TwoStepStore.FindAsync(db, account);
        if (!TwoStepStore.IsCodeLocked(row, DateTime.UtcNow)) return null;
        var held = TwoStepStore.IsCodeHeld(row);
        LockEmail? message;
        if (account.IsTeamMember)
        {
            var member = await db.TeamMembers.AsNoTracking().Include(t => t.AgentUser)
                .FirstOrDefaultAsync(t => t.Id == account.TeamMemberId && t.AgentUserId == account.AgentUserId);
            message = member == null || string.IsNullOrWhiteSpace(member.Email) ? null : ForTeamMemberCodes(member, member.AgentUser, held);
        }
        else
        {
            var agent = await db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == account.AgentUserId);
            message = agent == null || string.IsNullOrWhiteSpace(agent.Email) ? null : ForAdviserCodes(agent, PortalUrlHelper.GetAgentPortalBaseUrl(configuration), held);
        }
        if (message == null) return null;

        // The held email ("call iPro support") goes even when a 15-minute lock's used the day's one: a hold
        // happens once (no code is tried after it), and it is the email that says what to do.
        if (!held && !await TwoStepStore.ClaimCodeLockNoticeAsync(db, account, now)) return null;
        if (hourlySlot != null && !hourlySlot())
        {
            await TwoStepStore.ReleaseCodeLockNoticeAsync(db, account, now);
            logger.LogWarning("Two-step lock email to {Account} not sent: {Max} lock emails went out in the last hour (many sign-ins locked at once is someone guessing)",
                TwoStepNotices.Describe(account), MaxPerHour);
            if (held) RetryHeldLater(jobs, logger, account, pass);
            return null;
        }
        EmailSendResult result;
        try
        {
            result = await email.SendDetailedAsync(message.To, message.ToName, message.Subject, message.Html);
        }
        catch
        {
            // Review fix (batch 23): as SendAsync below: the provider could not be reached, so the day's one email is
            // given back before the job fails, and Hangfire's retry can still send it while the lock lasts.
            await TwoStepStore.ReleaseCodeLockNoticeAsync(db, account, now);
            throw;
        }
        if (result.Success)
        {
            logger.LogInformation("Two-step lock email sent to {Account}", TwoStepNotices.Describe(account));
        }
        else
        {
            await TwoStepStore.ReleaseCodeLockNoticeAsync(db, account, now);
            // TODO 748 (X04-03): the log gets the provider's own answer, not the sentence an adviser reads.
            logger.LogWarning("Two-step lock email to {Account} was not sent: {Message}", TwoStepNotices.Describe(account), result.DetailOrMessage);
            // A permanent refusal (a bad address) is not tried again: repeated sends to it harm the sending account.
            if (held && result.IsTransient) RetryHeldLater(jobs, logger, account, pass);
        }
        return result;
    }

    // 683 (audit 2026-11-26, W12-09): the held letter is the one that says someone knows the password; one that
    // could not go is queued again instead of being dropped. The retry reads the hold afresh: once support has
    // unlocked the account it sends nothing.
    private static void RetryHeldLater(Hangfire.IBackgroundJobClient? jobs, ILogger logger, TwoStepAccount account, int pass)
    {
        if (jobs == null) return;
        if (pass >= HeldRetryMostPasses)
        {
            logger.LogError("The held two-step lock email to {Account} was still not sent after {Passes} tries; it is not tried again",
                TwoStepNotices.Describe(account), pass + 1);
            return;
        }
        var agentUserId = account.AgentUserId;
        var teamMemberId = account.TeamMemberId;
        var next = pass + 1;
        Hangfire.BackgroundJobClientExtensions.Schedule<HeldCodeLockRetryJob>(jobs, job => job.RunAsync(agentUserId, teamMemberId, next), HeldRetryAfter);
        logger.LogWarning("The held two-step lock email to {Account} is tried again in {Minutes} minutes (try {Pass})",
            TwoStepNotices.Describe(account), (int)HeldRetryAfter.TotalMinutes, next + 1);
    }

    // The code lock tells the person what the password lock cannot: their password was typed correctly.
    // `held`: 20 wrong codes since the last right one -- locked until iPro support unlocks it.
    public static LockEmail ForAdviserCodes(AgentUser agent, string portalBaseUrl, bool held = false)
    {
        var resetUrl = $"{portalBaseUrl.TrimEnd('/')}/Account/ForgotPassword";
        var name = $"{agent.FirstName} {agent.LastName}".Trim();
        var html = Letter(agent.FirstName, held
            ? new[]
            {
                $"Someone typed your iPro password correctly, then 20 wrong two-step sign-in codes, so sign-in to your account is locked until iPro support unlocks it. Without your code, your password alone doesn't get anyone in.",
                "Someone knows your password: reset it now, and choose one you don't use anywhere else.",
                $"Then call iPro support at {TwoStepLetters.SupportPhone} to unlock your sign-in."
            }
            : new[]
            {
                "Someone typed your iPro password correctly, then a wrong two-step sign-in code 5 times in a row, so we locked sign-in to your account for 15 minutes. Without your code, your password alone doesn't get anyone in.",
                "If it was you, you can try again after 15 minutes.",
                "If it wasn't you, someone knows your password: reset it now, and choose one you don't use anywhere else."
            },
            "Reset my password", resetUrl, held ? HeldFooter : null);
        // 683 (audit 2026-11-26, W12-09): the held letter has its own subject; "locked for 15 minutes" read as routine.
        return new LockEmail(agent.Email.Trim(), name.Length == 0 ? agent.Email.Trim() : name, held ? HeldSubject : Subject, html);
    }

    public static LockEmail ForTeamMemberCodes(TeamMember member, AgentUser? owner, bool held = false)
    {
        var ownerName = owner == null ? "the account owner" : WebUtility.HtmlEncode($"{owner.FirstName} {owner.LastName}".Trim());
        if (ownerName.Length == 0) ownerName = "the account owner";
        var business = WebUtility.HtmlEncode(AdviserSender.BusinessName(owner));
        var account = business.Length == 0 ? "the iPro account" : $"{business}'s iPro account";
        var html = Letter(member.FullName, new[]
            {
                held
                    ? $"Someone typed your password for your sign-in ({WebUtility.HtmlEncode(member.Email)}) to {account} correctly, then 20 wrong two-step sign-in codes, so it is locked until it is reset. Without your code, your password alone doesn't get anyone in."
                    : $"Someone typed your password for your sign-in ({WebUtility.HtmlEncode(member.Email)}) to {account} correctly, then a wrong two-step sign-in code 5 times in a row, so we locked it for 15 minutes. Without your code, your password alone doesn't get anyone in.",
                held ? $"Ask {ownerName} to reset your password and your two-step sign-in on the My Team page." : "If it was you, you can try again after 15 minutes.",
                $"If it wasn't you, someone knows your password: ask {ownerName} to reset it on the My Team page right away."
            },
            null, null, held ? HeldFooter : null);
        return new LockEmail(member.Email.Trim(), string.IsNullOrWhiteSpace(member.FullName) ? member.Email.Trim() : member.FullName.Trim(), held ? HeldSubject : Subject, html);
    }

    // One email when a sign-in locks, and no more than one a day however often it locks again
    // (SignInLockout.ClaimNoticeAsync). Null = nothing sent: one already went out today, the lock is
    // already over (the right password sent at the same moment ended it, or a new password did), or
    // there is no address to send to. A send that fails gives the day back, so the next lock tries again.
    // `hourlySlot`: one of MaxPerHour (the background sender passes TryTakeHourlySlot).
    public static async Task<EmailSendResult?> SendAsync(IPRODbContext db, IEmailService email, IConfiguration configuration,
        ILogger logger, SignInAccount account, DateTime now, Func<bool>? hourlySlot = null)
    {
        var message = await ComposeAsync(db, configuration, account);
        if (message == null) return null;
        if (!await SignInLockout.ClaimNoticeAsync(db, account, now)) return null;
        if (hourlySlot != null && !hourlySlot())
        {
            await SignInLockout.ReleaseNoticeAsync(db, account, now);
            logger.LogWarning("Sign-in lock email to {Kind} {Id} not sent: {Max} lock emails went out in the last hour (many sign-ins locked at once is someone guessing)",
                account.Kind, account.Id, MaxPerHour);
            return null;
        }

        EmailSendResult result;
        try
        {
            result = await email.SendDetailedAsync(message.To, message.ToName, message.Subject, message.Html,
                customArgs: message.Tags, replyToEmail: message.ReplyTo, replyToName: message.ReplyToName);
        }
        catch
        {
            // 683 (W12-15; TODO 735 (2)): the provider could not be reached. The day's one email is given back, so the job,
            // tried again by Hangfire, can still send it while the lock lasts.
            await SignInLockout.ReleaseNoticeAsync(db, account, now);
            throw;
        }
        if (result.Success)
        {
            logger.LogInformation("Sign-in lock email sent to {Kind} {Id}", account.Kind, account.Id);
        }
        else
        {
            await SignInLockout.ReleaseNoticeAsync(db, account, now);
            // TODO 748 (X04-03): the log gets the provider's own answer, not the sentence an adviser reads.
            logger.LogWarning("Sign-in lock email to {Kind} {Id} was not sent: {Message}", account.Kind, account.Id, result.DetailOrMessage);
        }
        return result;
    }

    public sealed record LockEmail(string To, string ToName, string Subject, string Html,
        Dictionary<string, string>? Tags = null, string? ReplyTo = null, string? ReplyToName = null);

    public static async Task<LockEmail?> ComposeAsync(IPRODbContext db, IConfiguration configuration, SignInAccount account)
    {
        switch (account.Kind)
        {
            case SignInAccountKind.Adviser:
            {
                var agent = await db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == account.Id);
                if (agent == null || string.IsNullOrWhiteSpace(agent.Email) || !StillLocked(agent.SignInLockedUntil)) return null;
                return ForAdviser(agent, PortalUrlHelper.GetAgentPortalBaseUrl(configuration));
            }
            case SignInAccountKind.TeamMember:
            {
                var member = await db.TeamMembers.AsNoTracking().Include(t => t.AgentUser).FirstOrDefaultAsync(t => t.Id == account.Id);
                if (member == null || string.IsNullOrWhiteSpace(member.Email) || !StillLocked(member.SignInLockedUntil)) return null;
                return ForTeamMember(member, member.AgentUser);
            }
            case SignInAccountKind.Client:
            {
                var client = await db.Clients.AsNoTracking().Include(c => c.AgentUser).FirstOrDefaultAsync(c => c.Id == account.Id);
                if (client == null || string.IsNullOrWhiteSpace(client.Email) || !StillLocked(client.SignInLockedUntil)) return null;
                return ForClient(client, client.AgentUser);
            }
            default:
                return null;   // an admin account has no email address
        }
    }

    private static bool StillLocked(DateTime? lockedUntil) => SignInLockout.IsLocked(lockedUntil, DateTime.UtcNow);

    public const string Subject = "Your iPro sign-in was locked for 15 minutes";
    private const string OncePerDay = "You get this email at most once a day, however many times sign-in is locked.";

    // 683 (audit 2026-11-26, W12-09): the letter when 20 wrong two-step codes hold the sign-in. It is sent once and
    // is not the routine 15-minute lock; the once-a-day footer and the 15-minute subject made it read as one.
    public const string HeldSubject = "Your iPro sign-in is locked: someone knows your password";
    public const string HeldFooter = "This is not the routine 15-minute lock: your sign-in stays locked until it is unlocked for you. We send this email once.";

    public static LockEmail ForAdviser(AgentUser agent, string portalBaseUrl)
    {
        var resetUrl = $"{portalBaseUrl.TrimEnd('/')}/Account/ForgotPassword";
        var name = $"{agent.FirstName} {agent.LastName}".Trim();
        var html = Letter(agent.FirstName, new[]
            {
                "Someone typed the wrong password for your iPro account 5 times in a row, so we locked sign-in to your account for 15 minutes. Wrong passwords don't get anyone in.",
                "If it was you, you can sign in again after 15 minutes, or reset your password now to sign in straight away.",
                "If it wasn't you, reset your password to be safe, and choose one you don't use anywhere else."
            },
            "Reset my password", resetUrl);
        return new LockEmail(agent.Email.Trim(), name.Length == 0 ? agent.Email.Trim() : name, Subject, html);
    }

    public static LockEmail ForTeamMember(TeamMember member, AgentUser? owner)
    {
        var ownerName = owner == null ? "the account owner" : WebUtility.HtmlEncode($"{owner.FirstName} {owner.LastName}".Trim());
        if (ownerName.Length == 0) ownerName = "the account owner";
        var business = WebUtility.HtmlEncode(AdviserSender.BusinessName(owner));
        var account = business.Length == 0 ? "the iPro account" : $"{business}'s iPro account";
        var html = Letter(member.FullName, new[]
            {
                $"Someone typed the wrong password for your sign-in ({WebUtility.HtmlEncode(member.Email)}) to {account} 5 times in a row, so we locked it for 15 minutes. Wrong passwords don't get anyone in.",
                $"If it was you, you can sign in again after 15 minutes. If you have forgotten your password, ask {ownerName} to reset it on the My Team page; that unlocks it straight away.",
                $"If it wasn't you, ask {ownerName} to reset your password to be safe."
            },
            null, null);
        return new LockEmail(member.Email.Trim(), string.IsNullOrWhiteSpace(member.FullName) ? member.Email.Trim() : member.FullName.Trim(), Subject, html);
    }

    // A letter from the adviser, as every email to their client is (542); replies reach the adviser.
    public static LockEmail ForClient(Client client, AgentUser? agent)
    {
        var companyName = AdviserSender.BusinessName(agent);
        var html = ClientLetter.Html(agent, client.FirstName,
            new[]
            {
                $"Someone typed the wrong password for your client portal sign-in ({WebUtility.HtmlEncode(client.Email)}) 5 times in a row, so sign-in was locked for 15 minutes. Wrong passwords don't get anyone in.",
                "If it was you, you can sign in again after 15 minutes. If you have forgotten your password, reply to this email and we will send you a new invitation to choose one.",
                "If it wasn't you, reply to this email and we will help you choose a new password."
            },
            heading: companyName.Length == 0 ? "Client Portal" : $"{companyName} Client Portal", accent: ClientLetter.Green);
        return new LockEmail(client.Email.Trim(), $"{client.FirstName} {client.LastName}".Trim(),
            AdviserSender.Subject(agent, "Your client portal sign-in was locked for 15 minutes"), html,
            AdviserSender.Tags(agent, EmailStreams.Notify), AdviserSender.ReplyToEmail(agent), AdviserSender.ReplyToName(agent));
    }

    // iPro's own mail to the people who sign in to the portal, in the house style of the reset email.
    internal static string Letter(string? firstName, IEnumerable<string> paragraphs, string? buttonLabel, string? buttonUrl, string? footer = null)
    {
        var greeting = string.IsNullOrWhiteSpace(firstName) ? "Hello," : $"Hi {WebUtility.HtmlEncode(firstName.Trim())},";
        var body = string.Concat(paragraphs.Select(p => $"<p>{p}</p>"));
        var button = buttonLabel == null || buttonUrl == null ? string.Empty
            : $"""<p><a href="{buttonUrl}" style="display:inline-block;padding:11px 18px;background:#193f82;color:white;text-decoration:none;border-radius:6px">{WebUtility.HtmlEncode(buttonLabel)}</a></p>""";
        return $"""
            <div style="font-family:Arial,sans-serif;max-width:640px;margin:auto;color:#17223a">
              <div style="padding:22px;background:#193f82;color:white"><h1 style="margin:0;font-size:24px">{PoweredBy.Label}</h1></div>
              <div style="padding:24px;border:1px solid #dce4ef;border-top:0;line-height:1.5">
                <p>{greeting}</p>
                {body}
                {button}
                <p style="color:#64748b;font-size:13px;margin-top:24px">{footer ?? OncePerDay}</p>
              </div>
            </div>
            """;
    }
}
