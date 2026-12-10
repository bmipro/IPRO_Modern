using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Email;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// X05-07 (683, the sweeps of 2026-12-10): the password-reset email, queued by AccountController.QueuePasswordResetEmail
// as a one-off Hangfire job (as TwoStepNoticeJob is for the two-step notices), so a deploy, a recycle or a crash between
// "the email is on its way" and the send does not lose it. Not a recurring job.
//
// The link's token is in the database as its SHA-256 only (D03-04, AccountLinkTokens), and a job's arguments are stored
// in the job tables and shown on the Hangfire dashboard. So the job is handed the token SEALED with the app's Data
// Protection (TokenPurpose), the way TwoStepNotices seals the previous email address: someone who can read the database
// finds nothing there that opens a Reset Password page.
//
// Every run reads the adviser's row afresh and sends only while that row still holds this token's hash and its hour has
// not run out. So a job that runs late, or again, never mails a link that a newer request, a used link, a password
// change or SuperAdmin's temporary password (X04-04) has already ended.
//
// A failure to reach the database is thrown, so Hangfire tries the job again. So is an answer from the email service
// that means "not right now" (its hourly limit, a busy or silent provider): the provider classes return those as a
// result and do not throw, and without the retry the email would be lost as it was before, only later. The retries
// stop by themselves: once the link's hour is up, or a newer link replaces it, the run above sends nothing. A send
// the provider refused for good, and a service that is not set up (staging), are logged and not tried again.
public sealed class PasswordResetEmailJob
{
    public const string TokenPurpose = "IPRO.Web.PasswordResetEmail.Token.v1";
    public const string Subject = "Reset your IPRO Advisers password";

    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PasswordResetEmailJob> _logger;
    private readonly IDataProtectionProvider _protection;

    public PasswordResetEmailJob(IPRODbContext db, IEmailService email, IConfiguration configuration, ILogger<PasswordResetEmailJob> logger,
        IDataProtectionProvider protection)
    {
        _db = db;
        _email = email;
        _configuration = configuration;
        _logger = logger;
        _protection = protection;
    }

    // `sealedToken`: the link's token sealed by AccountController (never the token itself). A seal that cannot be opened
    // (keys lost) is logged and the email dropped: there is no link to send, and the adviser can ask for another.
    public async Task RunAsync(int agentUserId, string sealedToken)
    {
        string token;
        try
        {
            token = _protection.CreateProtector(TokenPurpose).Unprotect(sealedToken);
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            _logger.LogError(ex, "Password reset email for adviser {AgentId}: the link could not be read, so no email was sent", agentUserId);
            return;
        }
        var result = await SendCoreAsync(_db, _email, _configuration, _logger, agentUserId, token, DateTime.UtcNow);
        if (result != null && ShouldTryAgain(result))
            throw new InvalidOperationException("The password reset email was not sent yet (the email service said: not right now); the job is tried again.");
    }

    // "Not right now": the hourly limit, a busy provider, or one that did not answer. Not a refusal for good, and not a
    // service that is not set up or not allowed to send (NotAvailable), which another try a minute later would not change.
    public static bool ShouldTryAgain(EmailSendResult result) =>
        !result.Success && result.IsTransient
        && (result.IsDeferred || result.Message == EmailSendText.Busy || result.Message == EmailSendText.NoAnswer);

    // The email itself, from the job or from the background send AccountController falls back to. True when it was sent.
    public static async Task<bool> SendAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, ILogger logger,
        int agentId, string token, DateTime utcNow) =>
        (await SendCoreAsync(db, email, configuration, logger, agentId, token, utcNow))?.Success == true;

    // The email service's answer, or null when nothing was handed to it (no such adviser, or not the waiting link).
    private static async Task<EmailSendResult?> SendCoreAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, ILogger logger,
        int agentId, string token, DateTime utcNow)
    {
        var agent = await db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId);
        if (agent == null || !agent.IsActive || string.IsNullOrWhiteSpace(agent.Email)) return null;
        // Only while this is still the account's waiting link (see the top of the file).
        if (!string.Equals(agent.PasswordResetToken, AccountLinkTokens.Hash(token), StringComparison.Ordinal)
            || agent.PasswordResetTokenExpiresAt == null || agent.PasswordResetTokenExpiresAt <= utcNow)
        {
            logger.LogWarning("Password reset email was not sent to adviser {AgentId}: the link it carries is no longer the account's waiting link", agentId);
            return null;
        }

        var resetUrl = $"{PortalUrlHelper.GetAgentPortalBaseUrl(configuration)}/Account/ResetPassword?token={System.Net.WebUtility.UrlEncode(token)}";
        var fullName = $"{agent.FirstName} {agent.LastName}".Trim();
        var html = $"""
            <div style="font-family:Arial,sans-serif;max-width:640px;margin:auto;color:#17223a">
              <div style="padding:22px;background:#193f82;color:white"><h1 style="margin:0;font-size:24px">IPRO Advisers</h1></div>
              <div style="padding:24px;border:1px solid #dce4ef;border-top:0">
                <p>Hi {System.Net.WebUtility.HtmlEncode(fullName)},</p>
                <p>We received a request to reset your IPRO Advisers password. This link expires in 1 hour.</p>
                <p><a href="{resetUrl}" style="display:inline-block;padding:11px 18px;background:#193f82;color:white;text-decoration:none;border-radius:6px">Reset My Password</a></p>
                <p>If you didn't request this, you can safely ignore this email.</p>
              </div>
            </div>
            """;
        // 683 (audit 2026-11-26, W01-24): the log names the adviser by id, never by email address.
        var emailSent = await email.SendDetailedAsync(agent.Email, fullName, Subject, html);
        if (!emailSent.Success)
        {
            // X04-03: a log line carries the provider's own answer; the adviser-safe sentence is for screens.
            logger.LogWarning("Password reset email was not sent to adviser {AgentId}: {Message}", agentId, emailSent.DetailOrMessage);
        }
        return emailSent;
    }
}
