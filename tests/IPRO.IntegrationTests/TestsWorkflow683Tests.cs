using System;
using System.IO;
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
        Assert.Contains("dotnet test tests/IPRO.IntegrationTests --no-build", yml);
        Assert.DoesNotContain("--filter", yml);
        Assert.Contains("MYSQLD_SHA256:", yml);
        Assert.Contains("is not the expected 8.0.44 build", yml);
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

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
