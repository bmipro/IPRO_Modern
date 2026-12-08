using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AspNetCoreRateLimit;
using IPRO.IntegrationTests.Accessibility;
using IPRO.Utility;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 27: W10-18. Every page of the portal, of every adviser's public site and of SuperAdmin
// loaded Bootstrap and Font Awesome (and SuperAdmin, Chart.js) from two outside file hosts, which the Privacy Policy's
// provider table does not name. iPro now serves its own copies from each app's wwwroot/lib
// (IPRO.Utility.LocalLibraries), both Content-Security-Policies allow scripts, stylesheets and fonts from 'self'
// only, the files go out with a year's cache life, and the address limit does not count them.
//
// What is checked here: the files on disk (there, listed, the publishers' bytes, the same in both apps), the source
// (no view, code or settings file names either host), the two policies, the limiter's list, the line-ending rule,
// and the files as a running app sends them. No factory runs Program.cs in this test project, so "a running app"
// is each app's own pieces put together the way its Program.cs does it: its content root and settings, its
// SecurityHeadersMiddleware, the limiter read from its appsettings.json, LocalLibraries.LongCacheLife and the plain
// UseStaticFiles(); the lines of Program.cs that do the same are pinned by their text. The policy's exact words stay
// pinned in ThirteenthBatch683HTests (W10-06) and LocalStorageImages585Tests.
public class Batch27LibraryTests : IClassFixture<Batch27LibraryTests.Servers>
{
    private const string FirstFileHost = "cdn.jsdelivr.net";
    private const string SecondFileHost = "cdnjs.cloudflare.com";
    private static readonly string[] Apps = { "IPRO.Web", "IPRO.Admin" };

    private readonly Servers _servers;

    public Batch27LibraryTests(Servers servers) => _servers = servers;

    // ---- the files on disk ---------------------------------------------------------------------------------------

    [Fact]
    public void Every_library_file_a_view_names_is_on_disk_in_that_views_own_app()
    {
        var problems = new List<string>();
        var tags = 0;
        foreach (var app in Apps)
        {
            foreach (var (rel, source) in Sources(app, ".cshtml"))
            {
                foreach (Match use in Regex.Matches(source, @"LocalLibraries\.(\w+)"))
                {
                    tags++;
                    var field = typeof(LocalLibraries).GetField(use.Groups[1].Value);
                    if (field == null || !field.IsLiteral || field.GetRawConstantValue() is not string path)
                    {
                        problems.Add($"{rel}: LocalLibraries.{use.Groups[1].Value} is not one of the paths");
                        continue;
                    }
                    if (!File.Exists(OnDisk(app, path)))
                        problems.Add($"{rel}: names {path}, and src/{app}/wwwroot{path} does not exist");
                }
                // A library address is written through LocalLibraries, so that this test can follow it to the file.
                if (Regex.IsMatch(source, "(?:src|href)=\"~?/lib/", RegexOptions.IgnoreCase))
                    problems.Add($"{rel}: writes a /lib address by hand");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.True(tags >= 40, $"only {tags} uses of LocalLibraries found in the views (47 on 2026-12-07): the scan is not reading them");
    }

    [Fact]
    public void Each_app_holds_exactly_the_listed_files_and_each_has_the_pinned_SHA384()
    {
        // The four the publishers' file hosts gave for the same files (the integrity values the tags carried until
        // this batch): they are the proof that the copies are the publishers' bytes.
        var known = new Dictionary<string, string>
        {
            [LocalLibraries.BootstrapCss] = "sha384-9ndCyUaIbzAi2FUVXJi0CjmCapSmO7SnpJef0486qhLnuZ2cdeRhO02iuK6FUUVM",
            [LocalLibraries.BootstrapJs] = "sha384-geWF76RCwLtnZ8qwWowPQNguL3RmwHVBC9FhGdlKrxdiJJigb/j/68SIy3Te4Bkz",
            [LocalLibraries.FontAwesomeCss] = "sha384-h/hnnw1Bi4nbpD6kE7nYfCXzovi622sY5WBxww8ARKwpdLj5kUWjRuyiXaD1U2JT",
            [LocalLibraries.ChartJs] = "sha384-FcQlsUOd0TJjROrBxhJdUhXTUgNJQxTMcxZe6nHbaEfFL1zjQ+bq/uRoBQxb0KMo",
        };
        foreach (var (path, hash) in known)
            Assert.Equal(hash, Assert.Single(LocalLibraries.Files, f => f.Path == path).Sha384);

        // Twelve files: Bootstrap's two, Font Awesome's stylesheet and its eight fonts, Chart.js.
        Assert.Equal(12, LocalLibraries.Files.Count);
        Assert.Equal(12, LocalLibraries.Files.Select(f => f.Path).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(12, LocalLibraries.Files.Select(f => f.Sha384).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(new[] { LocalLibraries.ChartJs }, LocalLibraries.Files.Where(f => f.SuperAdminOnly).Select(f => f.Path).ToArray());
        Assert.All(LocalLibraries.Files, f =>
        {
            Assert.StartsWith(LocalLibraries.Folder, f.Path);
            // SHA-384 is 48 bytes: 64 base64 characters, no padding.
            Assert.Matches("^sha384-[A-Za-z0-9+/]{64}$", f.Sha384);
        });

        var problems = new List<string>();
        foreach (var app in Apps)
        {
            var expected = LocalLibraries.Files.Where(f => app == "IPRO.Admin" || !f.SuperAdminOnly).ToList();
            foreach (var file in expected)
            {
                var disk = OnDisk(app, file.Path);
                if (!File.Exists(disk)) { problems.Add($"src/{app}/wwwroot{file.Path} is missing"); continue; }
                var actual = "sha384-" + Convert.ToBase64String(SHA384.HashData(File.ReadAllBytes(disk)));
                if (actual != file.Sha384)
                    problems.Add($"src/{app}/wwwroot{file.Path}: its bytes give {actual}, LocalLibraries says {file.Sha384} (a changed file, or line endings converted on checkout)");
            }
            // And nothing else lies under lib: a file nobody listed has no pinned hash.
            var lib = Path.Combine(RepoRoot(), "src", app, "wwwroot", "lib");
            var found = Directory.EnumerateFiles(lib, "*", SearchOption.AllDirectories)
                .Select(f => "/lib/" + Path.GetRelativePath(lib, f).Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
            foreach (var extra in found.Except(expected.Select(f => f.Path)))
                problems.Add($"src/{app}/wwwroot{extra} is not listed in LocalLibraries.Files");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void The_files_the_two_apps_share_are_the_same_bytes()
    {
        var shared = LocalLibraries.Files.Where(f => !f.SuperAdminOnly).ToList();
        Assert.Equal(11, shared.Count);
        foreach (var file in shared)
            Assert.True(File.ReadAllBytes(OnDisk("IPRO.Web", file.Path)).AsSpan().SequenceEqual(File.ReadAllBytes(OnDisk("IPRO.Admin", file.Path))),
                $"{file.Path} differs between the portal app and SuperAdmin");
        // Chart.js is SuperAdmin's alone: the portal app neither has it nor names it.
        Assert.False(File.Exists(OnDisk("IPRO.Web", LocalLibraries.ChartJs)));
        Assert.True(File.Exists(OnDisk("IPRO.Admin", LocalLibraries.ChartJs)));
    }

    [Fact]
    public void Every_font_Font_Awesomes_stylesheet_asks_for_is_in_the_folder_beside_it()
    {
        foreach (var app in Apps)
        {
            var css = File.ReadAllText(OnDisk(app, LocalLibraries.FontAwesomeCss));
            var asked = Regex.Matches(css, @"url\(([^)]+)\)").Select(m => m.Groups[1].Value.Trim('"', '\'')).Distinct().ToList();
            Assert.Equal(8, asked.Count);
            foreach (var url in asked)
            {
                // "../webfonts/<name>" from the css folder is the fonts folder.
                Assert.StartsWith("../webfonts/", url);
                var path = LocalLibraries.FontAwesomeFontsFolder + url["../webfonts/".Length..];
                Assert.Contains(LocalLibraries.Files, f => f.Path == path);
                Assert.True(File.Exists(OnDisk(app, path)), $"src/{app}/wwwroot{path} is missing");
            }
            // The stylesheet's own folder and the fonts folder are side by side.
            Assert.Equal(Path.GetDirectoryName(Path.GetDirectoryName(OnDisk(app, LocalLibraries.FontAwesomeCss))),
                Path.GetDirectoryName(Path.GetDirectoryName(OnDisk(app, LocalLibraries.FontAwesomeFontsFolder + "x"))));
            // The licence and attribution comment at the top of each file is the condition for serving a copy: it is still there.
            Assert.Contains("Font Awesome Free 6.6.0", css[..300]);
            Assert.Contains("Bootstrap", File.ReadAllText(OnDisk(app, LocalLibraries.BootstrapCss))[..300]);
            Assert.Contains("Bootstrap", File.ReadAllText(OnDisk(app, LocalLibraries.BootstrapJs))[..300]);
        }
        Assert.Contains("Chart.js v4.4.0", File.ReadAllText(OnDisk("IPRO.Admin", LocalLibraries.ChartJs))[..300]);
    }

    // ---- the source: neither file host is named anywhere ---------------------------------------------------------

    [Fact]
    public void No_view_code_or_settings_file_under_src_names_either_outside_file_host()
    {
        var problems = new List<string>();
        var read = 0;
        foreach (var project in Directory.EnumerateDirectories(Path.Combine(RepoRoot(), "src")).Select(d => Path.GetFileName(d)))
        {
            foreach (var (rel, source) in Sources(project!, ".cs", ".cshtml", ".json", ".js", ".css", ".html", ".csproj", ".config", ".xml"))
            {
                read++;
                foreach (var host in new[] { FirstFileHost, SecondFileHost })
                    if (source.Contains(host, StringComparison.OrdinalIgnoreCase))
                        problems.Add($"{rel}: names {host}");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.True(read > 300, $"only {read} files read under src: the scan is looking in the wrong place");

        // The class that listed the outside files is gone, and nothing asks for it.
        Assert.False(File.Exists(Path.Combine(RepoRoot(), "src", "IPRO.Utility", "CdnFiles.cs")));
        Assert.Null(typeof(LocalLibraries).Assembly.GetType("IPRO.Utility.CdnFiles"));
        // No tag in any view carries the two attributes that only a file from another site needs.
        foreach (var app in Apps)
            foreach (var (rel, source) in Sources(app, ".cshtml"))
                Assert.False(Regex.IsMatch(source, @"<(?:script|link)\b[^>]*\b(?:integrity|crossorigin)\s*=", RegexOptions.IgnoreCase), $"{rel}: a tag carries integrity or crossorigin");
    }

    // ---- the two policies ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Development")]
    public async Task Both_policies_name_neither_file_host_and_take_scripts_styles_and_fonts_from_this_site_only(string environment)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "https://portal.example.test/" }).Build();
        var portal = new DefaultHttpContext();
        await new IPRO.Web.Middleware.SecurityHeadersMiddleware(_ => Task.CompletedTask, new HostEnvironment(environment), configuration).InvokeAsync(portal);
        var admin = new DefaultHttpContext();
        await new IPRO.Admin.Middleware.SecurityHeadersMiddleware(_ => Task.CompletedTask, configuration, new HostEnvironment(environment)).InvokeAsync(admin);

        foreach (var context in new[] { portal, admin })
        {
            var policy = Regex.Replace(context.Response.Headers["Content-Security-Policy"].ToString(), "'nonce-[^']+'", "'nonce-N'");
            Assert.DoesNotContain(FirstFileHost, policy);
            Assert.DoesNotContain(SecondFileHost, policy);
            Assert.DoesNotContain("jsdelivr", policy);
            Assert.DoesNotContain("cloudflare", policy);
            Assert.Contains("; script-src 'self' 'nonce-N'; ", policy);
            Assert.Contains("; style-src 'self' 'unsafe-inline'; ", policy);
            Assert.Contains("; font-src 'self'; ", policy);
            // The embedded lead form's rewrite needs these last words exactly.
            Assert.EndsWith(" frame-ancestors 'self';", policy);
        }
    }

    // ---- the address limit and the line endings ------------------------------------------------------------------

    [Fact]
    public void The_address_limit_does_not_count_library_files_and_git_never_converts_them()
    {
        using (var settings = JsonDocument.Parse(Read(@"src\IPRO.Web\appsettings.json")))
        {
            var list = settings.RootElement.GetProperty("IpRateLimiting").GetProperty("EndpointWhitelist").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("get:/lib/*", list);
            // Reading only: nothing under /lib is ever posted to.
            Assert.DoesNotContain(list, e => e != null && e.EndsWith(":/lib/*", StringComparison.Ordinal) && e != "get:/lib/*");
        }
        // SuperAdmin has no such list (every request is counted there, and it sits behind the Microsoft sign-in):
        // when it gets one, /lib belongs in it.
        using (var settings = JsonDocument.Parse(Read(@"src\IPRO.Admin\appsettings.json")))
        {
            if (settings.RootElement.GetProperty("IpRateLimiting").TryGetProperty("EndpointWhitelist", out var adminList))
                Assert.Contains("get:/lib/*", adminList.EnumerateArray().Select(e => e.GetString()));
        }

        var attributes = Read(".gitattributes").Split('\n').Select(l => l.Trim()).ToList();
        Assert.Contains("src/IPRO.Web/wwwroot/lib/** -text", attributes);
        Assert.Contains("src/IPRO.Admin/wwwroot/lib/** -text", attributes);
        // And no rule keeps the folder out of the repository (a "lib/" line is common in ready-made ignore files).
        Assert.DoesNotContain(Read(".gitignore").Split('\n').Select(l => l.Trim().Trim('/', '*').ToLowerInvariant()), l => l is "lib" or "[ll]ib" or "wwwroot/lib");
    }

    // ---- both apps: the same registration, the same plain UseStaticFiles -----------------------------------------

    [Theory]
    [InlineData(@"src\IPRO.Web\Program.cs")]
    [InlineData(@"src\IPRO.Admin\Program.cs")]
    public void Program_gives_the_library_folder_its_cache_life_and_serves_static_files_before_routing(string file)
    {
        var program = Read(file);
        const string line = "\nbuilder.Services.Configure<StaticFileOptions>(IPRO.Utility.LocalLibraries.LongCacheLife);\n";
        var registered = program.IndexOf(line, StringComparison.Ordinal);
        Assert.True(registered > 0, $"{file} must register LocalLibraries.LongCacheLife");
        Assert.Equal(registered, program.LastIndexOf(line, StringComparison.Ordinal));
        var build = program.IndexOf("\nvar app = builder.Build();", StringComparison.Ordinal);
        var headers = program.IndexOf("\napp.UseSecurityHeaders();", StringComparison.Ordinal);
        var limit = program.IndexOf("\napp.UseIpRateLimiting();", StringComparison.Ordinal);
        // The plain call, with no options of its own: it is the registered options that carry the cache life.
        var staticFiles = program.IndexOf("\napp.UseStaticFiles();\n", StringComparison.Ordinal);
        var routing = program.IndexOf("\napp.UseRouting();", StringComparison.Ordinal);
        Assert.True(registered < build && build < headers && headers < limit && limit < staticFiles && staticFiles < routing,
            $"{file}: the registration, Build, the security headers, the address limit, static files and routing must come in this order");
        Assert.DoesNotContain("UseStaticFiles(new", program);
        // Compression: registered once, and the /lib-only branch sits directly before static files.
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(program, @"\nbuilder\.Services\.AddResponseCompression\(IPRO\.Utility\.LocalLibraries\.Compression\);\n").Count);
        Assert.Contains("\nIPRO.Utility.LocalLibraries.UseCompression(app);   // /lib only; must come before static files\napp.UseStaticFiles();\n", program);
        // Production is HTTPS only: without this switch nothing would ever be compressed there.
        var compression = new Microsoft.AspNetCore.ResponseCompression.ResponseCompressionOptions();
        IPRO.Utility.LocalLibraries.Compression(compression);
        Assert.True(compression.EnableForHttps);
        // Never the whole site: a page compressed over HTTPS is the thing to avoid.
        Assert.DoesNotContain("app.UseResponseCompression", program);
        Assert.DoesNotContain("MapStaticAssets", program);
        if (file.Contains("IPRO.Web", StringComparison.Ordinal))
        {
            // A library file is served before the rule that hands an adviser's host name to their public site.
            Assert.True(staticFiles < program.IndexOf("// THE URL-SPACE RULE.", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void LongCacheLife_marks_a_library_path_only_and_keeps_what_was_registered_before_it()
    {
        Assert.Equal("public, max-age=31536000, immutable", LocalLibraries.CacheControl);
        Assert.True(LocalLibraries.IsLibraryPath("/lib/bootstrap-5.3.0/bootstrap.min.css"));
        Assert.True(LocalLibraries.IsLibraryPath("/LIB/font-awesome-6.6.0/webfonts/fa-solid-900.woff2"));
        Assert.False(LocalLibraries.IsLibraryPath("/css/site.css"));
        Assert.False(LocalLibraries.IsLibraryPath("/library/x.css"));
        Assert.False(LocalLibraries.IsLibraryPath("/lib"));
        Assert.False(LocalLibraries.IsLibraryPath("/portal/lib/x.css"));
        Assert.False(LocalLibraries.IsLibraryPath(PathString.Empty));

        var options = new StaticFileOptions();
        var earlier = 0;
        options.OnPrepareResponse = _ => earlier++;
        LocalLibraries.LongCacheLife(options);

        var library = new DefaultHttpContext();
        library.Request.Path = LocalLibraries.BootstrapJs;
        options.OnPrepareResponse(new Microsoft.AspNetCore.StaticFiles.StaticFileResponseContext(library, new NotFoundFileInfo("x")));
        Assert.Equal(LocalLibraries.CacheControl, library.Response.Headers["Cache-Control"].ToString());

        var other = new DefaultHttpContext();
        other.Request.Path = "/js/site.js";
        options.OnPrepareResponse(new Microsoft.AspNetCore.StaticFiles.StaticFileResponseContext(other, new NotFoundFileInfo("x")));
        Assert.False(other.Response.Headers.ContainsKey("Cache-Control"));
        Assert.Equal(2, earlier);
    }

    // ---- the files as a running app sends them -------------------------------------------------------------------

    public static IEnumerable<object[]> ServedFiles() => new[]
    {
        new object[] { "IPRO.Web", LocalLibraries.BootstrapCss, "text/css" },
        new object[] { "IPRO.Web", LocalLibraries.BootstrapJs, "javascript" },
        new object[] { "IPRO.Web", LocalLibraries.FontAwesomeCss, "text/css" },
        new object[] { "IPRO.Web", LocalLibraries.FontAwesomeFontsFolder + "fa-solid-900.woff2", "font/woff2" },
        new object[] { "IPRO.Web", LocalLibraries.FontAwesomeFontsFolder + "fa-brands-400.ttf", "ttf" },
        new object[] { "IPRO.Admin", LocalLibraries.BootstrapCss, "text/css" },
        new object[] { "IPRO.Admin", LocalLibraries.BootstrapJs, "javascript" },
        new object[] { "IPRO.Admin", LocalLibraries.ChartJs, "javascript" },
        new object[] { "IPRO.Admin", LocalLibraries.FontAwesomeFontsFolder + "fa-regular-400.woff2", "font/woff2" },
        new object[] { "IPRO.Admin", LocalLibraries.FontAwesomeFontsFolder + "fa-v4compatibility.ttf", "ttf" },
    };

    [Theory]
    [MemberData(nameof(ServedFiles))]
    public async Task A_library_file_is_served_whole_with_a_years_cache_life_and_its_own_content_type(string app, string path, string contentType)
    {
        var client = app == "IPRO.Web" ? _servers.Web : _servers.Admin;
        using var response = await client.SendAsync(Get(path, NewVisitor()));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The bytes that arrive are the pinned ones.
        var body = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(LocalLibraries.Files.Single(f => f.Path == path).Sha384, "sha384-" + Convert.ToBase64String(SHA384.HashData(body)));

        AssertLongCacheLife(response);
        // The browser is told not to guess a type (nosniff, below), so a stylesheet and a script must say theirs.
        // ".ttf" is sent as application/x-font-ttf or font/ttf depending on the framework's table; a browser takes both.
        Assert.Contains(contentType, response.Content.Headers.ContentType?.MediaType ?? "(none)");
        Assert.NotNull(response.Headers.ETag);

        // The app's other headers are still on it, and the page rule "never keep this" is not.
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
        Assert.False(string.IsNullOrEmpty(Header(response, "Content-Security-Policy")));
        Assert.False(string.IsNullOrEmpty(Header(response, "Strict-Transport-Security")));
        Assert.DoesNotContain("no-store", Header(response, "Cache-Control"));
        Assert.Equal(string.Empty, Header(response, "Pragma"));
    }

    // A public site answers on the adviser's own host name, and its pages ask that host for /lib/...: the same
    // files, whatever the name. (The names are invented.)
    [Theory]
    [InlineData("pat-sample.localhost")]
    [InlineData("www.pat-sample-advisers.example.test")]
    [InlineData("pat-sample.247advisers.com")]
    public async Task On_an_advisers_own_host_name_the_library_files_are_served_the_same(string host)
    {
        foreach (var path in new[] { LocalLibraries.BootstrapCss, LocalLibraries.FontAwesomeCss, LocalLibraries.FontAwesomeFontsFolder + "fa-solid-900.woff2", LocalLibraries.FontAwesomeFontsFolder + "fa-solid-900.ttf" })
        {
            var request = Get(path, NewVisitor());
            request.Headers.Host = host;
            using var response = await _servers.Web.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertLongCacheLife(response);
            Assert.Equal(LocalLibraries.Files.Single(f => f.Path == path).Sha384,
                "sha384-" + Convert.ToBase64String(SHA384.HashData(await response.Content.ReadAsByteArrayAsync())));
        }
    }

    [Fact]
    public async Task Only_a_file_under_lib_gets_the_long_cache_life()
    {
        // The portal's own stylesheet changes under the same address: no cache life, as before.
        using (var site = await _servers.Web.SendAsync(Get("/css/site.css", NewVisitor())))
        {
            Assert.Equal(HttpStatusCode.OK, site.StatusCode);
            Assert.Null(site.Headers.CacheControl?.MaxAge);
            Assert.DoesNotContain("immutable", Header(site, "Cache-Control"));
        }
        using (var icon = await _servers.Admin.SendAsync(Get("/favicon.ico", NewVisitor())))
        {
            Assert.Equal(HttpStatusCode.OK, icon.StatusCode);
            Assert.Null(icon.Headers.CacheControl?.MaxAge);
        }
        // An address under /lib that is not a file is not served and not marked.
        foreach (var missing in new[] { "/lib/bootstrap-5.3.0/bootstrap.min.css.map", "/lib/bootstrap-9.9.9/bootstrap.min.css", "/lib/" })
        {
            using var response = await _servers.Web.SendAsync(Get(missing, NewVisitor()));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Null(response.Headers.CacheControl?.MaxAge);
        }
        // Chart.js is not in the portal app.
        using (var chart = await _servers.Web.SendAsync(Get(LocalLibraries.ChartJs, NewVisitor())))
            Assert.Equal(HttpStatusCode.NotFound, chart.StatusCode);
    }

    // The limit is 120 a minute for one address and one page address. A page view now asks iPro for up to six
    // library files; a browser keeps them for a year, but an office behind one address, or a first visit by many
    // people at once, must never be refused its stylesheet.
    [Fact]
    public async Task One_address_may_ask_for_a_library_file_more_than_120_times_a_minute_and_is_still_counted_elsewhere()
    {
        var path = LocalLibraries.FontAwesomeFontsFolder + "fa-v4compatibility.woff2";   // the smallest file
        var office = NewVisitor();
        for (var i = 0; i < 125; i++)
        {
            using var response = await _servers.Web.SendAsync(Get(path, office));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        // The same address on iPro's own stylesheet: 120, then refused, as before (so the limit is really on here).
        for (var i = 0; i < 120; i++)
        {
            using var response = await _servers.Web.SendAsync(Get("/css/site.css", office));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        using (var refused = await _servers.Web.SendAsync(Get("/css/site.css", office)))
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        // Reading only: any other method on a /lib address is counted.
        var poster = NewVisitor();
        for (var i = 0; i < 120; i++)
        {
            using var response = await _servers.Web.SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Headers = { { "X-Test-Visitor", poster } } });
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        }
        using (var refused = await _servers.Web.SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Headers = { { "X-Test-Visitor", poster } } }))
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
    }

    // ---- a page as it is sent ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_rendered_page_names_its_library_files_by_their_paths_with_no_integrity_attribute()
    {
        var site = PublicSitePages.Build(PublicSitePages.Modern);
        var html = WebUtility.HtmlDecode(await PublicSitePages.RenderAsync(site.Model("home")));
        var tags = Regex.Matches(html, @"<(?:script|link)\b[^>]*>", RegexOptions.IgnoreCase).Select(m => m.Value)
            .Where(t => t.Contains("\"" + LocalLibraries.Folder, StringComparison.Ordinal)).ToList();
        Assert.Contains(tags, t => t.Contains("href=\"" + LocalLibraries.BootstrapCss + "\"", StringComparison.Ordinal));
        Assert.Contains(tags, t => t.Contains("href=\"" + LocalLibraries.FontAwesomeCss + "\"", StringComparison.Ordinal));
        Assert.All(tags, t =>
        {
            Assert.DoesNotContain("integrity=", t);
            Assert.DoesNotContain("crossorigin=", t);
        });
        Assert.DoesNotContain(FirstFileHost, html);
        Assert.DoesNotContain(SecondFileHost, html);
        // Bootstrap first, then Font Awesome, then the page's own styles: the order the cascade was written for.
        Assert.True(html.IndexOf(LocalLibraries.BootstrapCss, StringComparison.Ordinal) < html.IndexOf(LocalLibraries.FontAwesomeCss, StringComparison.Ordinal));
    }

    // ---- the notices ---------------------------------------------------------------------------------------------

    [Fact]
    public void The_third_party_notices_name_each_library_its_version_its_licence_and_where_it_sits()
    {
        var notices = Read("THIRD-PARTY-NOTICES.md");
        foreach (var words in new[]
                 {
                     "Bootstrap 5.3.0", "Popper", "Font Awesome Free 6.6.0", "Chart.js 4.4.0",
                     "MIT", "CC BY 4.0", "SIL OFL 1.1",
                     "src/IPRO.Web/wwwroot/lib/bootstrap-5.3.0/", "src/IPRO.Admin/wwwroot/lib/bootstrap-5.3.0/",
                     "src/IPRO.Web/wwwroot/lib/font-awesome-6.6.0/", "src/IPRO.Admin/wwwroot/lib/font-awesome-6.6.0/",
                     "src/IPRO.Admin/wwwroot/lib/chart.js-4.4.0/",
                     "https://getbootstrap.com", "https://popper.js.org", "https://fontawesome.com", "https://www.chartjs.org",
                 })
            Assert.Contains(words, notices);
        // The folder names in the notices are the ones the pages load from.
        foreach (var folder in LocalLibraries.Files.Select(f => f.Path.Split('/')[2]).Distinct())
            Assert.Contains("/wwwroot/lib/" + folder + "/", notices);
    }

    // ---- harness -------------------------------------------------------------------------------------------------

    private static int _visitors;

    // A new address for each test, so that one test's requests are never counted against another's.
    private static string NewVisitor()
    {
        var n = System.Threading.Interlocked.Increment(ref _visitors);
        return $"198.51.{100 + n / 250}.{1 + n % 250}";
    }

    private static HttpRequestMessage Get(string path, string visitor)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Test-Visitor", visitor);
        return request;
    }

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values)
        : response.Content.Headers.TryGetValues(name, out var content) ? string.Join(", ", content)
        : string.Empty;

    private static void AssertLongCacheLife(HttpResponseMessage response)
    {
        var cache = response.Headers.CacheControl;
        Assert.NotNull(cache);
        Assert.True(cache!.Public);
        Assert.Equal(TimeSpan.FromSeconds(31536000), cache.MaxAge);
        Assert.Contains(cache.Extensions, e => e.Name == "immutable");
        Assert.False(cache.NoStore);
        Assert.False(cache.NoCache);
    }

    private static string OnDisk(string app, string path) =>
        Path.Combine(RepoRoot(), "src", app, "wwwroot", path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    // The text files of one project under src, as (path from the repository's root, text). Build output, a local
    // publish folder and wwwroot/lib itself are left out: the library files carry their own projects' addresses.
    private static IEnumerable<(string Rel, string Source)> Sources(string project, params string[] extensions)
    {
        var root = RepoRoot();
        var lib = Path.DirectorySeparatorChar + Path.Combine("wwwroot", "lib") + Path.DirectorySeparatorChar;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", project), "*", SearchOption.AllDirectories))
        {
            if (!extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
            var rel = Path.GetRelativePath(root, file);
            var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Any(p => p is "bin" or "obj" or "publish" or "node_modules" || p.StartsWith("publish-", StringComparison.Ordinal))) continue;
            if (file.Contains(lib, StringComparison.OrdinalIgnoreCase)) continue;
            yield return (rel, File.ReadAllText(file));
        }
    }

    // The file with \n line ends, whatever the checkout gave it.
    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(RepoRoot(), relative)).Replace("\r\n", "\n");

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    private sealed class HostEnvironment(string name) : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "IPRO.Web";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = name;
    }

    // ---- compression: the library's text files, and nothing else ---------------------------------------------------

    [Theory]
    [InlineData("web", "/lib/bootstrap-5.3.0/bootstrap.min.css", "br")]
    [InlineData("web", "/lib/bootstrap-5.3.0/bootstrap.bundle.min.js", "gzip")]
    [InlineData("web", "/lib/font-awesome-6.6.0/css/all.min.css", "br")]
    [InlineData("admin", "/lib/chart.js-4.4.0/chart.umd.js", "br")]
    [InlineData("admin", "/lib/bootstrap-5.3.0/bootstrap.min.css", "gzip")]
    public async Task A_library_text_file_goes_out_compressed_when_the_browser_asks_and_unpacks_to_the_pinned_bytes(string app, string path, string encoding)
    {
        var client = app == "web" ? _servers.Web : _servers.Admin;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Accept-Encoding", encoding);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new[] { encoding }, response.Content.Headers.ContentEncoding.ToArray());
        Assert.Contains("Accept-Encoding", string.Join(",", response.Headers.Vary));
        Assert.Equal(IPRO.Utility.LocalLibraries.CacheControl, response.Headers.CacheControl!.ToString());
        var packed = await response.Content.ReadAsByteArrayAsync();
        var onDisk = File.ReadAllBytes(Path.Combine(RepoRoot(), "src", app == "web" ? "IPRO.Web" : "IPRO.Admin", "wwwroot", path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));
        Assert.True(packed.Length < onDisk.Length / 2, $"{path}: {packed.Length} bytes sent for {onDisk.Length} on disk");
        using var unpacked = new MemoryStream();
        using (Stream stream = encoding == "br"
            ? new System.IO.Compression.BrotliStream(new MemoryStream(packed), System.IO.Compression.CompressionMode.Decompress)
            : new System.IO.Compression.GZipStream(new MemoryStream(packed), System.IO.Compression.CompressionMode.Decompress))
            await stream.CopyToAsync(unpacked);
        Assert.Equal(onDisk, unpacked.ToArray());
    }

    [Theory]
    [InlineData("/css/site.css")]                                       // not a library file: as it was, uncompressed
    [InlineData("/lib/font-awesome-6.6.0/webfonts/fa-solid-900.woff2")] // already compressed by its format
    public async Task Nothing_else_is_compressed(string path)
    {
        using var request = Get(path, NewVisitor());
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "br, gzip");
        using var response = await _servers.Web.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(response.Content.Headers.ContentEncoding);
    }

    // Each app's static files as its Program.cs serves them: the app's own folder and settings, its security
    // headers, (the portal app) the address limit read from its appsettings.json, the registered cache life, and
    // the plain UseStaticFiles(). Anything that is not a file is answered 404 where routing would start.
    public sealed class Servers : IAsyncLifetime
    {
        private WebApplication? _web, _admin;
        public HttpClient Web { get; private set; } = null!;
        public HttpClient Admin { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            (_web, Web) = await StartAsync("IPRO.Web", withAddressLimit: true,
                app => IPRO.Web.Middleware.SecurityHeadersMiddlewareExtensions.UseSecurityHeaders(app));
            (_admin, Admin) = await StartAsync("IPRO.Admin", withAddressLimit: false,
                app => IPRO.Admin.Middleware.SecurityHeadersMiddlewareExtensions.UseSecurityHeaders(app));
        }

        public async Task DisposeAsync()
        {
            Web?.Dispose();
            Admin?.Dispose();
            if (_web != null) await _web.DisposeAsync();
            if (_admin != null) await _admin.DisposeAsync();
        }

        private static async Task<(WebApplication, HttpClient)> StartAsync(string name, bool withAddressLimit, Action<WebApplication> securityHeaders)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = name,
                ContentRootPath = Path.Combine(RepoRoot(), "src", name),
                EnvironmentName = "Production"
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();

            if (withAddressLimit)
            {
                // The library, registered as Program.cs does it (RateLimitByAction582Tests does the same), reading the
                // app's own appsettings.json: the list that must hold "get:/lib/*" is the real one.
                builder.Services.AddMemoryCache();
                builder.Services.Configure<IpRateLimitOptions>(builder.Configuration.GetSection("IpRateLimiting"));
                builder.Services.PostConfigure<IpRateLimitOptions>(o => o.RealIpHeader = null);
                builder.Services.PostConfigure<ClientRateLimitOptions>(o => { o.RealIpHeader = null; o.ClientIdHeader = null; });
                builder.Services.AddSingleton<IIpPolicyStore, MemoryCacheIpPolicyStore>();
                builder.Services.AddSingleton<IRateLimitCounterStore, MemoryCacheRateLimitCounterStore>();
                builder.Services.AddSingleton<IRateLimitConfiguration, IPRO.Web.Infrastructure.ConnectionOnlyRateLimitConfiguration>();
                builder.Services.AddSingleton<IProcessingStrategy, AsyncKeyLockProcessingStrategy>();
                builder.Services.AddInMemoryRateLimiting();
            }
            // The line both Program.cs files carry (pinned above).
            builder.Services.Configure<StaticFileOptions>(IPRO.Utility.LocalLibraries.LongCacheLife);
            builder.Services.AddResponseCompression(IPRO.Utility.LocalLibraries.Compression);

            var app = builder.Build();
            securityHeaders(app);
            app.Use((context, next) =>
            {
                if (IPAddress.TryParse(context.Request.Headers["X-Test-Visitor"].ToString(), out var visitor))
                    context.Connection.RemoteIpAddress = visitor;
                return next(context);
            });
            if (withAddressLimit) app.UseIpRateLimiting();
            IPRO.Utility.LocalLibraries.UseCompression(app);
            app.UseStaticFiles();
            app.Run(context =>
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            });
            await app.StartAsync();
            return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        }
    }
}
