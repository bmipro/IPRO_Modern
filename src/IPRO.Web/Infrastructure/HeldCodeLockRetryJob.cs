using IPRO.DataAccess;
using IPRO.Email;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W12-09): the one-off retry of the "held until support unlocks" two-step letter. It is
// queued by SignInLockNotices.SendCodeLockAsync (Hangfire's Schedule, as TemplateRetiredNoticeJob queues its next
// pass) when that letter could not go; it is not a recurring job. It sends only while the hold is still on, and
// takes one of the same 20-an-hour slots as the first try.
public sealed class HeldCodeLockRetryJob
{
    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<HeldCodeLockRetryJob> _logger;
    private readonly ISignInLockNotices? _notices;
    private readonly Hangfire.IBackgroundJobClient? _jobs;

    public HeldCodeLockRetryJob(IPRODbContext db, IEmailService email, IConfiguration configuration, ILogger<HeldCodeLockRetryJob> logger,
        ISignInLockNotices? notices = null, Hangfire.IBackgroundJobClient? jobs = null)
    {
        _db = db;
        _email = email;
        _configuration = configuration;
        _logger = logger;
        _notices = notices;
        _jobs = jobs;
    }

    public async Task RunAsync(int agentUserId, int teamMemberId, int pass)
    {
        var notices = _notices as SignInLockNotices;
        Func<bool>? hourlySlot = notices == null ? null : notices.TryTakeCodeLockHourlySlot;
        await SignInLockNotices.SendCodeLockAsync(_db, _email, _configuration, _logger, new TwoStepAccount(agentUserId, teamMemberId),
            DateTime.UtcNow, hourlySlot, _jobs, pass);
    }
}
