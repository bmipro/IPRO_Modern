using IPRO.DataAccess;
using IPRO.Email;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W12-15; TODO 735 (2)): the sign-in lock email and the two-step lock email, queued by
// SignInLockNotices.Queue and QueueCodeLock as one-off Hangfire jobs (as TwoStepNoticeJob is for the two-step notices), so
// a restart before they are sent does not lose them. Not a recurring job. Each send reads the lock afresh (a lock already
// over sends nothing) and takes one of the same 20-an-hour slots of the instance that runs it. A failure to reach the
// database or the email provider is thrown, so Hangfire tries the job again; a send the provider refused is logged.
public sealed class SignInLockNoticeJob
{
    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SignInLockNoticeJob> _logger;
    private readonly ISignInLockNotices? _notices;
    private readonly Hangfire.IBackgroundJobClient? _jobs;

    public SignInLockNoticeJob(IPRODbContext db, IEmailService email, IConfiguration configuration, ILogger<SignInLockNoticeJob> logger,
        ISignInLockNotices? notices = null, Hangfire.IBackgroundJobClient? jobs = null)
    {
        _db = db;
        _email = email;
        _configuration = configuration;
        _logger = logger;
        _notices = notices;
        _jobs = jobs;
    }

    // The password lock's email (SignInLockNotices.SendAsync).
    public async Task RunAsync(SignInAccountKind kind, int id)
    {
        var notices = _notices as SignInLockNotices;
        Func<bool>? hourlySlot = notices == null ? null : notices.TryTakeHourlySlot;
        await SignInLockNotices.SendAsync(_db, _email, _configuration, _logger, new SignInAccount(kind, id), DateTime.UtcNow, hourlySlot);
    }

    // The two-step lock's email (SignInLockNotices.SendCodeLockAsync; a held letter that cannot go is retried by
    // HeldCodeLockRetryJob, as before).
    public async Task RunCodeLockAsync(int agentUserId, int teamMemberId)
    {
        var notices = _notices as SignInLockNotices;
        Func<bool>? hourlySlot = notices == null ? null : notices.TryTakeCodeLockHourlySlot;
        await SignInLockNotices.SendCodeLockAsync(_db, _email, _configuration, _logger, new TwoStepAccount(agentUserId, teamMemberId),
            DateTime.UtcNow, hourlySlot, _jobs);
    }
}
