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
//
// 690 (2026-11-30, found at the release of this check): one request reaches the app past the sign-in on purpose.
// At every start App Service asks the CONTAINER itself, at its own address, for GET /robots933456.txt, to learn
// that the app answers. It carries no person, and it was answered 503 "SuperAdmin is closed" with a failure line
// in the log at every start. The start went through, because the platform takes any answer as "up", but a start
// should not rest on how a 503 is read, and a failure line at every start teaches the reader to skip the one
// that matters. That one path is now answered 404 here, by this check itself: nothing of the app is served for
// it, nothing is logged, and every other path without a person is refused as before.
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

    // App Service's own "is the container answering" request at start (690). Exactly this path, nothing under it.
    public const string StartProbePath = "/robots933456.txt";

    public static bool IsStartProbe(string? path) =>
        string.Equals(path, StartProbePath, StringComparison.OrdinalIgnoreCase);

    public enum Answer { Serve, NotHere, Closed }

    // What a request gets: the app, a bare 404 (the start probe without a person), or "SuperAdmin is closed".
    public static Answer AnswerFor(bool required, string? path, string? personId, string? person) =>
        Allows(required, path, personId, person) ? Answer.Serve
        : IsStartProbe(path) ? Answer.NotHere
        : Answer.Closed;

    public static IApplicationBuilder UseMicrosoftFrontDoor(this WebApplication app)
    {
        var required = IsRequired(app.Configuration, app.Environment);
        var logger = app.Logger;
        long refused = 0;
        return app.Use(async (context, next) =>
        {
            var answer = AnswerFor(required, context.Request.Path.Value, context.Request.Headers[PersonIdHeader], context.Request.Headers[PersonHeader]);
            if (answer == Answer.Serve)
            {
                await next();
                return;
            }
            if (answer == Answer.NotHere)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.Headers.CacheControl = "no-store";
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
