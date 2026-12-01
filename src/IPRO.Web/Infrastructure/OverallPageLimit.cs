using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using IPRO.Utility;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Options;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W10-05; the owner 2026-12-01: "300 page requests a minute"). The general limit (the
// rate-limit library's 120 a minute) counts each page address on its own, so a crawler asking for a different
// address every time was never slowed: about 950 requests in a minute from one scanner to one site, none refused,
// each one a customer page and its database reads (2026-11-04, when the connections ran out). The per-action
// limits (EndpointRateLimits) cover sign-in and the forms only.
//
// This is ONE allowance for everything a visitor asks for in a minute, whatever the address:
//   - someone not signed in is counted by their visitor address (RateLimitVisitor: IPv6 by /64);
//   - a signed-in adviser, team member or client is counted on their own account, so an office behind one address
//     does not share one allowance. Who is signed in is read from the session cookie itself (it is signed and
//     sealed by the app, nobody can make one up), without the database: a refused request must cost nothing;
//   - past PagesAMinute the answer is 429 with Retry-After and one plain sentence. A search engine's crawler gets
//     the same answer (the standard signal to slow down).
//
// What is counted: every request that reaches routing. It sits after UseStaticFiles, so a picture, style sheet or
// script under wwwroot is never counted; uploaded pictures come from the storage host, not from this app.
//
// What is NOT counted (IsExempt), because one address rightly sends a great many, or because it is not a page:
//   - the Template Builder's own calls (its server reaches iPro from one address for every adviser);
//   - the email providers' reports and the payment providers' notices (they come from a few addresses, in bursts,
//     and a refused one is a lost bounce or a lost payment);
//   - the one-click unsubscribes mail providers post from their own servers;
//   - the pictures and the tracking pixel of an email (mail apps fetch them through a few proxy addresses for every
//     recipient at once), and an email's tracked links;
//   - the health addresses and the job dashboard;
//   - the branded error page a refused or failed request is re-run as (it is the same request).
// The per-action limits and the library's 120 a minute per address and page stay underneath, unchanged.
public static class OverallPageLimit
{
    public const int PagesAMinute = 300;
    public const string Message = "Too many requests. Please try again in a minute.";

    public static IApplicationBuilder UseOverallPageLimit(this IApplicationBuilder app)
    {
        // One counter per visitor or account, each a fixed minute; idle ones are dropped by the limiter itself.
        // Made here, so it lives as long as the app (and each test server has its own).
        var limiter = PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetFixedWindowLimiter(key,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = PagesAMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        return app.Use(async (context, next) =>
        {
            if (IsExempt(context))
            {
                await next(context);
                return;
            }

            var who = WhoIsAsking(context);
            using var lease = limiter.AttemptAcquire(who);
            if (lease.IsAcquired)
            {
                await next(context);
                return;
            }

            var retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var wait)
                ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))
                : 60;
            context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger(typeof(OverallPageLimit).FullName!)
                .LogInformation("Overall limit reached ({Limit} a minute): {Method} {Path} on {Host} from {Who}",
                    PagesAMinute, context.Request.Method, context.Request.Path.Value, context.Request.Host.Host, who);

            // A body of its own, so the status-page middleware does not re-run the request as the branded page: a
            // scanner past the limit must not cost a page render each time.
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync(Message);
        });
    }

    // ---- who is counted ---------------------------------------------------------------------------------------

    public const string ClientPortalScheme = "ClientPortal";

    // The counter's name: the signed-in account, else the visitor address.
    public static string WhoIsAsking(HttpContext context)
    {
        try
        {
            var options = context.RequestServices.GetService<IOptionsMonitor<CookieAuthenticationOptions>>();
            if (options != null)
            {
                // The adviser portal's session first (an adviser or a team member), then a client's.
                var portal = SignedIn(context, options.Get(CookieAuthenticationDefaults.AuthenticationScheme));
                if (portal != null)
                {
                    var member = portal.FindFirst("TeamMemberId")?.Value;
                    if (!string.IsNullOrEmpty(member)) return "member:" + member;
                    var adviser = portal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                    if (!string.IsNullOrEmpty(adviser)) return "adviser:" + adviser;
                }
                var client = SignedIn(context, options.Get(ClientPortalScheme))?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (!string.IsNullOrEmpty(client)) return "client:" + client;
            }
        }
        catch (Exception)
        {
            // A cookie that cannot be read is nobody's session: the visitor address below.
        }
        return "visitor:" + RateLimitVisitor.Key(context);
    }

    // The session a request carries for one sign-in scheme, read straight from its cookie: unsealed with the
    // scheme's own key and checked for its end date, and nothing else. No database and no sign-in events: this only
    // names a counter. (Whether the session is still good is decided later, by the sign-in itself.)
    private static ClaimsPrincipal? SignedIn(HttpContext context, CookieAuthenticationOptions scheme)
    {
        if (scheme.CookieManager == null || scheme.TicketDataFormat == null || string.IsNullOrEmpty(scheme.Cookie.Name)) return null;
        var cookie = scheme.CookieManager.GetRequestCookie(context, scheme.Cookie.Name);
        if (string.IsNullOrEmpty(cookie)) return null;
        var ticket = scheme.TicketDataFormat.Unprotect(cookie);
        if (ticket == null) return null;
        if (ticket.Properties.ExpiresUtc is { } ends && ends < DateTimeOffset.UtcNow) return null;
        return ticket.Principal;
    }

    // ---- what is not counted ----------------------------------------------------------------------------------

    // Whole controllers whose callers are machines, or whose answers are pictures.
    private static readonly HashSet<Type> ExemptControllers = new()
    {
        typeof(BuilderApiController),
        typeof(AzureEmailEventsController),
        typeof(SesEmailEventsController),
        typeof(PaymentsWebhookController),
        typeof(EmailTrackingController),
        typeof(MediaController),
    };

    // Single actions of controllers that are otherwise people's pages.
    private static readonly HashSet<(Type Controller, string Action)> ExemptActions = new()
    {
        (typeof(BillingController), nameof(BillingController.Webhook)),
        (typeof(NewsletterController), nameof(NewsletterController.SendGridEvents)),
        (typeof(NewsletterController), nameof(NewsletterController.UnsubscribeNow)),
        (typeof(EmailPreferencesController), nameof(EmailPreferencesController.OneClick)),
    };

    public static bool IsExempt(HttpContext context)
    {
        // The branded status page (456) and the error page are this same request run again; counting it would
        // take a second request from the visitor, or refuse the page that tells them what happened.
        if (context.Features.Get<IStatusCodeReExecuteFeature>() != null || context.Features.Get<IExceptionHandlerFeature>() != null)
            return true;

        var path = context.Request.Path;
        if (path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/hangfire", StringComparison.OrdinalIgnoreCase))
            return true;

        var action = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
        if (action == null) return false;
        var controller = action.ControllerTypeInfo.AsType();
        return ExemptControllers.Contains(controller) || ExemptActions.Contains((controller, action.MethodInfo.Name));
    }
}
