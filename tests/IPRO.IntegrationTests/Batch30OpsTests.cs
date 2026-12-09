using System;
using System.IO;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (O01-02, batch 30): SuperAdmin's release signs in to Azure as the production identity GitHub is trusted
// for, like the portal's. No release reads a publish profile (a password that never expires), and the sign-in
// is not best-effort: a release that cannot sign in deploys nothing.
public class Batch30OpsTests
{
    private static string Read(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, relative.Replace('\\', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");
    }

    private static string DeployJob(string file)
    {
        var yml = Read(file);
        return yml.Substring(yml.IndexOf("\n  deploy:\n", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(@".github\workflows\main_ipro-prod-web.yml", "ipro-prod-web")]
    [InlineData(@".github\workflows\main_ipro-prod-admin.yml", "ipro-prod-admin")]
    public void A_production_release_signs_in_as_the_trusted_identity_before_it_deploys(string file, string app)
    {
        var deploy = DeployJob(file);
        var login = deploy.IndexOf("uses: azure/login@", StringComparison.Ordinal);
        var push = deploy.IndexOf("uses: azure/webapps-deploy@", StringComparison.Ordinal);
        Assert.True(login > 0 && push > login, "the Azure sign-in must come before the deploy step");
        Assert.Contains("    environment: production\n", deploy);
        Assert.Contains("      id-token: write\n", deploy);
        Assert.Contains("          app-name: '" + app + "'\n", deploy);
        // The sign-in step is not allowed to fail quietly.
        var step = deploy.Substring(deploy.LastIndexOf("- name:", login, StringComparison.Ordinal), login - deploy.LastIndexOf("- name:", login, StringComparison.Ordinal));
        Assert.DoesNotContain("continue-on-error", step);
    }

    [Theory]
    [InlineData(@".github\workflows\main_ipro-prod-web.yml")]
    [InlineData(@".github\workflows\main_ipro-prod-admin.yml")]
    [InlineData(@".github\workflows\staging.yml")]
    public void No_workflow_deploys_with_a_publish_profile(string file)
    {
        var yml = Read(file);
        Assert.DoesNotContain("publish-profile:", yml);
        Assert.DoesNotContain("PUBLISHPROFILE", yml);
    }
}
