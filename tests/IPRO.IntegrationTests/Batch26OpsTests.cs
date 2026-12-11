using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 26, group C: the release workflows, the build settings and the operator scripts.
// None of these is compiled, and a workflow or a certificate script gets no other automated check short of a real
// release or a real certificate, so each fix is pinned here by the text that carries it (the DeployWorkflowTests
// and Batch25OpsTests way). Findings: O01-05, O01-06, O01-07, O01-16, O01-17, O01-19, the O02-12 remainder and the
// O02-14 passages of DOCS/20; TODO 738 (10) and (18); the watchdog's hour in DOCS/20.
public class Batch26OpsTests
{
    private const string AgentCert = @"ops\New-AgentCert.ps1";
    private const string RenewCerts = @"ops\Renew-Certs.ps1";
    private const string OpsReadme = @"ops\README.md";
    private const string CertificatesDoc = @"DOCS\20_CERTIFICATES.md";

    // ---- O01-05: every Action is the commit that was read, not a tag its owner can move -------------------------

    [Fact]
    public void Every_action_in_every_workflow_is_pinned_to_a_full_commit_with_its_version_beside_it()
    {
        var pinned = new Regex(@"^\s*(- )?uses: [\w.-]+/[\w.-]+@[0-9a-f]{40} # v\d+\.\d+\.\d+$");
        var seen = 0;
        foreach (var (name, yml) in Workflows())
        {
            foreach (var line in yml.Split('\n'))
            {
                var text = line.TrimStart();
                if (!text.StartsWith("uses:", StringComparison.Ordinal) && !text.StartsWith("- uses:", StringComparison.Ordinal)) continue;
                seen++;
                Assert.True(pinned.IsMatch(line), $"{name}: an Action must be named by its 40-character commit, with the version as a comment: {line.Trim()}");
            }
        }
        // Four workflows, 23 steps that use an Action on 2026-12-07. Fewer than 20 means the reader looked in the wrong place.
        Assert.True(seen >= 20, $"only {seen} 'uses:' lines were found");
    }

    // ---- O01-07: a Dependabot request is a branch and a pull request, and neither may start a workflow -----------

    [Fact]
    public void No_workflow_starts_on_a_pull_request()
    {
        foreach (var (name, yml) in Workflows())
        {
            foreach (var line in yml.Split('\n'))
            {
                if (line.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;
                // Covers pull_request and pull_request_target alike.
                Assert.False(line.Contains("pull_request", StringComparison.Ordinal), $"{name}: a pull request (a Dependabot one included) must never start a workflow: {line.Trim()}");
            }
        }
    }

    // ---- O01-06: one named SDK, the same on the work PC, in the Tests run, on staging and in a release -----------

    [Fact]
    public void Every_workflow_takes_the_SDK_from_global_json_and_global_json_names_one_SDK_band()
    {
        var count = 0;
        foreach (var (name, yml) in Workflows())
        {
            count++;
            Assert.DoesNotContain("dotnet-version:", yml);
            var setup = yml.IndexOf("uses: actions/setup-dotnet@", StringComparison.Ordinal);
            Assert.True(setup > 0, $"{name}: the setup-dotnet step is missing");
            Assert.Equal(setup, yml.LastIndexOf("uses: actions/setup-dotnet@", StringComparison.Ordinal));
            // The two lines right after the step's "uses:" line.
            var after = yml.Substring(yml.IndexOf('\n', setup) + 1).Split('\n');
            Assert.Equal("        with:", after[0]);
            Assert.Equal("          global-json-file: global.json", after[1]);
            // The file is read from the checkout, so the checkout comes first.
            Assert.True(yml.IndexOf("uses: actions/checkout@", StringComparison.Ordinal) < setup, $"{name}: the checkout must come before setup-dotnet reads global.json");
        }
        Assert.True(count >= 4, $"only {count} workflow files were found");

        using var json = JsonDocument.Parse(Read("global.json"));
        var sdk = json.RootElement.GetProperty("sdk");
        // latestPatch: setup-dotnet installs exactly this version, and a build may move up by a patch only.
        // With latestFeature the Action installed the newest 10.0 of the day, whatever global.json said.
        Assert.Equal("latestPatch", sdk.GetProperty("rollForward").GetString());
        Assert.Matches(@"^10\.0\.[1-9]\d\d$", sdk.GetProperty("version").GetString()!);
    }

    // ---- O01-07: a package with a known High or Critical advisory stops the build -------------------------------

    [Fact]
    public void A_known_vulnerable_package_fails_the_build_unless_the_one_switch_is_set()
    {
        var props = XDocument.Parse(Read("Directory.Build.props"));
        var groups = props.Root!.Elements("PropertyGroup").ToList();
        Assert.Equal(2, groups.Count);

        var always = groups[0];
        Assert.Null(always.Attribute("Condition"));
        Assert.Equal("true", always.Element("NuGetAudit")!.Value);
        Assert.Equal("all", always.Element("NuGetAuditMode")!.Value);       // packages pulled in by other packages too
        Assert.Equal("low", always.Element("NuGetAuditLevel")!.Value);
        // The switch is true unless something outside sets it.
        var flag = always.Element("IproFailOnVulnerablePackage")!;
        Assert.Equal("true", flag.Value);
        Assert.Equal("'$(IproFailOnVulnerablePackage)' == ''", flag.Attribute("Condition")!.Value);

        var failing = groups[1];
        Assert.Equal("'$(IproFailOnVulnerablePackage)' == 'true'", failing.Attribute("Condition")!.Value);
        // NU1902 = Moderate (X06-12), NU1903 = High, NU1904 = Critical. What was already an error (the SDK's own NU1605) is kept.
        Assert.Equal("$(WarningsAsErrors);NU1902;NU1903;NU1904", failing.Element("WarningsAsErrors")!.Value);
    }

    // Review C-1: the advisory list is read at every build. A commit that passed Tests in the morning must still be
    // releasable, and a rollback must still build, when an advisory lands in the afternoon.
    [Fact]
    public void A_production_release_is_not_stopped_by_a_new_advisory_while_tests_and_staging_stay_strict()
    {
        var count = 0;
        foreach (var (name, yml) in Workflows())
        {
            count++;
            var production = name.StartsWith("main_ipro-prod-", StringComparison.Ordinal);
            if (!production)
            {
                Assert.False(yml.Contains("IproFailOnVulnerablePackage", StringComparison.Ordinal), $"{name}: the Tests run and the staging build must stay strict about vulnerable packages");
                continue;
            }
            // On the build job (before its steps), so restore, build and publish all see it; once per file.
            var build = yml.Substring(0, yml.IndexOf("\n  deploy:\n", StringComparison.Ordinal));
            Assert.Contains("\n    env:\n      IproFailOnVulnerablePackage: 'false'\n    steps:\n", build);
            Assert.True(build.IndexOf("IproFailOnVulnerablePackage: 'false'", StringComparison.Ordinal) < build.IndexOf("dotnet restore IPRO.sln", StringComparison.Ordinal));
            Assert.Single(Regex.Matches(yml, "IproFailOnVulnerablePackage: "));
        }
        Assert.True(count >= 4);
        Assert.Contains(Workflows(), w => w.Name == "main_ipro-prod-web.yml");
        Assert.Contains(Workflows(), w => w.Name == "main_ipro-prod-admin.yml");

        var checklist = Read(@"DOCS\14_BACKUP_AND_RELEASE_CHECKLIST.md");
        Assert.Contains("stops at restore with NU1902, NU1903 or NU1904", checklist);
        Assert.Contains("pin the fixed version of the\npackage named in the error in `Directory.Packages.props`", checklist);
        Assert.Contains("`dotnet build IPRO.sln -p:IproFailOnVulnerablePackage=false`", checklist);
    }

    [Fact]
    public void Dependabot_watches_the_actions_and_the_packages_and_asks_for_no_routine_package_change()
    {
        var yml = Read(@".github\dependabot.yml");
        Assert.Contains("version: 2\n", yml);
        Assert.Contains("  - package-ecosystem: \"github-actions\"\n    directory: \"/\"\n", yml);
        var nuget = yml.IndexOf("  - package-ecosystem: \"nuget\"\n    directory: \"/\"\n", StringComparison.Ordinal);
        Assert.True(nuget > 0, "the nuget entry is missing");
        // Limit 0: security requests only. The versions in Directory.Packages.props are exact on purpose.
        Assert.Contains("    open-pull-requests-limit: 0\n", yml.Substring(nuget));
        // Review C-5: the comment says what the entry needs before it does anything.
        Assert.Contains("\"Dependabot alerts\" and \"Dependabot security updates\"", yml.Substring(0, nuget));
        Assert.DoesNotContain("Security updates still open a request when an advisory lands.", yml);
        // Review C-6: a new major version of an Action is not proposed (it is its own change).
        Assert.Contains("    ignore:\n      - dependency-name: \"*\"\n        update-types: [\"version-update:semver-major\"]\n", yml.Substring(0, nuget));
    }

    // ---- O01-16, O01-17: the unbuildable compose stack is gone; secrets files are ignored wherever they land ------

    [Fact]
    public void The_compose_stack_stays_deleted_and_secrets_files_are_ignored_in_every_folder()
    {
        var root = RepoRoot();
        Assert.False(Directory.Exists(Path.Combine(root, "infra", "docker")), "infra/docker is back: its Dockerfile could not build and copied a developer's settings file into the image");
        Assert.False(File.Exists(Path.Combine(root, "docker-compose.yml")));

        var ignored = Read(".gitignore").Split('\n').Select(l => l.TrimEnd()).ToList();
        foreach (var pattern in new[] { ".env", "*.env", "*.pfx", "*.pem" })
            Assert.Contains(pattern, ignored);
        Assert.Contains("appsettings.Development.json", ignored);
    }

    // ---- O01-19: the tracked settings pre-approve one push, not every push --------------------------------------

    [Fact]
    public void The_tracked_agent_settings_pre_approve_only_the_plain_push_to_main()
    {
        using var json = JsonDocument.Parse(Read(@".claude\settings.json"));
        var allow = json.RootElement.GetProperty("permissions").GetProperty("allow").EnumerateArray().Select(e => e.GetString()!).ToList();
        var pushes = allow.Where(rule => rule.Contains("git push", StringComparison.OrdinalIgnoreCase)).ToList();
        // An exact rule. "Bash(git push:*)" also allowed --force, --delete, any branch and any remote.
        Assert.Equal(new[] { "Bash(git push origin main)" }, pushes.ToArray());
        Assert.DoesNotContain(allow, rule => rule is "Bash" or "Bash(*)" or "Bash(git:*)" or "Bash(git *)");
    }

    // ---- TODO 738 (18): the certificate-file password is made for one run and kept nowhere -----------------------

    [Fact]
    public void New_AgentCert_makes_a_one_time_certificate_file_password_and_reads_none_from_the_PC()
    {
        var code = CodeOf(AgentCert);
        Assert.DoesNotContain("run_app", code);
        Assert.DoesNotContain("run_admin", code);
        Assert.DoesNotContain("Select-String", code);
        Assert.DoesNotContain("Get-Content", code);

        var made = code.IndexOf("$pfxPassword = [System.BitConverter]::ToString($pfxBytes).Replace('-', '')", StringComparison.Ordinal);
        var random = code.IndexOf("[System.Security.Cryptography.RandomNumberGenerator]::Create()", StringComparison.Ordinal);
        var request = code.IndexOf("$proc.Start()", StringComparison.Ordinal);
        Assert.True(random > 0 && random < made && made < request, "the password must be made from the system's random generator before the request starts");
        Assert.Contains("$pfxBytes = New-Object byte[] 24", code);       // 192 bits
        // Only after the preflight passed, and never before the host-name and address checks.
        Assert.True(code.IndexOf("Preflight FAILED", StringComparison.Ordinal) < made);
        Assert.True(code.IndexOf("if ($Email -notmatch '", StringComparison.Ordinal) < made);

        // It is never shown and never written: the variable is on these six lines and no other (made, checked,
        // put on lego's command line, given to the Azure upload, masked out of az's error text, forgotten). A new
        // line that prints or saves it fails here.
        var holding = code.Split('\n').Where(l => l.Contains("$pfxPassword", StringComparison.Ordinal)).Select(l => l.Trim()).ToArray();
        Assert.Equal(new[]
        {
            "$pfxPassword = [System.BitConverter]::ToString($pfxBytes).Replace('-', '')",
            "if ($pfxPassword -notmatch '^[0-9A-F]{48}$') {",
            "\" --path .\\certs --pfx --pfx.password `\"$pfxPassword`\" 2>&1\"",
            "$uploadOut = az webapp config ssl upload --certificate-file $pfx --certificate-password $pfxPassword `",
            "@($uploadOut | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] }) | ForEach-Object { \"        az: \" + ([string]$_).Replace($pfxPassword, '<the one-time password>') }",
            "$pfxPassword = $null",
        }, holding);
        // The command line that carries it goes to the process and nowhere else.
        var carrying = code.Split('\n').Where(l => l.Contains("$inner", StringComparison.Ordinal)).Select(l => l.Trim()).ToArray();
        Assert.Equal(3, carrying.Length);
        Assert.StartsWith("$inner = '", carrying[0]);
        Assert.Equal("$psi.Arguments = '/c \"' + $inner + '\"'", carrying[1]);
        // Review C-7: and it is not kept in memory once lego has ended.
        Assert.Equal("$inner = $null; $psi.Arguments = $null", carrying[2]);
        Assert.True(code.IndexOf("$proc.WaitForExit()\n$inner = $null; $psi.Arguments = $null\n", StringComparison.Ordinal) > request);
    }

    // Review C-2: one failed upload must not throw the new certificate away, and az's own words are shown.
    [Fact]
    public void New_AgentCert_tries_the_upload_three_times_and_shows_what_az_said_before_it_gives_up()
    {
        var code = CodeOf(AgentCert);
        var loop = code.IndexOf("for ($uploadTry = 1; $uploadTry -le 3; $uploadTry++) {", StringComparison.Ordinal);
        var upload = code.IndexOf("az webapp config ssl upload", StringComparison.Ordinal);
        var done = code.IndexOf("if ($uploadExit -eq 0 -and $thumb) { break }", StringComparison.Ordinal);
        var wait = code.IndexOf("if ($uploadTry -lt 3) { Start-Sleep -Seconds 20 }", StringComparison.Ordinal);
        var forget = code.IndexOf("$pfxPassword = $null", StringComparison.Ordinal);
        Assert.True(loop > 0 && loop < upload && upload < done && done < wait && wait < forget, "the three tries come before the password is forgotten");
        // az's error text is read, not thrown away, and the upload happens in one place only.
        Assert.Equal(upload, code.LastIndexOf("az webapp config ssl upload", StringComparison.Ordinal));
        Assert.Contains("--name $WebApp --resource-group $ResourceGroup --query thumbprint -o tsv 2>&1\n", code.Substring(upload, done - upload));
        Assert.Contains("\"  upload try $uploadTry of 3 failed (az ended with code $uploadExit)\"", code.Substring(done, wait - done));
        // The last word says what is left on the PC.
        var failed = code.Substring(code.IndexOf("if ($uploadExit -ne 0 -or -not $thumb) {", StringComparison.Ordinal));
        failed = failed.Substring(0, failed.IndexOf("exit 1", StringComparison.Ordinal));
        Assert.Contains("the upload failed three times: nothing was bound", failed);
        Assert.Contains("lego's own $Domain.crt and $Domain.key remain in $(Join-Path $LegoDir 'certs\\certificates')", failed);
    }

    [Fact]
    public void New_AgentCert_forgets_the_password_and_deletes_the_certificate_file_once_the_upload_was_tried()
    {
        var code = CodeOf(AgentCert);
        var upload = code.IndexOf("az webapp config ssl upload", StringComparison.Ordinal);
        var forget = code.IndexOf("$pfxPassword = $null", upload, StringComparison.Ordinal);
        var delete = code.IndexOf("Remove-Item $pfx -Force -ErrorAction SilentlyContinue", upload, StringComparison.Ordinal);
        var failed = code.IndexOf("if ($uploadExit -ne 0 -or -not $thumb) {", upload, StringComparison.Ordinal);
        var bind = code.IndexOf("az webapp config ssl bind", StringComparison.Ordinal);
        Assert.True(upload > 0 && forget > upload && delete > upload, "the password is forgotten and the file deleted after the upload");
        // Before the "upload failed" exit, so a failed upload leaves no file with a lost password either.
        Assert.True(forget < failed && delete < failed && failed < bind, "both must happen before the script can stop on a failed upload");
        // Azure's answer is kept before anything else runs: Remove-Item does not change $LASTEXITCODE, but the
        // check must not depend on that.
        Assert.Contains("$uploadExit = $LASTEXITCODE\n", code.Substring(upload, forget - upload));
        Assert.Contains("exit 1", code.Substring(failed, bind - failed));
    }

    [Fact]
    public void The_retired_renewal_script_hands_each_name_to_New_AgentCert_and_needs_no_script_that_holds_a_password()
    {
        var code = CodeOf(RenewCerts);
        foreach (var gone in new[] { "run_app", "run_admin", "RunScript", "ChallengeFile", "Get-PfxPassword", "Select-String", "--certificate-password", "pfx.password", "Start-Job" })
            Assert.DoesNotContain(gone, code);

        // Preflight: New-AgentCert.ps1 beside this script and an account address, both before "-Preflight" ends.
        var beside = code.IndexOf("$agentCert = Join-Path $PSScriptRoot \"New-AgentCert.ps1\"", StringComparison.Ordinal);
        var present = code.IndexOf("if (Test-Path $agentCert) {", StringComparison.Ordinal);
        var address = code.IndexOf("if ($Email -match '", StringComparison.Ordinal);
        var preflightEnds = code.IndexOf("if ($fail) { Write-Output \"`nPreflight FAILED", StringComparison.Ordinal);
        Assert.True(beside > 0 && beside < present && present < preflightEnds, "the preflight must check that New-AgentCert.ps1 is there");
        Assert.True(address > 0 && address < preflightEnds, "the preflight must check the account address");
        Assert.Contains("[string]$Email = $env:IPRO_ACME_EMAIL", code);
        Assert.DoesNotMatch(new Regex(@"\[string\]\$Email\s*=\s*"""), code);

        // One child PowerShell per name; when it fails, nothing more is done for that name.
        var call = code.IndexOf("& powershell -NoProfile -ExecutionPolicy Bypass -File $agentCert -Domain $t.Domain -WebApp $t.WebApp -ResourceGroup $t.ResourceGroup -Email $Email\n", StringComparison.Ordinal);
        Assert.True(call > preflightEnds, "New-AgentCert.ps1 is called after the preflight passed");
        Assert.True(call > code.IndexOf("if ($Preflight) { exit 0 }", StringComparison.Ordinal), "-Preflight must end before anything is requested");
        var afterCall = code.Substring(call);
        var failedAt = afterCall.IndexOf("if ($LASTEXITCODE -ne 0) {", StringComparison.Ordinal);
        Assert.True(failedAt > 0 && failedAt < afterCall.IndexOf("continue", StringComparison.Ordinal));
        Assert.True(afterCall.IndexOf("continue", StringComparison.Ordinal) < afterCall.IndexOf("DONE", StringComparison.Ordinal), "a failed name must not be reported as done");
    }

    // ---- O02-12 remainder: no real domain in the two operator files ----------------------------------------------

    [Theory]
    [InlineData(AgentCert)]
    [InlineData(OpsReadme)]
    public void The_certificate_script_and_the_operator_readme_name_only_example_domains(string relative)
    {
        // The guard describes the shape (a host name outside the invented ones); naming the real ones would publish them.
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "example.com", "www.example.com", "example.test", "www.example.test", "their-domain.ca", "www.their-domain.ca",
            "azurewebsites.net", "System.Net",       // Microsoft's own address; a .NET namespace
        };
        var text = Read(relative);
        var names = Regex.Matches(text, @"\b(?:[a-z0-9-]+\.)+(?:com|ca|net|org|io|test)\b", RegexOptions.IgnoreCase).Select(m => m.Value).Distinct().ToList();
        Assert.Contains(names, n => n.EndsWith("example.test", StringComparison.OrdinalIgnoreCase));
        foreach (var name in names)
            Assert.True(allowed.Contains(name), $"{relative} names {name}: use www.example.test (an adviser's or the owner's real domain does not belong in a public file)");
    }

    // ---- DOCS/20 and ops/README.md say what is true today -------------------------------------------------------

    [Fact]
    public void The_certificates_document_gives_the_watchdogs_real_hour_and_no_secrets_end_date_or_password_place()
    {
        var doc = Read(CertificatesDoc);
        Assert.Contains("run daily at 08:00 by the scheduled task", doc);
        Assert.DoesNotContain("09:00", doc);
        Assert.Contains("The task runs only while the owner is signed in to Windows on that PC.", doc);

        // 683 (O02-14): the end date of a secret, where a password sits on a PC, a plan for a DNS-panel token.
        Assert.DoesNotMatch(new Regex(@"secret \(it ends \d{4}-\d{2}-\d{2}\)"), doc);
        Assert.Contains("identity's secret (it has an end date; the date is in the private notes)", doc);
        foreach (var gone in new[] { "run_app.ps1", "run_admin.ps1", "PFX password", "CPANEL_", "cPanel API token", "## Making the lego route unattended" })
            Assert.DoesNotContain(gone, doc);
        Assert.Contains("Each run makes its own\ncertificate-file password, uses it for that run and forgets it; no script or file on the PC holds one.", doc);

        // What other tests and the alert texts lean on is still there.
        Assert.Contains("## When a managed certificate does not renew", doc);
        Assert.Contains("## Renewing by hand with lego (retired 2026-09-23)", doc);
        Assert.Contains("stops with exit code 3\nunless `-ReplaceManagedCertificate` is given", doc);
        // Review C-3: the check that changes nothing needs the account address too.
        Assert.Contains("`-Preflight` still runs and changes nothing (it needs the Let's Encrypt account address too:\ngive `-Email`, or set `IPRO_ACME_EMAIL` on the PC)", doc);
        Assert.Contains("(`-Preflight` still runs; it needs `-Email` or `IPRO_ACME_EMAIL` as well, and `New-AgentCert.ps1` beside it)", Read(OpsReadme));
    }

    [Fact]
    public void The_operator_readme_says_a_script_change_must_be_copied_to_the_PC_and_how_to_check_the_task()
    {
        var readme = Read(OpsReadme);
        Assert.Contains("A change to `Check-CertExpiry.ps1`, `Renew-Certs.ps1` or `New-AgentCert.ps1` takes effect only after the file\nis copied to the maintenance PC's script folder", readme);
        Assert.Contains("The scheduled task \"IPRO Certificate Expiry Watch\" must exist on that PC", readme);
        Assert.Contains("`Get-ScheduledTask -TaskName \"IPRO Certificate Expiry Watch\" | Get-ScheduledTaskInfo`", readme);
        // The task's name in the readme is the one the certificates document gives.
        Assert.Contains("**\"IPRO Certificate Expiry Watch\"**", Read(CertificatesDoc));

        Assert.DoesNotContain("The PFX password is read at runtime", readme);
        Assert.Contains("makes its own certificate-file\npassword, uses it for that run and forgets it; no script or file on the PC holds one.", readme);
    }

    // ---- harness ----------------------------------------------------------------------------------------------

    // Every workflow file, with \n line ends.
    private static List<(string Name, string Yml)> Workflows()
    {
        var folder = Path.Combine(RepoRoot(), ".github", "workflows");
        var files = Directory.EnumerateFiles(folder).Where(f => f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.True(files.Count >= 4, $"only {files.Count} workflow files under {folder}");
        return files.Select(f => (Path.GetFileName(f), File.ReadAllText(f).Replace("\r\n", "\n"))).ToList();
    }

    // A PowerShell script without its comment lines (a comment may name what the code must no longer do).
    private static string CodeOf(string relative) =>
        string.Join("\n", Read(relative).Split('\n').Where(l => !l.TrimStart().StartsWith("#", StringComparison.Ordinal)));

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
}
