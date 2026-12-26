using System.Collections.Concurrent;
using System.Net;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 805 (the owner, 2026-12-26: "How would we know if our system has been compromised?"): the two emails that let the
// account's own holder notice a takeover.
//
//   NewSignIn        a right password (and, where it is on, a right two-step code) from a browser that carries no good
//                    known-browser mark for the account (KnownBrowsers): a new device, a private window, a cleared
//                    browser, or a stranger. Not sent for the account's very first sign-in, nor for the sign-in that
//                    follows choosing a password (a reset or an invitation): that browser has just proved the mailbox.
//   PasswordChanged  the password was changed: by the person on Change Password, by a reset link, or (a client) from
//                    My Information. Sent to the address on the account, so someone who changed it without the holder
//                    knowing cannot keep it quiet.
//
// Advisers and team members get iPro's own letter; a client gets a letter from their adviser, as every client email is
// (542), and replies reach the adviser. Neither letter holds a link that signs anyone in.
//
// The send never holds up the sign-in: it is stored as a one-off Hangfire job (SecurityNoticeJob), or, where no job can
// be stored, sent in the background, as SignInLockNotices does. Limits: MaxPerHour for the instance (these share the
// provider's hourly limit with resets and invoices), and one NewSignIn per account per NewSignInGap (someone signing in
// from many new browsers in a row is told once, not many times).
public enum SecurityNotice { NewSignIn, PasswordChanged }

public sealed class SecurityNoticeQueue
{
    public const int MaxPerHour = 30;
    public static readonly TimeSpan NewSignInGap = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly Func<DateTime> _now;
    private readonly Queue<DateTime> _sentLastHour = new();
    private readonly ConcurrentDictionary<SignInAccount, DateTime> _lastNewSignIn = new();

    public SecurityNoticeQueue(IServiceScopeFactory scopes, Func<DateTime>? now = null)
    {
        _scopes = scopes;
        _now = now ?? (() => DateTime.UtcNow);
    }

    // One of this hour's MaxPerHour, or false when they are used up.
    public bool TryTakeHourlySlot()
    {
        var now = _now();
        lock (_sentLastHour)
        {
            while (_sentLastHour.Count > 0 && _sentLastHour.Peek() <= now.AddHours(-1)) _sentLastHour.Dequeue();
            if (_sentLastHour.Count >= MaxPerHour) return false;
            _sentLastHour.Enqueue(now);
            return true;
        }
    }

    // True when this account was not told of a new sign-in within NewSignInGap; the turn is taken with the answer.
    public bool TryTakeNewSignInTurn(SignInAccount account)
    {
        var now = _now();
        var taken = false;
        _lastNewSignIn.AddOrUpdate(account,
            _ => { taken = true; return now; },
            (_, last) =>
            {
                if (now - last < NewSignInGap) { taken = false; return last; }
                taken = true;
                return now;
            });
        if (_lastNewSignIn.Count > 5000)
            foreach (var old in _lastNewSignIn.Where(p => now - p.Value >= NewSignInGap).Select(p => p.Key).ToList())
                _lastNewSignIn.TryRemove(old, out _);
        return taken;
    }

    // `device`: what the browser called itself, already shortened (SecurityNotices.Device); never an address.
    public void Queue(SignInAccount account, SecurityNotice notice, string? device)
    {
        if (notice == SecurityNotice.NewSignIn && !TryTakeNewSignInTurn(account)) return;
        var kind = account.Kind;
        var id = account.Id;
        var whenUtc = _now();
        if (TryEnqueue(jobs => Hangfire.BackgroundJobClientExtensions.Enqueue<SecurityNoticeJob>(jobs, job => job.RunAsync(kind, id, notice, whenUtc, device)))) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var services = scope.ServiceProvider;
                var logger = services.GetRequiredService<ILogger<SecurityNoticeQueue>>();
                try
                {
                    await SecurityNotices.SendAsync(services.GetRequiredService<IPRODbContext>(), services.GetRequiredService<IEmailService>(),
                        services.GetRequiredService<IConfiguration>(), logger, account, notice, whenUtc, device, TryTakeHourlySlot);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "The {Notice} email for {Kind} {Id} failed", notice, account.Kind, account.Id);
                }
            }
            catch
            {
                // As SignInLockNotices.Queue: the scope or the logger itself could not be had.
            }
        });
    }

    // True when the email is stored as a job. As SignInLockNotices.TryEnqueue: an instance with Jobs:RecurringDisabled
    // runs no job server, so it sends in the background instead.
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
        catch
        {
            return false;   // the background send still goes
        }
    }
}

// The one-off job SecurityNoticeQueue stores. A failure to reach the database or the provider is thrown, so Hangfire
// tries it again; a send the provider refused is logged.
public sealed class SecurityNoticeJob
{
    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SecurityNoticeJob> _logger;
    private readonly SecurityNoticeQueue? _queue;

    public SecurityNoticeJob(IPRODbContext db, IEmailService email, IConfiguration configuration, ILogger<SecurityNoticeJob> logger,
        SecurityNoticeQueue? queue = null)
    {
        _db = db;
        _email = email;
        _configuration = configuration;
        _logger = logger;
        _queue = queue;
    }

    public async Task RunAsync(SignInAccountKind kind, int id, SecurityNotice notice, DateTime whenUtc, string? device)
    {
        Func<bool>? hourlySlot = _queue == null ? null : _queue.TryTakeHourlySlot;
        await SecurityNotices.SendAsync(_db, _email, _configuration, _logger, new SignInAccount(kind, id), notice, whenUtc, device, hourlySlot);
    }
}

public static class SecurityNotices
{
    public const string NewSignInSubject = "New sign-in to your iPro account";
    public const string PasswordChangedSubject = "Your iPro password was changed";
    public const string ClientNewSignInSubject = "New sign-in to your client portal";
    public const string ClientPasswordChangedSubject = "Your client portal password was changed";
    private const string Footer = "We send this email so that you would know if someone else got into your account. It holds no link that signs anyone in.";

    // Called where a sign-in has just worked, BEFORE KnownBrowsers.Remember marks the browser: true when this browser
    // carries no good mark for the account. False where there are no request services (a controller under test).
    public static bool IsNewBrowser(HttpContext? http, SignInAccount account, string? passwordHash) =>
        http?.RequestServices?.GetService(typeof(SecurityNoticeQueue)) != null
        && KnownBrowsers.MarkId(http, account, passwordHash) == null;

    public static void NewSignIn(HttpContext? http, SignInAccount account) => Queue(http, account, SecurityNotice.NewSignIn);

    public static void PasswordChanged(HttpContext? http, SignInAccount account) => Queue(http, account, SecurityNotice.PasswordChanged);

    private static void Queue(HttpContext? http, SignInAccount account, SecurityNotice notice)
    {
        try
        {
            (http?.RequestServices?.GetService(typeof(SecurityNoticeQueue)) as SecurityNoticeQueue)?
                .Queue(account, notice, Device(http?.Request.Headers.UserAgent.ToString()));
        }
        catch
        {
            // The sign-in or the password change has already worked; a notice that could not be queued must not undo it.
        }
    }

    // "Chrome on Windows", from what the browser calls itself; null when it says nothing we know. Only these fixed
    // words ever reach the letter: nothing the browser sent is copied into it.
    public static string? Device(string? userAgent)
    {
        var ua = userAgent ?? string.Empty;
        if (ua.Length == 0) return null;
        bool Has(string s) => ua.Contains(s, StringComparison.OrdinalIgnoreCase);
        var browser = Has("Edg/") || Has("EdgA/") || Has("EdgiOS/") ? "Edge"
            : Has("OPR/") || Has("Opera") ? "Opera"
            : Has("Firefox/") || Has("FxiOS/") ? "Firefox"
            : Has("Chrome/") || Has("CriOS/") ? "Chrome"
            : Has("Safari/") ? "Safari"
            : null;
        var system = Has("iPhone") ? "an iPhone"
            : Has("iPad") ? "an iPad"
            : Has("Android") ? "an Android device"
            : Has("Windows") ? "a Windows computer"
            : Has("Mac OS X") || Has("Macintosh") ? "a Mac"
            : Has("CrOS") ? "a Chromebook"
            : Has("Linux") ? "a Linux computer"
            : null;
        if (browser == null && system == null) return null;
        if (browser == null) return system;
        return system == null ? browser : $"{browser} on {system}";
    }

    public sealed record NoticeEmail(string To, string ToName, string Subject, string Html,
        Dictionary<string, string>? Tags = null, string? ReplyTo = null, string? ReplyToName = null);

    // Null = nothing sent: no such account, no address, or this hour's slots are used up.
    public static async Task<EmailSendResult?> SendAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, ILogger logger,
        SignInAccount account, SecurityNotice notice, DateTime whenUtc, string? device, Func<bool>? hourlySlot = null)
    {
        var message = await ComposeAsync(db, configuration, account, notice, whenUtc, device);
        if (message == null) return null;
        if (hourlySlot != null && !hourlySlot())
        {
            logger.LogWarning("{Notice} email to {Kind} {Id} not sent: {Max} went out in the last hour", notice, account.Kind, account.Id, SecurityNoticeQueue.MaxPerHour);
            return null;
        }
        var result = await email.SendDetailedAsync(message.To, message.ToName, message.Subject, message.Html,
            customArgs: message.Tags, replyToEmail: message.ReplyTo, replyToName: message.ReplyToName);
        if (result.Success) logger.LogInformation("{Notice} email sent to {Kind} {Id}", notice, account.Kind, account.Id);
        else logger.LogWarning("{Notice} email to {Kind} {Id} was not sent: {Message}", notice, account.Kind, account.Id, result.DetailOrMessage);
        return result;
    }

    public static async Task<NoticeEmail?> ComposeAsync(IPRODbContext db, IConfiguration configuration, SignInAccount account,
        SecurityNotice notice, DateTime whenUtc, string? device)
    {
        switch (account.Kind)
        {
            case SignInAccountKind.Adviser:
            {
                var agent = await db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == account.Id);
                if (agent == null || string.IsNullOrWhiteSpace(agent.Email)) return null;
                return ForAdviser(agent, PortalUrlHelper.GetAgentPortalBaseUrl(configuration), notice, whenUtc, device);
            }
            case SignInAccountKind.TeamMember:
            {
                var member = await db.TeamMembers.AsNoTracking().Include(t => t.AgentUser).FirstOrDefaultAsync(t => t.Id == account.Id);
                if (member == null || string.IsNullOrWhiteSpace(member.Email)) return null;
                return ForTeamMember(member, member.AgentUser, notice, whenUtc, device);
            }
            case SignInAccountKind.Client:
            {
                var client = await db.Clients.AsNoTracking().Include(c => c.AgentUser).FirstOrDefaultAsync(c => c.Id == account.Id);
                if (client == null || string.IsNullOrWhiteSpace(client.Email)) return null;
                return ForClient(client, client.AgentUser, notice, whenUtc, device);
            }
            default:
                return null;
        }
    }

    // "on December 26, 2026 at 4:36 PM Eastern time, from Chrome on a Windows computer"
    private static string WhenAndWhere(DateTime whenUtc, string? device) =>
        "on " + TwoStepLetters.EasternTime(whenUtc) + (string.IsNullOrWhiteSpace(device) ? string.Empty : ", from " + WebUtility.HtmlEncode(device));

    public static NoticeEmail ForAdviser(AgentUser agent, string portalBaseUrl, SecurityNotice notice, DateTime whenUtc, string? device)
    {
        var resetUrl = $"{portalBaseUrl.TrimEnd('/')}/Account/ForgotPassword";
        var name = $"{agent.FirstName} {agent.LastName}".Trim();
        var paragraphs = notice == SecurityNotice.NewSignIn
            ? new[]
            {
                $"Your iPro account was signed in to {WhenAndWhere(whenUtc, device)}. We had not seen that browser sign in to your account before.",
                "If it was you, there is nothing to do. A new computer or phone, a private window, or a browser whose history was cleared all look new to us.",
                "If it wasn't you, someone knows your password: reset it now, and choose one you don't use anywhere else. A new password signs every other device out."
            }
            : new[]
            {
                $"The password of your iPro account was changed {WhenAndWhere(whenUtc, device)}.",
                "If it was you, there is nothing to do.",
                "If it wasn't you, reset your password now with the button below, and choose one you don't use anywhere else. Then check your profile and My Team for anything you did not change."
            };
        var html = SignInLockNotices.Letter(agent.FirstName, paragraphs, "Reset my password", resetUrl, Footer);
        return new NoticeEmail(agent.Email.Trim(), name.Length == 0 ? agent.Email.Trim() : name,
            notice == SecurityNotice.NewSignIn ? NewSignInSubject : PasswordChangedSubject, html);
    }

    public static NoticeEmail ForTeamMember(TeamMember member, AgentUser? owner, SecurityNotice notice, DateTime whenUtc, string? device)
    {
        var ownerName = owner == null ? "the account owner" : WebUtility.HtmlEncode($"{owner.FirstName} {owner.LastName}".Trim());
        if (ownerName.Length == 0) ownerName = "the account owner";
        var business = WebUtility.HtmlEncode(AdviserSender.BusinessName(owner).TrimEnd('.', ' '));
        var account = business.Length == 0 ? "the iPro account" : $"{business}'s iPro account";
        var paragraphs = notice == SecurityNotice.NewSignIn
            ? new[]
            {
                $"Your sign-in ({WebUtility.HtmlEncode(member.Email)}) to {account} was used {WhenAndWhere(whenUtc, device)}. We had not seen that browser sign in with it before.",
                "If it was you, there is nothing to do. A new computer or phone, a private window, or a browser whose history was cleared all look new to us.",
                $"If it wasn't you, someone knows your password: ask {ownerName} to reset it on the My Team page right away."
            }
            : new[]
            {
                $"The password of your sign-in ({WebUtility.HtmlEncode(member.Email)}) to {account} was changed {WhenAndWhere(whenUtc, device)}.",
                "If it was you, there is nothing to do.",
                $"If it wasn't you, ask {ownerName} to reset your password on the My Team page right away."
            };
        var html = SignInLockNotices.Letter(member.FullName, paragraphs, null, null, Footer);
        return new NoticeEmail(member.Email.Trim(), string.IsNullOrWhiteSpace(member.FullName) ? member.Email.Trim() : member.FullName.Trim(),
            notice == SecurityNotice.NewSignIn ? NewSignInSubject : PasswordChangedSubject, html);
    }

    // A letter from the adviser, as every email to their client is (542); replies reach the adviser.
    public static NoticeEmail ForClient(Client client, AgentUser? agent, SecurityNotice notice, DateTime whenUtc, string? device)
    {
        var companyName = AdviserSender.BusinessName(agent);
        var paragraphs = notice == SecurityNotice.NewSignIn
            ? new[]
            {
                $"Your client portal sign-in ({WebUtility.HtmlEncode(client.Email)}) was used {WhenAndWhere(whenUtc, device)}. That browser had not signed in to your portal before.",
                "If it was you, there is nothing to do. A new computer or phone, a private window, or a browser whose history was cleared all look new.",
                "If it wasn't you, reply to this email and we will help you choose a new password right away."
            }
            : new[]
            {
                $"The password of your client portal sign-in ({WebUtility.HtmlEncode(client.Email)}) was changed {WhenAndWhere(whenUtc, device)}.",
                "If it was you, there is nothing to do.",
                "If it wasn't you, reply to this email and we will help you choose a new password right away."
            };
        var html = ClientLetter.Html(agent, client.FirstName, paragraphs,
            heading: companyName.Length == 0 ? "Client Portal" : $"{companyName} Client Portal", accent: ClientLetter.Green);
        return new NoticeEmail(client.Email.Trim(), $"{client.FirstName} {client.LastName}".Trim(),
            AdviserSender.Subject(agent, notice == SecurityNotice.NewSignIn ? ClientNewSignInSubject : ClientPasswordChangedSubject), html,
            AdviserSender.Tags(agent, EmailStreams.Notify, AdviserSender.ForClient(client.Id)), AdviserSender.ReplyToEmail(agent), AdviserSender.ReplyToName(agent));
    }
}
