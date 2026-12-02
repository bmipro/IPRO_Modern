using System.Security.Cryptography;

namespace IPRO.Admin.Middleware;

/// <summary>
/// Same protections as IPRO.Web's SecurityHeadersMiddleware, scoped to what this app actually
/// loads (no rich-text-editor CDN, no Google Maps frame-src).
/// </summary>
public class SecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;
    private readonly string _imgSrc;

    public SecurityHeadersMiddleware(RequestDelegate next, IConfiguration configuration, IWebHostEnvironment environment)
    {
        _next = next;

        // E-card artwork is served by the agent portal (seeded designs, in its wwwroot) and by
        // blob storage (anything uploaded since). Both are cross-origin from admin's point of
        // view, so both must be allowed here -- otherwise the browser blocks every thumbnail
        // silently, with a correct URL and no server-side error to show for it.
        var portalOrigin = IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(configuration);
        // 585: and in Development, the local storage emulator (IPRO.Utility.LocalStorageImages).
        _imgSrc = $"img-src 'self' data: blob: {portalOrigin} https://*.blob.core.windows.net{IPRO.Utility.LocalStorageImages.Source(environment.IsDevelopment(), configuration)}; ";
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;

        // One random nonce per request -- see IPRO.Web's SecurityHeadersMiddleware for the reasoning.
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        context.Items["CspNonce"] = nonce;

        headers["X-Frame-Options"] = "SAMEORIGIN";
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-XSS-Protection"] = "1; mode=block";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";

        if (!(context.Request.Path.HasValue && System.IO.Path.HasExtension(context.Request.Path.Value)))
        {
            headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
            headers["Pragma"] = "no-cache";
        }

        // 683 (audit 2026-11-26, W10-06): the files SuperAdmin really loads from another site, each by its full
        // address (IPRO.Utility.CdnFiles: Bootstrap, Font Awesome, and Chart.js for the two report charts), in
        // place of all of cdn.jsdelivr.net and all of cdnjs. base-uri and object-src are new; form-action is left
        // out (the Microsoft sign-in leaves this site). See IPRO.Web's SecurityHeadersMiddleware.
        headers["Content-Security-Policy"] =
            "default-src 'self'; " +
            $"script-src 'self' 'nonce-{nonce}' {IPRO.Utility.CdnFiles.AdminScriptSources}; " +
            $"style-src 'self' 'unsafe-inline' {IPRO.Utility.CdnFiles.StyleSources}; " +
            _imgSrc +
            $"font-src 'self' {IPRO.Utility.CdnFiles.FontSources}; " +
            "connect-src 'self'; " +
            "frame-src 'none'; " +
            "base-uri 'self'; " +
            "object-src 'none'; " +
            "frame-ancestors 'self';";

        headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";

        await _next(context);
    }
}

public static class SecurityHeadersMiddlewareExtensions
{
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) =>
        app.UseMiddleware<SecurityHeadersMiddleware>();

    /// <summary>The per-request CSP nonce set by SecurityHeadersMiddleware -- add nonce="@Context.GetCspNonce()" to every inline &lt;script&gt; block.</summary>
    public static string GetCspNonce(this HttpContext context) =>
        context.Items["CspNonce"] as string ?? string.Empty;
}
