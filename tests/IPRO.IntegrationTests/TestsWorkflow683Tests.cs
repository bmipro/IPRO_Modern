using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 O01-03 (the owner's decision 27, 2026-12-02): the whole test suite runs on GitHub for every push to main
// (tests.yml), staging does not wait for it, and both production release workflows refuse a commit whose run of
// that workflow did not succeed. A workflow change gets no other automated check short of a real run.
public class TestsWorkflow683Tests
{
    [Fact]
    public void Every_push_to_main_runs_the_whole_test_suite_on_GitHub()
    {
        var yml = Read(@".github\workflows\tests.yml");
        Assert.Contains("on:\n  push:\n    branches:\n      - main\n", Lf(yml));
        Assert.Contains("runs-on: windows-latest", yml);
        // In parts since 2026-12-17 (one piece passed GitHub's 3-hour limit). The number of parts is the matrix's own.
        Assert.Contains("        part: [1, 2, 3, 4]\n", Lf(yml));
        Assert.Contains("run: ./ops/Run-TestPart.ps1 -Part ${{ matrix.part }} -Parts ${{ strategy.job-total }}\n", Lf(yml));
        Assert.Contains("fail-fast: false", yml);
        Assert.DoesNotContain("--filter", yml);
        Assert.DoesNotContain("continue-on-error", yml);
        Assert.Contains("MYSQLD_SHA256:", yml);
        Assert.Contains("is not the expected 8.0.44 build", yml);
    }

    // The parts together must be the whole suite: a class no part runs would be released untested.
    [Fact]
    public void The_parts_together_are_every_test_class_exactly_once()
    {
        var listing = new List<string> { "The following Tests are available:" };
        var classes = new List<string>();
        for (var c = 0; c < 23; c++)
        {
            classes.Add($"IPRO.IntegrationTests.Sample{c}Tests");
            for (var t = 0; t <= c % 7; t++)
                listing.Add($"    {classes[c]}.Case(address: \"a.b(c)\", n: {t})");
        }
        var parts = Enumerable.Range(1, 4).Select(p => Plan(listing, p)).ToList();
        Assert.All(parts, p => Assert.Equal(0, p.Exit));
        Assert.All(parts, p => Assert.NotEmpty(p.Classes));
        Assert.Equal(classes.OrderBy(x => x, StringComparer.Ordinal),
            parts.SelectMany(p => p.Classes).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void A_test_the_parts_cannot_place_stops_the_run()
    {
        var plan = Plan(new List<string> { "    IPRO.IntegrationTests.SampleTests.One", "    Elsewhere.OtherTests.Two" }, 1, 1);
        Assert.Equal(1, plan.Exit);
        Assert.Contains("not a test name: Elsewhere.OtherTests.Two", plan.Output);
        Assert.Equal(1, Plan(new List<string> { "No test is available" }, 1, 1).Exit);
    }

    [Fact]
    public void A_part_succeeds_only_when_every_test_listed_for_it_passed()
    {
        var script = Read(@"ops\Run-TestPart.ps1");
        Assert.Contains("if ($testExit -ne 0) { Write-Host \"::error::part $Part failed\"; exit $testExit }", script);
        Assert.Contains("if ($passed -ne $expected) {", script);
    }

    private static (int Exit, string Output, List<string> Classes) Plan(List<string> listing, int part, int parts = 4)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(file, listing);
            var start = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(Root(), "ops", "Run-TestPart.ps1"),
                         "-Part", part.ToString(), "-Parts", parts.ToString(), "-ListFile", file, "-PlanOnly" })
                start.ArgumentList.Add(a);
            using var run = Process.Start(start)!;
            var errors = run.StandardError.ReadToEndAsync();
            var output = run.StandardOutput.ReadToEnd();
            run.WaitForExit();
            return (run.ExitCode, output + errors.Result, Lf(output).Split('\n').Where(l => l.StartsWith("IPRO.", StringComparison.Ordinal)).ToList());
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Staging_does_not_wait_for_the_tests()
    {
        var yml = Read(@".github\workflows\staging.yml");
        Assert.DoesNotContain("tests.yml", yml);
        Assert.DoesNotContain("workflow_run", yml);
    }

    [Theory]
    [InlineData(@".github\workflows\main_ipro-prod-web.yml")]
    [InlineData(@".github\workflows\main_ipro-prod-admin.yml")]
    public void A_production_release_refuses_a_commit_that_did_not_pass_the_tests_on_GitHub(string file)
    {
        var yml = Lf(Read(file));
        var build = yml.Substring(yml.IndexOf("  build:\n", StringComparison.Ordinal));
        build = build.Substring(0, build.IndexOf("\n  deploy:\n", StringComparison.Ordinal));
        Assert.Contains("    permissions:\n      contents: read\n      actions: read\n", build);
        var guard = build.IndexOf("- name: The commit passed the tests on GitHub", StringComparison.Ordinal);
        Assert.True(guard > 0, "the guard step is missing from the build job");
        Assert.True(guard > build.IndexOf("- name: The commit is on main and is what staging serves", StringComparison.Ordinal),
            "the guard must run after the SHA is checked");
        Assert.True(guard < build.IndexOf("- name: Set up .NET Core", StringComparison.Ordinal),
            "the guard must run before anything is built");
        var step = build.Substring(guard, build.IndexOf("- name: Set up .NET Core", StringComparison.Ordinal) - guard);
        Assert.Contains("GH_TOKEN: ${{ github.token }}", step);
        Assert.Contains("actions/workflows/tests.yml/runs?head_sha=$RELEASE_SHA&status=success", step);
        Assert.Contains("[ \"${passed:-0}\" -gt 0 ] || {", step);
        Assert.Contains("exit 1; }", step);
        // A rollback to a commit from before tests.yml existed is released with a warning, never refused (the review).
        var allow = step.IndexOf("if ! git cat-file -e \"$RELEASE_SHA:.github/workflows/tests.yml\" 2>/dev/null; then", StringComparison.Ordinal);
        Assert.True(allow > 0 && allow < step.IndexOf("passed=$(gh api", StringComparison.Ordinal), "the rollback allowance must come before the query");
        Assert.Contains("released without one\"; exit 0; fi", step);
        Assert.Contains("press Re-run jobs", step);
    }

    private static string Lf(string s) => s.Replace("\r\n", "\n");

    private static string Read(string relative) => File.ReadAllText(Path.Combine(Root(), relative));

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }
}
