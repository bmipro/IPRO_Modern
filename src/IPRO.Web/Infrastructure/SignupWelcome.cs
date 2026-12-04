using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Models;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W01-03; the owner's decision of 2026-11-29: hold it until payment or a trial code).
//
// The welcome email of a sign-up WITHOUT a trial invitation waits until the account can use the portal: its
// subscription started (paid at PayPal, or a promotion that costs nothing). Until then nothing shows the address
// is the person's own, and the email carried whatever was typed as the name: sign-up was a way to send strangers
// mail from iPro. A sign-up with a trial invitation is welcomed at once, as before: the invitation is the proof.
//
// QueueAsync writes the owed welcome at sign-up. SendIfOwedAsync is asked wherever a subscription has just
// started or its holder next arrives (the return from PayPal, a no-cost start, the Dashboard and Billing pages,
// which cover a subscription PayPal's own message started): it sends when a welcome is owed AND the account is no
// longer limited to Billing, and takes the row with one statement first, so two requests send one email.
//
// A missing table (its start-up step failed) falls back to what was done before: the welcome goes at sign-up.
public static class SignupWelcome
{
    // False when the welcome could not be queued (the table is not there): the caller sends it now.
    public static async Task<bool> QueueAsync(IPRODbContext db, int agentUserId)
    {
        try
        {
            await db.Database.ExecuteSqlRawAsync(
                "INSERT IGNORE INTO `PendingSignupWelcomes` (`AgentUserId`, `QueuedAt`) VALUES ({0}, {1})", agentUserId, DateTime.UtcNow);
            return true;
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.NoSuchTable)
        {
            return false;
        }
    }

    // For a page: the services come from the request, and nothing here may ever cost the page.
    public static async Task SendIfOwedAsync(HttpContext? http, int agentUserId)
    {
        var services = http?.RequestServices;
        if (services == null || agentUserId <= 0) return;
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(SignupWelcome).FullName!);
        try
        {
            var db = services.GetService<IPRODbContext>();
            var entitlements = services.GetService<IPackageEntitlementService>();
            var email = services.GetService<IEmailService>();
            var configuration = services.GetService<IConfiguration>();
            if (db == null || entitlements == null || email == null || configuration == null) return;
            await SendIfOwedAsync(db, entitlements, email, configuration, agentUserId, logger);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "The owed welcome email for agent {AgentId} could not be looked at; the page goes on.", agentUserId);
        }
    }

    public static async Task<bool> SendIfOwedAsync(IPRODbContext db, IPackageEntitlementService entitlements, IEmailService email,
        IConfiguration configuration, int agentUserId, ILogger? logger)
    {
        try
        {
            if (!await db.PendingSignupWelcomes.AsNoTracking().AnyAsync(w => w.AgentUserId == agentUserId)) return false;
            if (await entitlements.IsAccessGatedAsync(agentUserId)) return false;   // not started yet: still owed
            if (await db.PendingSignupWelcomes.Where(w => w.AgentUserId == agentUserId).ExecuteDeleteAsync() != 1) return false;
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.NoSuchTable)
        {
            return false;
        }

        var agent = await db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentUserId);
        if (agent == null) return false;
        var sent = await SendAsync(db, email, configuration, agent, await OwnWebsitePreference.IsChosenAsync(db, agentUserId));
        if (!sent) logger?.LogWarning("Registration welcome email was not sent to new adviser {AgentId}", agent.Id);   // 683 (W01-24)
        return sent;
    }

    // The welcome itself, as sign-up has always sent it. No credentials: they chose their password on the form.
    public static Task<bool> SendAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, AgentUser agent, bool keepsOwnWebsite)
    {
        var welcome = AccountController.BuildWelcomeModel(agent, string.Empty);
        welcome.KeepsOwnWebsite = keepsOwnWebsite;   // 646
        welcome.PortalSignInUrl = $"{IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(configuration)}/Account/Login";
        return email.SendAsync(
            agent.Email,
            welcome.FullName,
            "Account Registration",
            RegistrationWelcomeTemplate.BuildHtml(welcome),
            RegistrationWelcomeTemplate.BuildText(welcome));
    }
}
