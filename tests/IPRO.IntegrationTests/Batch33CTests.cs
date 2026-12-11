using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 33 group C (the sweeps of 2026-12-10):
//   X06-10  iPro was tested only on Windows, where a file name's letter case does not matter; production and staging
//           run on Linux App Service, where it does. A view naming /lib/Bootstrap-5.3.0/... loaded on Windows and in
//           every test, and would be a 404 on Linux, first seen on staging by eye.
// Two answers. These tests read every static file address the two apps write (views, the apps' own code, the library
// list, the stylesheets' url() references, the shipped e-card pictures and starter banners) and hold each to a file in
// that app's wwwroot with EXACTLY that letter case on every part of the path, comparing names as Linux does (ordinal),
// since File.Exists on Windows ignores case. And .github/workflows/linux-check.yml starts both published apps on Linux
// and asks them for their layout's files.
public class Batch33CTests
{
    // A quoted value that starts with "/" or "~/": an attribute value (src, href, content...) or a string in code.
    private static readonly Regex QuotedPath = new(@"([""'])(~?/[^""'\s]*?)\1");

    // A library file named through LocalLibraries, as the views write it: href="@IPRO.Utility.LocalLibraries.BootstrapCss".
    private static readonly Regex LibraryUse = new(@"([""'])@(?:IPRO\.Utility\.)?LocalLibraries\.(\w+)\1");

    // url(...) in a stylesheet, quoted or not.
    private static readonly Regex CssUrl = new(@"url\(\s*([""']?)([^""')]+)\1\s*\)");

    // ---- X06-10: every address a view or the app's code writes -------------------------------------------------------

    // The floors are the counts of 2026-12-11 less a margin (the portal 97: 57 written out, 40 through LocalLibraries;
    // SuperAdmin 10: 3 and 7). Fewer means the reader stopped finding them, and a blind check passes everything.
    [Theory]
    [InlineData("IPRO.Web", 85)]
    [InlineData("IPRO.Admin", 9)]
    public void Every_static_file_a_view_or_the_apps_code_names_is_in_its_wwwroot_with_the_same_letter_case(string app, int floor)
    {
        var wwwroot = WwwRoot(app);
        // A path is a static file when its first part is something wwwroot holds (lib, css, js, images, favicon.ico).
        // Compared ignoring case here on purpose: /Images/x.png must be caught as a wrong case, not passed over as a route.
        var top = new HashSet<string>(Directory.GetFileSystemEntries(wwwroot).Select(e => Path.GetFileName(e)), StringComparer.OrdinalIgnoreCase);
        Assert.True(top.Contains("lib"), $"{wwwroot} has no lib folder");

        var problems = new List<string>();
        var skipped = new List<string>();
        var checkedCount = 0;
        foreach (var (rel, source) in Sources(app))
        {
            foreach (Match use in LibraryUse.Matches(source))
            {
                checkedCount++;
                var field = typeof(LocalLibraries).GetField(use.Groups[2].Value);
                if (field == null || !field.IsLiteral || field.GetRawConstantValue() is not string path)
                {
                    problems.Add($"{rel}:{LineOf(source, use.Index)}: LocalLibraries.{use.Groups[2].Value} is not one of its paths");
                    continue;
                }
                if (CaseProblem(wwwroot, path) is { } problem)
                    problems.Add($"{rel}:{LineOf(source, use.Index)}: {path}: {problem}");
            }
            foreach (Match quoted in QuotedPath.Matches(source))
            {
                var value = quoted.Groups[2].Value;
                var path = value.StartsWith("~", StringComparison.Ordinal) ? value[1..] : value;
                if (path.StartsWith("//", StringComparison.Ordinal)) continue;            // another site's address
                path = path.Split('?', '#')[0];
                var first = path.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (first == null || !top.Contains(first)) continue;                      // a page, not a file
                if (path.Contains('@') || path.Contains('{'))
                {
                    // A Razor or interpolated part this reader cannot follow: counted, and held small below.
                    skipped.Add($"{rel}:{LineOf(source, quoted.Index)}: {value}");
                    continue;
                }
                checkedCount++;
                if (CaseProblem(wwwroot, path) is { } problem)
                    problems.Add($"{rel}:{LineOf(source, quoted.Index)}: {value}: {problem}");
            }
        }

        Assert.True(problems.Count == 0, $"{app}: these addresses work on Windows and are a 404 on Linux App Service:\n  " + string.Join("\n  ", problems));
        Assert.True(checkedCount >= floor, $"{app}: only {checkedCount} static file addresses found (at least {floor} expected): the scan is not reading the views");
        // None on 2026-12-11. A few more are fine; many means the check has gone blind to a large part of the views.
        Assert.True(skipped.Count <= 5, $"{app}: {skipped.Count} static file addresses could not be followed (5 at most):\n  " + string.Join("\n  ", skipped));
    }

    // ---- X06-10: the library files, and what their stylesheets ask for -----------------------------------------------

    [Theory]
    [InlineData("IPRO.Web")]
    [InlineData("IPRO.Admin")]
    public void Every_library_file_and_every_url_a_stylesheet_asks_for_is_in_its_wwwroot_with_the_same_letter_case(string app)
    {
        var wwwroot = WwwRoot(app);
        var problems = new List<string>();

        // LocalLibraries.Files is the list Batch27LibraryTests hashes; Chart.js is SuperAdmin's alone.
        var files = LocalLibraries.Files.Where(f => app == "IPRO.Admin" || !f.SuperAdminOnly).ToList();
        foreach (var file in files)
            if (CaseProblem(wwwroot, file.Path) is { } problem)
                problems.Add($"LocalLibraries: {file.Path}: {problem}");

        // Font Awesome's stylesheet asks for ../webfonts/<name>; a browser on Linux asks for exactly that name.
        var urls = 0;
        foreach (var css in Directory.EnumerateFiles(wwwroot, "*.css", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(css);
            foreach (Match m in CssUrl.Matches(text))
            {
                var url = m.Groups[2].Value.Trim();
                if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
                    || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("//", StringComparison.Ordinal)
                    || url.StartsWith("#", StringComparison.Ordinal))
                    continue;
                url = url.Split('?', '#')[0];
                if (url.Length == 0) continue;
                var sitePath = url.StartsWith("/", StringComparison.Ordinal)
                    ? url
                    : "/" + Path.GetRelativePath(wwwroot, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(css)!, url))).Replace('\\', '/');
                urls++;
                if (CaseProblem(wwwroot, sitePath) is { } problem)
                    problems.Add($"{Path.GetRelativePath(wwwroot, css)}: url({m.Groups[2].Value}): {problem}");
            }
        }

        Assert.True(problems.Count == 0, $"{app}: these work on Windows and are a 404 on Linux App Service:\n  " + string.Join("\n  ", problems));
        Assert.True(files.Count >= 11, $"{app}: only {files.Count} library files listed");
        // 20 in each app on 2026-12-11, all in Font Awesome's stylesheet.
        Assert.True(urls >= 15, $"{app}: only {urls} url() references read in the stylesheets: the scan is not reading them");
    }

    // ---- X06-10: the pictures the product's own lists name ----------------------------------------------------------

    [Fact]
    public void Every_shipped_ecard_picture_its_picker_copy_and_every_starter_banner_is_in_the_portals_wwwroot_with_the_same_letter_case()
    {
        var wwwroot = WwwRoot("IPRO.Web");
        var problems = new List<string>();

        var designs = ECardCollectionSeeder.BuildCollection().Concat(ECardDesignSeeder.BuildDefaults())
            .Where(d => d.IsArtwork && d.ImageUrl.StartsWith(ECardDesign.ShippedArtPath, StringComparison.Ordinal))
            .ToList();
        foreach (var design in designs)
        {
            foreach (var url in new[] { design.ImageUrl, design.PickerImageUrl })
                if (CaseProblem(wwwroot, url) is { } problem)
                    problems.Add($"e-card {design.Key}: {url}: {problem}");
        }
        foreach (var banner in WebsiteStarterBannerCatalog.All)
            if (CaseProblem(wwwroot, banner.Url) is { } problem)
                problems.Add($"starter banner {banner.Name}: {banner.Url}: {problem}");

        Assert.True(problems.Count == 0, "These work on Windows and are a 404 on Linux App Service:\n  " + string.Join("\n  ", problems));
        // 59 shipped pictures and 56 banners on 2026-12-11.
        Assert.True(designs.Count >= 50, $"only {designs.Count} shipped e-card pictures found");
        Assert.True(WebsiteStarterBannerCatalog.All.Count >= 50, $"only {WebsiteStarterBannerCatalog.All.Count} starter banners found");
    }

    // ---- the check itself -------------------------------------------------------------------------------------------

    // A check that passed a wrong case would be worse than none. This holds CaseProblem to the three answers, on files
    // that are there today, and shows (on Windows) why File.Exists alone cannot be the check.
    [Fact]
    public void The_case_check_tells_a_wrong_letter_case_and_a_missing_file_from_a_right_address()
    {
        var wwwroot = WwwRoot("IPRO.Web");

        Assert.Null(CaseProblem(wwwroot, "/css/site.css"));
        Assert.Null(CaseProblem(wwwroot, LocalLibraries.BootstrapCss));
        Assert.Null(CaseProblem(wwwroot, "/lib/font-awesome-6.6.0/webfonts/"));    // a folder, named with its last slash

        var folder = CaseProblem(wwwroot, "/CSS/site.css");
        Assert.NotNull(folder);
        Assert.Contains("\"CSS\" is \"css\" on disk", folder);
        var file = CaseProblem(wwwroot, "/lib/Bootstrap-5.3.0/bootstrap.min.css");
        Assert.NotNull(file);
        Assert.Contains("\"Bootstrap-5.3.0\" is \"bootstrap-5.3.0\" on disk", file);
        Assert.NotNull(CaseProblem(wwwroot, "/css/Site.css"));
        Assert.Contains("is not on disk", CaseProblem(wwwroot, "/css/no-such-file.css"));
        Assert.NotNull(CaseProblem(wwwroot, "/"));

        // The reason for the ordinal comparison: on Windows the wrong case is found.
        if (OperatingSystem.IsWindows())
            Assert.True(File.Exists(Path.Combine(wwwroot, "CSS", "Site.css")));
    }

    // ---- X06-10: the Linux job ----------------------------------------------------------------------------------------

    [Fact]
    public void The_Linux_job_publishes_and_starts_both_apps_on_Linux_and_gates_nothing()
    {
        var yml = Read(@".github\workflows\linux-check.yml");
        Assert.Contains("runs-on: ubuntu-latest", yml);
        Assert.Contains("\n  push:\n    branches:\n      - main\n  workflow_dispatch:\n", yml);
        Assert.Contains("dotnet publish src/IPRO.Web/IPRO.Web.csproj -c Release -o ./publish-web", yml);
        Assert.Contains("dotnet publish src/IPRO.Admin/IPRO.Admin.csproj -c Release -o ./publish-admin", yml);
        Assert.Contains("nohup dotnet IPRO.Web.dll", yml);
        Assert.Contains("nohup dotnet IPRO.Admin.dll", yml);
        Assert.Contains("\"$WEB_URL/health\"", yml);
        Assert.Contains("\"$ADMIN_URL/health\"", yml);
        Assert.Contains("/lib/bootstrap-5.3.0/bootstrap.min.css", yml);
        Assert.Contains("/css/site.css", yml);
        Assert.Contains("/js/site.js", yml);
        // A bystander: no jobs, no PayPal, no Azure sign-in, no secret, read-only token.
        Assert.Contains("Jobs__RecurringDisabled: 'true'", yml);
        Assert.Contains("PayPal__IsSandbox: 'false'", yml);
        Assert.Contains("    permissions:\n      contents: read\n", yml);
        Assert.DoesNotContain("id-token", yml);
        Assert.DoesNotContain("azure/login", yml);
        Assert.DoesNotContain("secrets.", yml);
        // It runs no tests (those stay on Windows) and no release waits for it.
        Assert.DoesNotContain("dotnet test", yml);
        foreach (var release in new[] { @".github\workflows\main_ipro-prod-web.yml", @".github\workflows\main_ipro-prod-admin.yml", @".github\workflows\staging.yml" })
            Assert.DoesNotContain("linux-check", Read(release));
    }

    // ---- harness ----------------------------------------------------------------------------------------------------

    // Null when every part of sitePath is in wwwroot with exactly that case; otherwise what is wrong. Each part is
    // compared with the names the folder really holds, ordinally, because a lookup on Windows ignores case.
    private static string? CaseProblem(string wwwroot, string sitePath)
    {
        var parts = Uri.UnescapeDataString(sitePath).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "names no file";
        var current = wwwroot;
        foreach (var part in parts)
        {
            var names = Directory.Exists(current)
                ? Directory.GetFileSystemEntries(current).Select(e => Path.GetFileName(e)).ToList()
                : new List<string>();
            if (names.Contains(part, StringComparer.Ordinal))
            {
                current = Path.Combine(current, part);
                continue;
            }
            var other = names.FirstOrDefault(n => string.Equals(n, part, StringComparison.OrdinalIgnoreCase));
            return other != null
                ? $"\"{part}\" is \"{other}\" on disk: Windows finds it, Linux answers 404"
                : $"\"{part}\" is not on disk";
        }
        return null;
    }

    private static string WwwRoot(string app)
    {
        var path = Path.Combine(RepoRoot(), "src", app, "wwwroot");
        Assert.True(Directory.Exists(path), $"{path} is missing");
        return path;
    }

    // The views and the code of one app, as (path from the repository's root, text). Build output, a local publish
    // folder and wwwroot (the files themselves) are left out.
    private static IEnumerable<(string Rel, string Source)> Sources(string app)
    {
        var root = RepoRoot();
        var files = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", app), "*", SearchOption.AllDirectories))
        {
            var extension = Path.GetExtension(file);
            if (!string.Equals(extension, ".cshtml", StringComparison.OrdinalIgnoreCase) && !string.Equals(extension, ".cs", StringComparison.OrdinalIgnoreCase)) continue;
            var rel = Path.GetRelativePath(root, file);
            var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Any(p => p is "bin" or "obj" or "wwwroot" or "publish" or "node_modules" || p.StartsWith("publish-", StringComparison.Ordinal))) continue;
            files++;
            yield return (rel, File.ReadAllText(file));
        }
        Assert.True(files > 20, $"only {files} views and code files under src/{app}");
    }

    private static int LineOf(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++)
            if (text[i] == '\n') line++;
        return line;
    }

    // The file with \n line ends, whatever the checkout gave it.
    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(RepoRoot(), relative.Replace('\\', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }
}
