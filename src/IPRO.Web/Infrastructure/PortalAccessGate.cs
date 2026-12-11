using IPRO.Business.Interfaces;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, X06-01): the portal's access gate -- forced password change, required two-step set-up,
// the team-member owner-only rule and the billing gate -- stood inline in Program.cs as a lambda, where no test
// could run it and 86 test files could only read its text. It lives here, unchanged in behaviour and in the order
// of its checks, and Program.cs calls it at the same place in the pipeline (after UseAuthorization). Its services
// still come from context.RequestServices, so nothing about registration changed. Batch33ATests runs each rule.
public static class PortalAccessGate
{
    public static async Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        var path = context.Request.Path.Value ?? "";

        // The /portal alias must be exempt exactly like the unprefixed routes (review L-3). This is
        // not cosmetic: since the portal route registered ahead of default, generated form actions
        // prefer /portal/..., so a billing-locked agent's Subscribe POST goes to
        // /portal/Billing/Subscribe -- and without this normalization the gate 302'd that POST
        // straight back to /Billing, silently blocking the one action the lock exists to funnel
        // them into: paying. Caught live in the local environment during the step-5 sandbox test.
        if (path.StartsWith("/portal/", StringComparison.OrdinalIgnoreCase))
        {
            path = path["/portal".Length..];
        }

        // 683 (audit 2026-11-26, W10-08): the error and status pages run this pipeline again at /error/{code}; the rules
        // below redirected that too, so a gated adviser never saw the error page (ShellPaths says the rest).
        if (IPRO.Web.Infrastructure.ShellPaths.IsErrorPage(path))
        {
            await next();
            return;
        }

        var canChangePassword = path.StartsWith("/Account/ChangePassword", StringComparison.OrdinalIgnoreCase);
        var canLogout = path.StartsWith("/Account/Logout", StringComparison.OrdinalIgnoreCase);
        var isAuthenticated = context.User.Identity?.IsAuthenticated == true;
        var mustChangePassword = isAuthenticated
            && string.Equals(context.User.FindFirst("MustChangePassword")?.Value, "true", StringComparison.OrdinalIgnoreCase);

        if (mustChangePassword && !canChangePassword && !canLogout)
        {
            context.Response.Redirect("/Account/ChangePassword");
            return;
        }

        // 593: SuperAdmin requires two-step sign-in for this account and this person has none yet
        // (AgentCookieRevalidator marks the request): the two-step pages, Change Password and Sign out only,
        // until it is on. The two-step pages are the person's own account, open to a billing-gated one too.
        var canUseTwoStep = path.StartsWith("/TwoStep", StringComparison.OrdinalIgnoreCase);
        var twoStepSetupRequired = isAuthenticated && context.Items.ContainsKey(IPRO.Web.Infrastructure.TwoStepGate.SetupRequiredItem);
        if (twoStepSetupRequired && !canChangePassword && !canLogout && !canUseTwoStep)
        {
            context.Response.Redirect(IPRO.Web.Infrastructure.TwoStepGate.SetupPath);
            return;
        }

        // No active subscription and outside the trial + grace window (or never on a trial at all):
        // every tab except Billing (and Account, so they can still log out) is blocked until they
        // subscribe. Checked here rather than baked into the auth cookie because access needs to stop
        // working the moment the grace period lapses, not just at the next login.
        var canUseBilling = string.Equals(path, "/Billing", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/Billing/", StringComparison.OrdinalIgnoreCase);
        var canLoginOrLogout = path.StartsWith("/Account/Login", StringComparison.OrdinalIgnoreCase) || canLogout;

        // A gated agent keeps access to their OWN account: their profile, their password, and their
        // portal colour. Locking someone out of their own password change is hostile -- it is the one
        // thing you must always be able to do, especially if the reason they cannot pay is that they
        // cannot get in properly -- and editing their own contact details or accent colour grants no
        // product functionality. Requested 2026-08-08 after a real signup showed these bouncing silently
        // back to /Billing. SetPortalAccentColor is safe to expose here: it accepts only a colour from a
        // fixed allow-list and only redirects to a local URL.
        // UploadPhoto/RemovePhoto belong to the same own-account rule as Profile itself: the Photo card
        // renders on the (exempt) Profile page, but its forms post to these separate paths, so a gated
        // agent's photo change 302'd silently to /Billing (found by the #375 sweep, 2026-08-12).
        var canUseOwnAccount = path.StartsWith("/Account/Profile", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/Account/SetPortalAccentColor", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/Account/UploadPhoto", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/Account/RemovePhoto", StringComparison.OrdinalIgnoreCase)
            || canChangePassword
            || canUseTwoStep
            || IPRO.Web.Infrastructure.BillingGatePaths.IsOwnEmailChange(path)   // Review fix (batch 23): the link Profile sends must work for a lapsed adviser
            || IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataWithdrawal(path);   // 683 (audit 2026-11-26, W09-10)
        // 626: the Terms give 30 days after cancelling to "reactivate or export" and say data is never held as
        // leverage in a billing dispute. Export sat behind the same gate as everything else, so it needed the
        // reactivation. The three exports read the adviser's own records and change nothing.
        // 683 (W04-05): the list is BillingGatePaths, where a test can ask it.
        var canExportOwnData = IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataExport(path);
        var isAgentSession = context.User.Identity?.AuthenticationType == CookieAuthenticationDefaults.AuthenticationScheme;

        // Team members (#379) act as their agent everywhere EXCEPT the owner-only controls: Billing
        // (money) and Team (staffing -- otherwise an assistant could mint more logins). Everything
        // else, including their own ChangePassword, stays open. Owner decision 2026-08-12:
        // "everything except Billing".
        // 678 (audit 2026-11-24 A-1, the owner 2026-11-25): Payments, Google Calendar, Keep own website and the
        // domains joined them; the list is OwnerOnlyAreas.
        var isTeamMemberSession = context.User.FindFirst("TeamMemberId") != null;
        if (isAuthenticated && isAgentSession && isTeamMemberSession && IPRO.Web.Infrastructure.OwnerOnlyAreas.IsOwnerOnly(path))
        {
            context.Response.Redirect("/portal/Dashboard");
            return;
        }

        if (isAuthenticated && isAgentSession && !mustChangePassword && !canUseBilling && !canLoginOrLogout && !canUseOwnAccount && !canExportOwnData)
        {
            var idClaim = context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (int.TryParse(idClaim, out var gateAgentId))
            {
                var entitlements = context.RequestServices.GetRequiredService<IPackageEntitlementService>();
                if (await entitlements.IsAccessGatedAsync(gateAgentId))
                {
                    // 683 (W10-02): a team member cannot open Billing (the owner-only rule above sends them to the
                    // Dashboard), and the Dashboard is gated: the two rules sent a lapsed account's staff round and
                    // round until the browser gave up. They land on a page they may open, with the reason.
                    if (isTeamMemberSession)
                    {
                        var notices = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataDictionaryFactory>().GetTempData(context);
                        notices["Error"] = IPRO.Web.Infrastructure.BillingGatePaths.TeamMemberNotice;
                        notices.Save();
                    }
                    context.Response.Redirect(IPRO.Web.Infrastructure.BillingGatePaths.GatedLanding(isTeamMemberSession));
                    return;
                }
                context.Items[IPRO.Web.Infrastructure.BillingGatePaths.GateAnswerItem] = false;   // 683 (W10-04)
            }
        }

        await next();
    }
}
