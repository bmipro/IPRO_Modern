using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPRO.Admin.Infrastructure;

// 683 (audit 2026-11-26, A01-04; the owner's decision of 2026-11-29).
//
// SuperAdmin's own door is one password. What makes a stolen password useless is the door in FRONT of the app:
// App Service's Microsoft sign-in ("Easy Auth"), set on both SuperAdmin apps to require a sign-in to iPro's own
// tenant before any page but /health and /health/version is served. The audit read the code, where that door
// does not show, and reported single-factor access; the door is there (checked 2026-11-29), but nothing in the
// code noticed if it were ever switched off: the app would go on serving, on its password alone, to the internet.
//
// Now it notices. With the sign-in on, every request that reaches the app carries the signed-in person's id in
// a header App Service writes itself (and strips from what a browser sends). A request without it, outside
// Development and the two health paths, means the front door is not there: SuperAdmin answers 503 and says why,
// and serves nothing.
//
// What this is NOT: a second lock. With the door off, a person who knows about this check can send the header
// themselves and reach the password page; they are then where everyone was before this check existed. It makes
// an accident visible at once (SuperAdmin stops for everyone); it does not replace the door.
//
// Admin:RequireMicrosoftSignIn (an app setting, Admin__RequireMicrosoftSignIn) turns it on or off by hand;
// unset, it is on everywhere but Development.
public static class MicrosoftFrontDoor
{
    public const string PersonIdHeader = "X-MS-CLIENT-PRINCIPAL-ID";
    public const string PersonHeader = "X-MS-CLIENT-PRINCIPAL";
    public const string ClosedText =
        "SuperAdmin is closed. The Microsoft sign-in that stands in front of it is not answering, so nothing is served " +
        "until it is back: in the Azure portal, open this app's Authentication page and require sign-in again.";

    public static bool IsRequired(IConfiguration configuration, IHostEnvironment environment) =>
        configuration.GetValue<bool?>("Admin:RequireMicrosoftSignIn") ?? !environment.IsDevelopment();

    // The two paths the sign-in itself lets through without a person (the deploy check reads them).
    public static bool IsOpenPath(string? path) =>
        string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, "/health/version", StringComparison.OrdinalIgnoreCase);

    public static bool Allows(bool required, string? path, string? personId, string? person) =>
        !required || IsOpenPath(path) || !string.IsNullOrWhiteSpace(personId) || !string.IsNullOrWhiteSpace(person);

    public static IApplicationBuilder UseMicrosoftFrontDoor(this WebApplication app)
    {
        var required = IsRequired(app.Configuration, app.Environment);
        var logger = app.Logger;
        long refused = 0;
        return app.Use(async (context, next) =>
        {
            if (Allows(required, context.Request.Path.Value, context.Request.Headers[PersonIdHeader], context.Request.Headers[PersonHeader]))
            {
                await next();
                return;
            }
            // The first refusal and every hundredth after it: enough to be seen in the log, not a flood.
            if (Interlocked.Increment(ref refused) % 100 == 1)
                logger.LogError("[FrontDoor] a request for {Path} reached SuperAdmin without the Microsoft sign-in in front of it; refused ({Count} so far).",
                    context.Request.Path.Value, Interlocked.Read(ref refused));
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync(ClosedText);
        });
    }
}
