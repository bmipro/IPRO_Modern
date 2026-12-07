using System.Globalization;
using System.Threading.RateLimiting;
using IPRO.Utility;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.RateLimiting;

namespace IPRO.Web.Infrastructure;

// 582 (2026-10-16). The limits on sign-in, registration, password reset, the promo-code check, the
// public forms, poll votes, domain retries and the prospect preview belong to the ACTIONS, not to
// addresses. They were rules in appsettings.json naming exact paths ("POST:/PublicWebsite/SubmitLead"),
// and the rate-limit library compares the path as typed, while routing reaches the same action from
// other spellings: /PublicWebsite/SubmitLead/x (the default route's optional id), /portal/... Each
// spelling had an allowance of its own, and an unlisted one had none beyond the general 120 a minute
// per address and path -- so the 3-in-5-minutes brake on the contact forms (and on guessing their
// security sum) and the 10-in-5-minutes brake on sign-in (with no lockout behind it) were a path
// suffix away from nothing. The domain-retry rule never applied at all: the button posts to
// /portal/Website/RetryDomain/<id>. Found by the 578 security review.
//
// Now each limited action carries [EnableRateLimiting(<policy>)], and ASP.NET Core's own limiter,
// which runs right after routing (Program.cs), counts the action the request reached, however its
// address was written. The allowance is per action and visitor (RateLimitVisitor): the contact form
// and the testimonial form keep separate allowances as before, and every address of one action
// shares one. The numbers are the ones the rules had. appsettings.json keeps only the library's
// general rule; a rule naming an address there would bring the weakness back (RateLimitByAction582Tests).
//
// 683 (audit 2026-11-26, W10-05): neither these nor the library's rule (120 a minute per address AND page) slowed a
// visitor asking for a different page every time. The allowance for everything together, 300 pages a minute per
// visitor or signed-in account, is OverallPageLimit, which runs right after this limiter.
public static class EndpointRateLimits
{
    public const string SignIn = "sign-in";
    public const string Registration = "registration";
    public const string PasswordReset = "password-reset";
    public const string PromoCode = "promo-code";
    public const string PublicForm = "public-form";
    public const string PollVote = "poll-vote";
    public const string DomainRetry = "domain-retry";
    public const string Preview = "prospect-preview";
    public const string DomainGuide = "domain-guide";
    // 640 (582's item 5): the sign-up page says whether a trial code or a referral code works.
    public const string CodeCheck = "code-check";

    // How many requests in how long, per action and visitor.
    public static readonly IReadOnlyDictionary<string, (int Limit, TimeSpan Window)> Policies =
        new Dictionary<string, (int Limit, TimeSpan Window)>
        {
            [SignIn] = (10, TimeSpan.FromMinutes(5)),
            [Registration] = (5, TimeSpan.FromHours(1)),
            [PasswordReset] = (5, TimeSpan.FromMinutes(5)),
            [PromoCode] = (5, TimeSpan.FromMinutes(5)),
            // Decision 49 (2026-12-06, W07-20): 10, not 3. Three was reached by real visitors who share one address (an
            // office, a seminar room). The emails a form causes have their own caps: lead notifications per website
            // and across websites (493, 632 H-2), sign-up confirmations per adviser, per mailbox and per visitor.
            [PublicForm] = (10, TimeSpan.FromMinutes(5)),
            [PollVote] = (20, TimeSpan.FromMinutes(5)),
            // Each retry calls Azure.
            [DomainRetry] = (5, TimeSpan.FromMinutes(1)),
            [Preview] = (30, TimeSpan.FromMinutes(1)),
            // 595: the Domain page's guide looks again every 20 seconds per guide on screen, plus Check now and I need
            // help; the looks are cached and the Azure check spaced out behind it. Per address, generously (an office's
            // advisers share one); each adviser is held to 20 a minute by WebsiteController.GuideLooks.
            [DomainGuide] = (60, TimeSpan.FromMinutes(1)),
            // 640: counted only when the address carries a code (CarriesCode), so an ordinary visit to the sign-up
            // page is never refused; one invitation link is one look.
            [CodeCheck] = (10, TimeSpan.FromMinutes(5)),
        };

    public static IServiceCollection AddEndpointRateLimits(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            // No body: a browser gets the branded "Too many requests" page (StatusPagePolicy), as for any
            // other status without one; anything else gets the bare status and when to come back.
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    context.HttpContext.Response.Headers.RetryAfter =
                        Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                // 683 (audit 2026-11-26, W11-13): logged as a warning, which production keeps (its log drops
                // information lines, so a throttled attack on sign-in left no trace), and once per action, visitor and
                // RefusalLogQuiet, so one visitor's hundreds of refused requests are one line, not hundreds.
                var action = ActionOf(context.HttpContext);
                var visitor = RateLimitVisitor.Key(context.HttpContext);
                if (FirstRefusalInQuietPeriod(action + " " + visitor, DateTime.UtcNow))
                    context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger(typeof(EndpointRateLimits).FullName!)
                        .LogWarning("Rate limit reached: {Method} {Path} for {Action} from {Visitor}",
                            context.HttpContext.Request.Method, context.HttpContext.Request.Path.Value,
                            action, visitor);
                return ValueTask.CompletedTask;
            };
            foreach (var (name, (limit, window)) in Policies)
            {
                options.AddPolicy(name, context => name == CodeCheck && !CarriesCode(context.Request)
                    ? RateLimitPartition.GetNoLimiter(string.Empty)
                    : RateLimitPartition.GetFixedWindowLimiter(
                    ActionOf(context) + " " + RateLimitVisitor.Key(context),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limit,
                        Window = window,
                        QueueLimit = 0,
                        AutoReplenishment = true,
                    }));
            }
        });

    // 683 (audit 2026-11-26, W11-13): how long one action and visitor stays quiet in the log after a refusal is logged.
    // It is the longest window of the policies above, so each window of refusals is logged at most once. The list is
    // trimmed when it grows past RefusalLogMaxKeys, so visitors that change address every time cannot fill memory.
    internal static readonly TimeSpan RefusalLogQuiet = TimeSpan.FromHours(1);
    internal const int RefusalLogMaxKeys = 10_000;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> LastRefusalLogged = new();
    internal static readonly TimeSpan RefusalTrimEvery = TimeSpan.FromMinutes(1);
    private static long _lastRefusalTrimTicks;

    internal static bool FirstRefusalInQuietPeriod(string key, DateTime nowUtc)
    {
        if (LastRefusalLogged.TryGetValue(key, out var last) && nowUtc - last < RefusalLogQuiet) return false;
        if (LastRefusalLogged.Count >= RefusalLogMaxKeys)
        {
            // Under a flood every refusal lands here; the walk over 10,000 entries runs at most once a minute.
            var lastTrim = new DateTime(Interlocked.Read(ref _lastRefusalTrimTicks), DateTimeKind.Utc);
            if (nowUtc - lastTrim < RefusalTrimEvery) return false;
            Interlocked.Exchange(ref _lastRefusalTrimTicks, nowUtc.Ticks);
            foreach (var entry in LastRefusalLogged)
            {
                if (nowUtc - entry.Value >= RefusalLogQuiet) LastRefusalLogged.TryRemove(entry.Key, out _);
            }
            // Still full of recent visitors: that many lines in the hour already show the attack; add no more.
            if (LastRefusalLogged.Count >= RefusalLogMaxKeys) return false;
        }
        LastRefusalLogged[key] = nowUtc;
        return true;
    }

    // 640: the sign-up page's two codes, ?trialCode= and ?ref= (Register's own parameter names).
    internal static bool CarriesCode(HttpRequest request) =>
        !string.IsNullOrWhiteSpace(request.Query["trialCode"]) || !string.IsNullOrWhiteSpace(request.Query["ref"]);

    // The action itself, the same whichever route or spelling reached it.
    private static string ActionOf(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        var action = endpoint?.Metadata.GetMetadata<ControllerActionDescriptor>();
        return action != null
            ? action.ControllerTypeInfo.FullName + "." + action.MethodInfo.Name
            : endpoint?.DisplayName ?? string.Empty;
    }
}
