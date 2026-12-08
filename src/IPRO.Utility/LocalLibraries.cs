using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IPRO.Utility;

// 683 (audit 2026-11-26, W10-18): the library files the pages load, in ONE place: Bootstrap 5.3.0 (its stylesheet
// and its script), Font Awesome Free 6.6.0 (its stylesheet, which asks for its own fonts from the folder beside it)
// and, in SuperAdmin only, Chart.js 4.4.0.
//
// What was wrong. Every page of the portal, of every adviser's public site and of SuperAdmin loaded these files from
// two outside file hosts, so each visitor's browser gave its address to two companies the Privacy Policy does not
// name, and the Content-Security-Policy had to allow addresses on both hosts.
//
// Now. iPro serves its own copies: each app has them under wwwroot/lib (the portal app and SuperAdmin are two sites,
// each with its own wwwroot; the files the two share are the same bytes). The version is in the folder's name, so
// a file at an address never changes: an upgrade is a new folder and a new address, which is what lets /lib be
// sent with a year's cache life (LongCacheLife below). The bytes are the publishers' own: the SHA-384 of every file
// is written here and Batch27LibraryTests compares each file on disk with it, so an edited or half-copied file fails
// the test run instead of reaching a page. The views write a tag as
//   <link href="@IPRO.Utility.LocalLibraries.BootstrapCss" rel="stylesheet"/>
// with no integrity and no crossorigin attribute (those are for a file from another site). The paths start with
// "/", so they are right on every host name the app answers on: the platform's, a free address, an adviser's own
// domain. Both Content-Security-Policies now allow scripts, stylesheets and fonts from 'self' only.
//
// To change a version: put the new files in a NEW folder in both apps, change the path and the hashes here, and
// name the new version in THIRD-PARTY-NOTICES.md. Font Awesome's css and webfonts folders must stay beside each
// other: the stylesheet asks for ../webfonts/<name>.
public static class LocalLibraries
{
    // Everything here is under this folder of the site, in both apps.
    public const string Folder = "/lib/";

    // What a file under Folder is sent with: a browser keeps it for a year and does not ask again.
    public const string CacheControl = "public, max-age=31536000, immutable";

    public const string BootstrapCss = "/lib/bootstrap-5.3.0/bootstrap.min.css";
    public const string BootstrapJs = "/lib/bootstrap-5.3.0/bootstrap.bundle.min.js";
    public const string FontAwesomeCss = "/lib/font-awesome-6.6.0/css/all.min.css";

    // Font Awesome's stylesheet asks for its fonts as ../webfonts/<name>: this folder. No view names a font.
    public const string FontAwesomeFontsFolder = "/lib/font-awesome-6.6.0/webfonts/";

    // SuperAdmin's two report charts. The portal app does not have the file.
    public const string ChartJs = "/lib/chart.js-4.4.0/chart.umd.js";

    // Every file under wwwroot/lib, with the SHA-384 of its bytes ("sha384-" and the base64 of the digest). The first
    // four are the values the publishers' file hosts gave for the same files; the fonts' were taken from the files.
    public static readonly IReadOnlyList<LocalLibraryFile> Files = new[]
    {
        new LocalLibraryFile(BootstrapCss, "sha384-9ndCyUaIbzAi2FUVXJi0CjmCapSmO7SnpJef0486qhLnuZ2cdeRhO02iuK6FUUVM"),
        new LocalLibraryFile(BootstrapJs, "sha384-geWF76RCwLtnZ8qwWowPQNguL3RmwHVBC9FhGdlKrxdiJJigb/j/68SIy3Te4Bkz"),
        new LocalLibraryFile(FontAwesomeCss, "sha384-h/hnnw1Bi4nbpD6kE7nYfCXzovi622sY5WBxww8ARKwpdLj5kUWjRuyiXaD1U2JT"),
        new LocalLibraryFile(ChartJs, "sha384-FcQlsUOd0TJjROrBxhJdUhXTUgNJQxTMcxZe6nHbaEfFL1zjQ+bq/uRoBQxb0KMo", SuperAdminOnly: true),
        new LocalLibraryFile(FontAwesomeFontsFolder + "fa-solid-900.woff2", "sha384-V8es2RB0+KAp5RkuZsWf+l1+jTHNpTR+J1yzwF3UE/HUJa2XWzLMUx+ljdL81s4i"),
        new LocalLibraryFile(FontAwesomeFontsFolder + "fa-solid-900.ttf", "sha384-2oWrWBesY/bf+pmRp8B9m9TckzY6wxf+KsuMNFwpaTtW/T/fY629kThzomCKhsWT"),
        new LocalLibraryFile(FontAwesomeFontsFolder + "fa-regular-400.woff2", "sha384-tnteB/oucc5A4aA8c61k+tOInr28wNBVhCIQcrLMucPYhPBEZ1QWLZEmmdLv4uUV"),
        new LocalLibraryFile(FontAwesomeFontsFolder + "fa-regular-400.ttf", "sha384-G8Sqf9KOWtQn0GM5JRPqH+mF4MqPvcGXapmIR4wi+s6nkSwIDx7ueexbdeUsKS9J"),
        new LocalLibraryFile(FontAwesomeFontsFolder + "fa-brands-400.woff2", "sha384-cl49gfNkn+75YH/C98ifK4kgs8o/OcQFq4f5KbLLaqLLv6yJZZufuGIdsRApSaVt"),
        new LocalLibraryFile(FontAwesomeFontsFolder + "fa-brands-400.ttf", "sha384-l3GXM0WtHMlBJoz0IjqGeqnro6DNzDPu6vQ61Oa2EI00nQs/8oEb/BLLc0MQ3Jo6"),
        new LocalLibraryFile(FontAwesomeFontsFolder + "fa-v4compatibility.woff2", "sha384-YNYHrgn8PCAFU9oPHT6UDPMgrVxQ6NopOmvgP/MjwOXHf75Jg2HnWLhj+bZJ7zBG"),
        new LocalLibraryFile(FontAwesomeFontsFolder + "fa-v4compatibility.ttf", "sha384-slrTsGc86GyjQf5JNrUWQCAHpgC37mBCfOVQrJAAu1rx1h/xj/49nZCOnr2ezUws"),
    };

    public static bool IsLibraryPath(PathString path) =>
        path.HasValue && path.Value!.StartsWith(Folder, StringComparison.OrdinalIgnoreCase);

    // Both Program.cs files hand this to builder.Services.Configure<StaticFileOptions>(...), so the plain
    // app.UseStaticFiles() sends a file under /lib/ with CacheControl. Every other static file keeps what it had (an
    // ETag and no cache life): site.css and site.js change under the same address. It runs when the file is about to
    // be sent, after SecurityHeadersMiddleware has set its headers, and that middleware sets no Cache-Control on an
    // address with an extension, so nothing writes over it.
    // Compression for the library files only. EnableForHttps is safe HERE because UseCompression puts the
    // middleware on /lib requests alone: those files are public and the same for everyone, so there is no secret
    // in the response for a compression side channel to find. Never widen the branch to pages.
    public static void Compression(Microsoft.AspNetCore.ResponseCompression.ResponseCompressionOptions options) =>
        options.EnableForHttps = true;

    public static void UseCompression(IApplicationBuilder app) =>
        app.UseWhen(context => IsLibraryPath(context.Request.Path), branch => branch.UseResponseCompression());

    public static void LongCacheLife(StaticFileOptions options)
    {
        var before = options.OnPrepareResponse;
        options.OnPrepareResponse = context =>
        {
            before?.Invoke(context);
            if (IsLibraryPath(context.Context.Request.Path))
                context.Context.Response.Headers["Cache-Control"] = CacheControl;
        };
    }
}

// One file under wwwroot/lib: its address on the site (which is also its place under wwwroot) and its hash.
public sealed record LocalLibraryFile(string Path, string Sha384, bool SuperAdminOnly = false);
