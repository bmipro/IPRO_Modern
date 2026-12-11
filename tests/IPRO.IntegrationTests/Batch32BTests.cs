using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 32, writer B: the package list.
// X06-14  the three libraries that use no background-job code do not reference Hangfire.
// X06-15  the EF Core design-time packages stay on the work PC: nothing that references them gets them.
// X06-16  Hangfire 1.8.25 and EF Core 8.0.34 (patch level), exact pins kept.
// X06-12  a Moderate advisory (NU1902) stops the build too, under the same one switch.
// X06-13  the SendGrid package is gone.
public class Batch32BTests
{
    // ============================================================================================ X06-14 ==

    [Theory]
    [InlineData(@"src\IPRO.Email\IPRO.Email.csproj")]
    [InlineData(@"src\IPRO.Billing\IPRO.Billing.csproj")]
    [InlineData(@"src\IPRO.DataAccess\IPRO.DataAccess.csproj")]
    public void X0614_a_library_that_runs_no_job_does_not_reference_Hangfire(string project)
    {
        var path = Path.Combine(RepoRoot(), Native(project));
        var csproj = XDocument.Parse(File.ReadAllText(path));
        var references = csproj.Descendants("PackageReference").Select(r => (string?)r.Attribute("Include") ?? "").ToList();
        Assert.DoesNotContain(references, r => r.StartsWith("Hangfire", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("Hangfire", File.ReadAllText(path));

        // The package also brought the ASP.NET Core shared framework; the project names it itself now.
        Assert.Contains(csproj.Descendants("FrameworkReference"), f => (string?)f.Attribute("Include") == "Microsoft.AspNetCore.App");

        // And no code of the project uses a Hangfire type (comments about Hangfire's jobs, and the dump's skip of the
        // "Hangfire_" tables by name, aside).
        var usesHangfire = new Regex(@"using\s+Hangfire|\bHangfire\.[A-Za-z]|\b(AutomaticRetry|DisableConcurrentExecution|IBackgroundJobClient|IRecurringJobManager|BackgroundJob|RecurringJob|PerformContext)\b");
        foreach (var source in Sources(Path.GetDirectoryName(path)!))
        {
            var code = string.Join("\n", File.ReadAllLines(source).Select(StripLineComment));
            var match = usesHangfire.Match(code);
            Assert.False(match.Success, $"{source} uses Hangfire in code: {match.Value}");
        }
    }

    [Theory]
    [InlineData(@"src\IPRO.Scheduler\IPRO.Scheduler.csproj")]
    [InlineData(@"src\IPRO.Web\IPRO.Web.csproj")]
    [InlineData(@"src\IPRO.Admin\IPRO.Admin.csproj")]
    public void X0614_the_projects_that_run_jobs_keep_their_own_Hangfire_references(string project)
    {
        var csproj = XDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), Native(project))));
        var references = csproj.Descendants("PackageReference").Select(r => (string?)r.Attribute("Include")).ToList();
        Assert.Contains("Hangfire.Core", references);
        Assert.Contains("Hangfire.AspNetCore", references);
    }

    // ============================================================================================ X06-15 ==

    [Fact]
    public void X0615_every_EF_Core_design_time_reference_is_private_to_its_project()
    {
        var found = 0;
        foreach (var project in Projects())
        {
            var csproj = XDocument.Parse(File.ReadAllText(project));
            foreach (var reference in csproj.Descendants("PackageReference"))
            {
                var include = (string?)reference.Attribute("Include");
                if (include != "Microsoft.EntityFrameworkCore.Tools" && include != "Microsoft.EntityFrameworkCore.Design") continue;
                found++;
                var privateAssets = (string?)reference.Attribute("PrivateAssets") ?? reference.Element("PrivateAssets")?.Value;
                Assert.True(string.Equals(privateAssets, "all", StringComparison.OrdinalIgnoreCase), $"{project}: {include} has no PrivateAssets=\"all\"");
            }
        }
        Assert.True(found >= 2, "the Tools (IPRO.DataAccess) and Design (IPRO.Admin) references were not found");
    }

    [Fact]
    public void X0615_the_design_time_packages_do_not_reach_a_project_that_references_them()
    {
        // This test project references IPRO.DataAccess, IPRO.Web and IPRO.Admin: its dependency file is the
        // apps' graph seen from outside. It is written fresh by every build.
        var deps = Path.Combine(AppContext.BaseDirectory, typeof(Batch32BTests).Assembly.GetName().Name + ".deps.json");
        Assert.True(File.Exists(deps), deps);
        var text = File.ReadAllText(deps);
        Assert.Contains("\"Microsoft.EntityFrameworkCore.Relational/", text);   // the file is the one expected
        Assert.DoesNotContain("\"Microsoft.EntityFrameworkCore.Design/", text);
        Assert.DoesNotContain("\"Microsoft.EntityFrameworkCore.Tools/", text);
        Assert.DoesNotContain("\"Mono.TextTemplating/", text);
        // X06-13: nor the SendGrid package.
        Assert.DoesNotContain("\"SendGrid/", text);
    }

    // ============================================================================================ X06-16 ==

    [Fact]
    public void X0616_Hangfire_and_EF_Core_are_pinned_exactly_at_their_patch_releases()
    {
        var pins = Pins();
        Assert.Equal("[1.8.25]", pins["Hangfire.AspNetCore"]);
        Assert.Equal("[1.8.25]", pins["Hangfire.Core"]);
        foreach (var ef in new[] { "Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Relational", "Microsoft.EntityFrameworkCore.Design", "Microsoft.EntityFrameworkCore.Tools" })
            Assert.Equal("[8.0.34]", pins[ef]);
        // Pomelo stays on the release whose EF Core range ([8.0.13, 8.0.999]) takes 8.0.34; the job storage stays too.
        Assert.Equal("[8.0.3]", pins["Pomelo.EntityFrameworkCore.MySql"]);
        Assert.Equal("[2.1.0-beta]", pins["Hangfire.Storage.MySql"]);
    }

    [Fact]
    public void X0616_the_libraries_in_use_are_the_pinned_ones()
    {
        Assert.True(Release(typeof(Microsoft.EntityFrameworkCore.DbContext).Assembly) >= new Version(8, 0, 34), "EF Core is before 8.0.34");
        Assert.True(Release(typeof(Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions).Assembly) >= new Version(8, 0, 34), "EF Core Relational is before 8.0.34");
        Assert.True(Release(typeof(Hangfire.BackgroundJob).Assembly) >= new Version(1, 8, 25), "Hangfire.Core is before 1.8.25");
        // Still the EF Core 8 line (Pomelo has no EF Core 10 release).
        Assert.Equal(8, Release(typeof(Microsoft.EntityFrameworkCore.DbContext).Assembly).Major);
    }

    // ============================================================================================ X06-12 ==

    [Fact]
    public void X0612_a_moderate_advisory_fails_the_build_under_the_same_one_switch()
    {
        var props = XDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Directory.Build.props")));
        var groups = props.Root!.Elements("PropertyGroup").ToList();
        var failing = groups.Single(g => (string?)g.Attribute("Condition") == "'$(IproFailOnVulnerablePackage)' == 'true'");
        var codes = failing.Element("WarningsAsErrors")!.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains("$(WarningsAsErrors)", codes);   // what was already an error stays one
        Assert.Contains("NU1902", codes);                // Moderate
        Assert.Contains("NU1903", codes);                // High
        Assert.Contains("NU1904", codes);                // Critical
        Assert.DoesNotContain("NU1901", codes);          // Low still only warns
        // Nowhere else is an advisory made an error, so the one switch turns all three back into warnings.
        foreach (var other in groups.Where(g => g != failing))
            Assert.Null(other.Element("WarningsAsErrors"));
    }

    // ============================================================================================ X06-13 ==

    [Fact]
    public void X0613_the_SendGrid_package_is_referenced_nowhere()
    {
        Assert.DoesNotContain("SendGrid", Pins().Keys);
        foreach (var project in Projects())
        {
            var csproj = XDocument.Parse(File.ReadAllText(project));
            Assert.DoesNotContain(csproj.Descendants("PackageReference"), r => string.Equals((string?)r.Attribute("Include"), "SendGrid", StringComparison.OrdinalIgnoreCase));
        }
        foreach (var source in Sources(Path.Combine(RepoRoot(), "src")))
        {
            var code = File.ReadAllText(source);
            Assert.False(code.Contains("using SendGrid", StringComparison.Ordinal) || code.Contains("SendGrid.Helpers", StringComparison.Ordinal), $"{source} uses the SendGrid package");
        }
    }

    // ---------------------------------------------------------------- helpers

    private static Version Release(Assembly assembly)
    {
        // The informational version carries the release ("8.0.34+<commit>"); the file version is the fallback.
        var text = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var match = Regex.Match(text ?? "", @"^(\d+)\.(\d+)\.(\d+)");
        if (match.Success)
            return new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value));
        var file = System.Diagnostics.FileVersionInfo.GetVersionInfo(assembly.Location);
        return new Version(file.FileMajorPart, file.FileMinorPart, file.FileBuildPart);
    }

    private static Dictionary<string, string> Pins()
    {
        var props = XDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Directory.Packages.props")));
        return props.Descendants("PackageVersion").ToDictionary(p => (string)p.Attribute("Include")!, p => (string)p.Attribute("Version")!);
    }

    private static IEnumerable<string> Projects() =>
        new[] { "src", "tests" }
            .SelectMany(folder => Directory.GetFiles(Path.Combine(RepoRoot(), folder), "*.csproj", SearchOption.AllDirectories))
            .Where(NotBuildOutput);

    private static IEnumerable<string> Sources(string folder) =>
        Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Where(NotBuildOutput);

    private static string StripLineComment(string line)
    {
        var at = line.IndexOf("//", StringComparison.Ordinal);
        return at < 0 ? line : line.Substring(0, at);
    }

    private static bool NotBuildOutput(string path) =>
        !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
        && !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
        && !path.Contains(Path.DirectorySeparatorChar + "publish" + Path.DirectorySeparatorChar);

    private static string Native(string relative) => relative.Replace('\\', Path.DirectorySeparatorChar);

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }
}
