using IPRO.DataAccess;
using IPRO.Email;
using Microsoft.AspNetCore.DataProtection;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W12-15): one two-step sign-in notice (turned on, turned off, reset by the account owner, a
// recovery code used, the login email changed), queued by TwoStepNotices.Queue as a one-off Hangfire job (as
// HeldCodeLockRetryJob is), so a restart before it is sent does not lose it. Not a recurring job. A failure to reach the
// database is thrown, so Hangfire tries the job again; an email the provider refused is logged, as before.
public sealed class TwoStepNoticeJob
{
    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly ILogger<TwoStepNoticeJob> _logger;
    private readonly IDataProtectionProvider _protection;

    public TwoStepNoticeJob(IPRODbContext db, IEmailService email, ILogger<TwoStepNoticeJob> logger, IDataProtectionProvider protection)
    {
        _db = db;
        _email = email;
        _logger = logger;
        _protection = protection;
    }

    // `queuedAtUtc`: when the change happened (the email-changed letter says when). For EmailChanged `detail` is the
    // previous address sealed by TwoStepNotices (not plain text in the stored job); a seal that cannot be opened (keys
    // lost) is logged and the notice dropped, since there is no address to send it to.
    public Task RunAsync(int agentUserId, int teamMemberId, TwoStepNotice notice, string? detail, DateTime queuedAtUtc)
    {
        if (notice == TwoStepNotice.EmailChanged && detail != null)
        {
            try
            {
                detail = _protection.CreateProtector(TwoStepNotices.DetailPurpose).Unprotect(detail);
            }
            catch (System.Security.Cryptography.CryptographicException ex)
            {
                _logger.LogError(ex, "Two-step sign-in notice {Notice} for adviser {AgentUserId}: the previous address could not be read", notice, agentUserId);
                return Task.CompletedTask;
            }
        }
        return TwoStepNotices.SendNoticeAsync(_db, _email, _logger, new TwoStepAccount(agentUserId, teamMemberId), notice, detail, queuedAtUtc);
    }
}
