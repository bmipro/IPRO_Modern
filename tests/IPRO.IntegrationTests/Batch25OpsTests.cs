using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using IPRO.Business.Services;
using IPRO.DataAccess;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 25, group D: the operator scripts, the release documents and the local-development
// documents. None of these is compiled, and a workflow or a script gets no other automated check short of a real
// release or a real certificate, so each fix is pinned here by the text that carries it (the DeployWorkflowTests
// way). Findings: O01-04, O01-09, O01-10, O01-11, O01-12, O01-13, O01-14, O01-18, O01-20, O01-21, O02-11, O02-13,
// O02-17, O02-18, and the backup sentence of TODO 737 (18).
public class Batch25OpsTests
{
    private const string WebRelease = @".github\workflows\main_ipro-prod-web.yml";
    private const string AdminRelease = @".github\workflows\main_ipro-prod-admin.yml";

    // ---- O01-09: the release guards are the approval gate, and nothing pinned them ---------------------------

    [Theory]
    [InlineData(WebRelease)]
    [InlineData(AdminRelease)]
    public void A_production_release_starts_only_by_hand_never_by_a_push(string file)
    {
        var triggers = TopLevelTriggers(Read(file));
        Assert.Equal(new[] { "workflow_dispatch:" }, triggers.ToArray());
    }

    [Theory]
    [InlineData(WebRelease, "https://ipro-staging-web-fqh6htg8a8h7cqd5.canadaeast-01.azurewebsites.net/health/version")]
    [InlineData(AdminRelease, "https://ipro-staging-admin-h7dtcrc2dncdbahk.canadaeast-01.azurewebsites.net/health/version")]
    public void A_release_refuses_a_commit_that_is_not_a_full_sha_on_main_that_staging_serves(string file, string stagingVersion)
    {
        var yml = Read(file);

        // The typed value reaches the shell only as a variable, and must be 40 hex characters.
        Assert.Contains("RELEASE_SHA: ${{ inputs.sha }}", yml);
        Assert.Contains("echo \"$sha\" | grep -Eq '^[0-9a-f]{40}$' || { echo \"::error::give the full 40-character SHA\"; exit 1; }", yml);
        // On main: the whole history is fetched, or merge-base has nothing to compare with.
        Assert.Contains("fetch-depth: 0", yml);
        Assert.Contains("git merge-base --is-ancestor \"$sha\" origin/main || { echo \"::error::$sha is not on main\"; exit 1; }", yml);
        // Staging serves exactly this commit, read from this app's own staging copy.
        Assert.Contains("serving=$(curl -fsS --max-time 10 '" + stagingVersion + "' 2>/dev/null || echo '')", yml);
        Assert.Contains("[ \"$serving\" = \"$sha\" ] || { echo \"::error::staging serves '${serving:-nothing}', not $sha: deploy it to staging and check it there first\"; exit 1; }", yml);
        // Decision 27: a passed Tests run on GitHub for this commit.
        Assert.Contains("actions/workflows/tests.yml/runs?head_sha=$RELEASE_SHA&status=success", yml);
        Assert.Contains("[ \"${passed:-0}\" -gt 0 ] || { echo \"::error::$RELEASE_SHA has no passed run of the Tests workflow on GitHub", yml);

        // The guards run before anything is built or deployed.
        var guard = yml.IndexOf("git merge-base --is-ancestor", StringComparison.Ordinal);
        Assert.True(guard < yml.IndexOf("dotnet publish", StringComparison.Ordinal), "the guard must run before the build");
        Assert.True(guard < yml.IndexOf("azure/login@", StringComparison.Ordinal), "the guard must run before Azure is signed in to");
    }

    [Theory]
    [InlineData(WebRelease)]
    [InlineData(AdminRelease)]
    public void The_job_that_deploys_production_waits_for_approval_in_the_production_environment(string file)
    {
        var yml = Read(file);
        var deployAt = yml.IndexOf("\n  deploy:\n", StringComparison.Ordinal);
        Assert.True(deployAt > 0, "no deploy job");
        var build = yml.Substring(0, deployAt);
        var deploy = yml.Substring(deployAt);

        Assert.Contains("\n    needs: build\n", deploy);
        Assert.Contains("\n    environment: production\n", deploy);
        // Only the approved job may get a token that can sign in to Azure.
        Assert.DoesNotContain("id-token: write", build);
        Assert.DoesNotContain("azure/login@", build);
        Assert.Contains("id-token: write", deploy);
        Assert.Contains("azure/login@", deploy);
    }

    [Fact]
    public void A_push_to_main_reaches_staging_and_the_tests_but_never_the_production_apps()
    {
        var staging = Read(@".github\workflows\staging.yml");
        Assert.Contains("push:", TopLevelTriggers(staging));
        Assert.DoesNotContain("ipro-prod-web", staging);
        Assert.DoesNotContain("ipro-prod-admin", staging);
        Assert.DoesNotContain("AZUREAPPSERVICE_CLIENTID", staging);    // production's deploy identity
        Assert.DoesNotContain("environment: production", staging);

        var tests = Read(@".github\workflows\tests.yml");
        Assert.DoesNotContain("id-token: write", tests);
        Assert.DoesNotContain("azure/login@", tests);
    }

    // ---- O02-17, O02-11, O01-04: the release documents say what the workflows do --------------------------------

    [Fact]
    public void The_release_checklist_says_a_push_deploys_staging_and_production_is_the_owners_approved_release()
    {
        var doc = Read(@"DOCS\14_BACKUP_AND_RELEASE_CHECKLIST.md");
        Assert.DoesNotContain("deploys straight to production via GitHub Actions", doc);
        Assert.DoesNotContain("this triggers two independent GitHub Actions workflows, one per app", doc);
        Assert.Contains("**A push to `main` deploys STAGING only.**", doc);
        Assert.Contains("**Run workflow** -> paste the full SHA", doc);
        Assert.Contains("the commit has a passed \"Tests\" run on GitHub", doc);
        Assert.Contains("**the owner's approval in the \"production\" environment**", doc);
        Assert.Contains("`https://app.iproadvisers.com/health/version`", doc);
        Assert.Contains("`https://admin.iproadvisers.com/health/version`", doc);
        Assert.Contains("**Production PayPal is live**", doc);

        // O01-04: the way back is written down, and it says what the guard refuses (the workflow's own check).
        Assert.Contains("### The way back after a bad release (O01-04)", doc);
        Assert.Contains("is refused while staging\nserves the newer commit", doc);
        Assert.Contains("**Re-run all jobs**", doc);
        Assert.Contains("[ \"$serving\" = \"$sha\" ] ||", Read(WebRelease));

        // Review D-3: "A Recent Change Is Not Visible" in the troubleshooting guide says the same.
        var trouble = Read(@"DOCS\09_TROUBLESHOOTING.md");
        Assert.DoesNotContain("3. Confirm the correct Web or Admin workflow completed successfully.", trouble);
        Assert.Contains("1. Confirm the commit was pushed to `main`. A push deploys STAGING only (683, O02-17).", trouble);
    }

    [Fact]
    public void Invariants_rule_6_says_staging_first_and_that_production_paypal_is_live()
    {
        var doc = Read(@"DOCS\INVARIANTS.md");
        Assert.DoesNotContain("PayPal is sandbox in production", doc);
        Assert.DoesNotContain("Production currently runs PayPal in **sandbox**", doc);
        Assert.DoesNotContain("After any push to `main`, check `/health/version`", doc);
        Assert.Contains("## 6. A push deploys staging; production is the owner's release; PayPal is live in production", doc);
        Assert.Contains("**A push to `main` deploys STAGING only**", doc);
        Assert.Contains("the owner's approval in the `production`\n  environment", doc);
        Assert.Contains("**Production PayPal is LIVE: real cards, real money**", doc);
        // The workflows' header points at rule 6 for the shared queue's name: both must keep it.
        Assert.Contains("`deploy-ipro-production`", doc);
        Assert.Contains("group: deploy-ipro-production", Read(WebRelease));

        // The old reconciliation called a buyer pass on production safe "because production PayPal is sandbox".
        var old = Read(@"DOCS\AUDIT_RECONCILIATION_2026-08-17.md");
        Assert.Contains("production PayPal is sandbox mode so the pass is safe. (NO LONGER TRUE, noted 2026-12-07, 683 O02-11:", old);
    }

    // ---- TODO 737 (18): the backup runbook says a dump and a start-up schema change wait for each other --------

    [Fact]
    public void The_backup_runbook_says_a_schema_change_waits_for_a_running_dump()
    {
        var doc = Read(@"DOCS\14_BACKUP_AND_RELEASE_CHECKLIST.md");
        Assert.Contains("**A dump and a schema change wait for each other**", doc);
        Assert.Contains("metadata lock", doc);
        // The sentence quotes the statement the dump really opens with.
        Assert.Contains("`" + DatabaseDump.SnapshotStatement + "`", doc);
        Assert.Contains("**Run a dump now**", doc);
        Assert.Contains("Run a dump now</button>", Read(@"src\IPRO.Admin\Views\Backups\Index.cshtml"));
    }

    // ---- O02-18: guide 26 describes the confirmation email and its 7-day link ---------------------------------

    [Fact]
    public void Guide_26_says_the_articles_wait_for_the_visitors_confirmation_and_the_link_lasts_7_days()
    {
        var guide = Read(@"DOCS\26_DID_YOU_KNOW.md");
        Assert.DoesNotContain("is not verified before the articles are sent", guide);
        Assert.Contains("## What Happens After a Submission", guide);
        Assert.Contains("## A Note on Addresses", guide);
        Assert.Contains("**The visitor confirms first.**", guide);
        Assert.Contains("is confirmed before any article is sent", guide);

        // The guide quotes the button and the link's life as the code has them.
        Assert.Equal(7, SignupConfirmations.LinkDays);
        Assert.Contains("The confirmation link works for **7 days**", guide);
        Assert.Contains("**Yes, send me the articles**", guide);
        Assert.Contains("\"Yes, send me the articles\"", Read(@"src\IPRO.Business\Services\SignupConfirmations.cs"));
    }

    // ---- O01-14: connection strings showed length 0 and EMPTY -------------------------------------------------

    [Fact]
    public void Check_AppSettings_reads_a_connection_strings_value_as_the_text_it_is()
    {
        var code = CodeOf(@"ops\Check-AppSettings.ps1");
        Assert.Contains("Kind = \"connection string\"; Length = ([string]$c.value).Length }", code);
        Assert.DoesNotContain("$c.value.value", code);
    }

    // ---- O01-10: the desktop watchdog and the retired lego renewal ---------------------------------------------

    [Fact]
    public void The_desktop_watchdog_no_longer_sends_anyone_to_the_retired_renewal_script()
    {
        var code = CodeOf(@"ops\Check-CertExpiry.ps1");
        Assert.DoesNotContain("Renew-Certs", code);
        Assert.DoesNotContain("Renew with:", code);
        Assert.Contains("$body += \"  1. The zone's CAA record still allows digicert.com:\"", code);
        Assert.Contains("'When a managed certificate does not renew'", code);
        // Review D-3: a name issued by hand with New-AgentCert.ps1 is on the same list (ops/README.md says to add
        // it); for that one the alert must say to run that script again, not to check a managed certificate.
        Assert.Contains("$body += \"Let's Encrypt certificate): renew it by running New-AgentCert.ps1 again for that name.\"", code);
        Assert.Contains("renew it by running `New-AgentCert.ps1` again for that name", Read(@"ops\README.md"));
        Assert.Contains("## When a managed certificate does not renew", Read(@"DOCS\20_CERTIFICATES.md"));
    }

    [Fact]
    public void The_retired_renewal_script_stops_before_it_requests_anything_unless_the_override_is_given()
    {
        var code = CodeOf(@"ops\Renew-Certs.ps1");
        var stop = code.IndexOf("if (-not $Preflight -and -not $ReplaceManagedCertificate) {", StringComparison.Ordinal);
        Assert.True(stop > 0, "the retired exit is missing");
        Assert.Contains("[switch]$ReplaceManagedCertificate", code);
        var block = code.Substring(stop, code.IndexOf("$Targets = @(", StringComparison.Ordinal) - stop);
        Assert.Contains("exit 3", block);
        // The exit is inside that "if", and everything that reaches Azure or Let's Encrypt comes after it: the
        // preflight (its first az call), the renewal job, the upload and the bind.
        Assert.True(block.IndexOf("exit 3", StringComparison.Ordinal) < block.IndexOf("\n}\n", StringComparison.Ordinal), "exit 3 must be inside the retired block");
        foreach (var later in new[] { "Write-Step \"Preflight\"", "az account show", "Start-Job -ScriptBlock", "az webapp config ssl upload", "az webapp config ssl bind" })
        {
            var at = code.IndexOf(later, StringComparison.Ordinal);
            Assert.True(at > stop, "the retired exit must come before: " + later);
            Assert.Equal(-1, code.IndexOf(later, 0, stop, StringComparison.Ordinal));
        }

        var readme = Read(@"ops\README.md");
        Assert.Contains("| `Renew-Certs.ps1` | **RETIRED 2026-09-23.**", readme);
        Assert.Contains("`-ReplaceManagedCertificate`", readme);
    }

    // ---- O01-11, O01-12, O01-13: New-AgentCert.ps1 --------------------------------------------------------------

    [Fact]
    public void New_AgentCert_refuses_a_certificate_file_left_by_an_earlier_run()
    {
        var code = CodeOf(@"ops\New-AgentCert.ps1");
        var started = code.IndexOf("$requestStarted = Get-Date", StringComparison.Ordinal);
        var request = code.IndexOf("$proc.Start()", StringComparison.Ordinal);
        var stale = code.IndexOf("if ((Get-Item $pfx).LastWriteTime -lt $requestStarted) {", StringComparison.Ordinal);
        var upload = code.IndexOf("az webapp config ssl upload", StringComparison.Ordinal);
        Assert.True(started > 0 && started < request, "the start time must be taken before the request");
        Assert.True(stale > request && stale < upload, "the age check must come after the request and before the upload");
        Assert.Contains("exit 1", code.Substring(stale, upload - stale));
        // Success is the served certificate being the one uploaded, not one with the right name on it.
        Assert.Contains("if ($cert.Thumbprint -eq ([string]$thumb).Trim()) {", code);
        Assert.DoesNotContain("if ($cert.Subject -match [regex]::Escape($Domain)) {", code);
    }

    [Fact]
    public void New_AgentCert_takes_only_a_host_name_and_a_plain_address_before_anything_reaches_cmd()
    {
        var code = CodeOf(@"ops\New-AgentCert.ps1");
        var domainCheck = code.IndexOf("if ($Domain -notmatch '", StringComparison.Ordinal);
        var emailCheck = code.IndexOf("if ($Email -notmatch '", StringComparison.Ordinal);
        var cmd = code.IndexOf("cmd.exe", StringComparison.Ordinal);
        var firstAz = code.IndexOf("az ", StringComparison.Ordinal);
        Assert.True(domainCheck > 0 && domainCheck < cmd && domainCheck < firstAz, "the host-name check must come first");
        Assert.True(emailCheck > 0 && emailCheck < cmd, "the address check must come before the cmd.exe line");

        // The script's own patterns, tried the way PowerShell's -notmatch tries them (case ignored).
        var host = new Regex(PatternAfter(code, "if ($Domain -notmatch '"), RegexOptions.IgnoreCase);
        foreach (var good in new[] { "www.example.com", "example.ca", "a-b.example.co.uk", "xn--caf-dma.example.com", "www.example.xn--p1ai" })
            Assert.True(host.IsMatch(good), $"a real host name was refused: {good}");
        foreach (var bad in new[] { "www.example.com\" & calc & \"", "www.example.com&calc", "exa mple.com", "example", "-bad.example.com", "www.example.com;x", "a_b.example.com", "www.example.com|x", "www..example.com", "www.example.com\n" + "x.example.com" })
            Assert.False(host.IsMatch(bad), $"not a host name, and let through: {bad}");

        var address = new Regex(PatternAfter(code, "if ($Email -notmatch '"), RegexOptions.IgnoreCase);
        Assert.True(address.IsMatch("certificates@example.com"));
        foreach (var bad in new[] { "", "certificates", "a\"&calc&\"@example.com", "a b@example.com", "a%PATH%@example.com", "a@example.com & calc", "a@example", "a@exa mple.com" })
            Assert.False(address.IsMatch(bad), $"not a plain address, and let through: {bad}");

        // The whole name must be bound: a name inside a longer bound name is not.
        Assert.Contains("if ($boundNames -contains $Domain) {", code);
        Assert.DoesNotContain("if ($bound -match [regex]::Escape($Domain)) {", code);
    }

    [Fact]
    public void New_AgentCert_holds_nobodys_own_mailbox()
    {
        var all = Read(@"ops\New-AgentCert.ps1");
        Assert.Contains("[string]$Email = $env:IPRO_ACME_EMAIL,", all);
        Assert.DoesNotMatch(new Regex(@"\[string\]\$Email\s*=\s*""", RegexOptions.IgnoreCase), all);
        Assert.DoesNotMatch(new Regex(@"@(gmail|googlemail|yahoo|hotmail|outlook|live|msn|icloud|me|aol|protonmail|proton)\.", RegexOptions.IgnoreCase), all);
        // Every address written in the script is an example.com one.
        foreach (Match m in Regex.Matches(all, @"[A-Za-z0-9._+-]+@[A-Za-z0-9-]+\.[A-Za-z0-9.-]+"))
            Assert.EndsWith("@example.com", m.Value.TrimEnd('.'));
    }

    // ---- O01-21: the adviser's password is not a command-line argument ------------------------------------------

    [Fact]
    public void The_routing_check_takes_no_password_on_the_command_line()
    {
        var all = Read(@"ops\Test-RoutingInvariants.ps1");
        var paramEnd = all.IndexOf("\n)\n", StringComparison.Ordinal);
        Assert.True(paramEnd > 0, "no param block");
        var parameters = all.Substring(all.IndexOf("\nparam(", StringComparison.Ordinal), paramEnd - all.IndexOf("\nparam(", StringComparison.Ordinal));
        Assert.Contains("[string] $AgentUser", parameters);
        Assert.DoesNotMatch(new Regex(@"\$AgentPassword|\$Password", RegexOptions.IgnoreCase), CodeOnly(parameters));

        var code = CodeOf(@"ops\Test-RoutingInvariants.ps1");
        Assert.Contains("$AgentPassword = $env:IPRO_ROUTING_AGENT_PASSWORD", code);
        Assert.Contains("Read-Host -AsSecureString", code);
        Assert.DoesNotContain("pass -AgentUser and -AgentPassword", code);

        // Review D-5: the plain password and the typed secure string are let go right after the sign-in POST.
        var post = code.IndexOf("$post = $c.PostAsync(", StringComparison.Ordinal);
        var cleared = code.IndexOf("        $AgentPassword = $null\n        if ($typed) { $typed.Dispose(); $typed = $null }", StringComparison.Ordinal);
        var next = code.IndexOf("$dest = if ($post.Headers.Location)", StringComparison.Ordinal);
        Assert.True(post > 0 && cleared > post && cleared < next, "the password must be cleared right after the POST");
        Assert.Contains("$fields.Clear()", code.Substring(post, next - post));

        Assert.DoesNotContain("-AgentPassword", Read(@"DOCS\INVARIANTS.md"));
        // Review D-3: the troubleshooting guide no longer tells anyone to type it either.
        var trouble = Read(@"DOCS\09_TROUBLESHOOTING.md");
        Assert.DoesNotContain("now takes `-AgentUser` / `-AgentPassword`", trouble);
        Assert.Contains("there is no `-AgentPassword`", trouble);
    }

    // ---- O01-20: the comment no longer says the local MySQL matches production ----------------------------------

    [Fact]
    public void The_local_environment_script_says_production_runs_a_newer_mysql_than_the_local_one()
    {
        var all = Read(@"ops\Start-LocalEnv.ps1");
        Assert.DoesNotContain("(matches prod 8.0.21 major version)", all);
        Assert.Contains("production runs MySQL 8.4.9 since 2026-11-19", all);
        // The comment only: the local server the script starts is unchanged.
        Assert.Contains("$mysqld = Join-Path $mysqlBase \"mysql-8.0.44-winx64\\bin\\mysqld.exe\"", all);

        Assert.Contains("**The local database is MySQL 8.0.44; staging and production run MySQL 8.4**", Read(@"DOCS\16_LOCAL_DEV.md"));
    }

    // ---- O02-13: no password printed in the local-development documents ----------------------------------------

    [Fact]
    public void The_local_development_guide_and_the_compose_file_print_no_password()
    {
        var guide = Read(@"DOCS\16_LOCAL_DEV.md");
        var rows = guide.Split('\n').Where(l => l.StartsWith("| Database |", StringComparison.Ordinal) || l.StartsWith("| Agent portal", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, rows.Count);
        foreach (var row in rows)
            Assert.DoesNotContain("` / `", row);      // the "user / password" pair the rows used to print
        Assert.Contains("with a password you choose", rows[0]);
        Assert.Contains("**Passwords here are your own.**", guide);

        var compose = Read(@"infra\docker\docker-compose.yml");
        var passwordLines = compose.Split('\n').Where(l => !l.TrimStart().StartsWith("#", StringComparison.Ordinal)
            && l.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        Assert.Equal(4, passwordLines.Count);
        // Three places take the value from the operator's own variable and STOP when it is missing (":?"); a
        // ":-default" form would put a known password back. The health check reads the container's own variable.
        Assert.Equal(2, passwordLines.Count(l => l.Contains("${IPRO_DOCKER_DB_PASSWORD:?set IPRO_DOCKER_DB_PASSWORD}")));
        Assert.Single(passwordLines, l => l.Contains("MYSQL_ROOT_PASSWORD: ${IPRO_DOCKER_DB_ROOT_PASSWORD:?set IPRO_DOCKER_DB_ROOT_PASSWORD}"));
        Assert.Single(passwordLines, l => l.Contains("-p\\\"$$MYSQL_PASSWORD\\\""));
        Assert.DoesNotContain(":-", string.Join("\n", passwordLines));
        // MySQL answers on this PC only.
        Assert.Contains("- \"127.0.0.1:3306:3306\"", compose);
        Assert.DoesNotContain("- \"3306:3306\"", compose);
        Assert.Contains("infra/docker/.env", Read(".gitignore"));
    }

    // ---- O01-18: the browser smoke suite ---------------------------------------------------------------------

    [Fact]
    public void The_browser_smoke_suite_names_its_host_every_time_and_opens_the_real_sign_in_page()
    {
        var config = Read(@"e2e\playwright.config.ts");
        Assert.DoesNotContain("azurewebsites.net", config);
        Assert.DoesNotContain("iproadvisers.com", config);
        Assert.Contains("const baseURL = (process.env.IPRO_BASE_URL || '').trim();", config);
        Assert.Contains("if (!baseURL) {\n  throw new Error(", config);
        Assert.Contains("    baseURL,\n", config);

        var smoke = Read(@"e2e\tests\smoke.spec.ts");
        var test = smoke.Substring(smoke.IndexOf("test('agent login page loads'", StringComparison.Ordinal));
        test = test.Substring(0, test.IndexOf("});", StringComparison.Ordinal));
        Assert.Contains("await page.goto('/Account/Login');", test);
        Assert.Contains("toHaveTitle(/IPRO - Agent Login/)", test);
        // What the test looks for is what the sign-in page has.
        var login = Read(@"src\IPRO.Web\Views\Account\Login.cshtml");
        Assert.Contains("<title>IPRO - Agent Login</title>", login);
        Assert.Contains("name=\"username\"", login);
        Assert.Contains("name=\"password\"", login);

        Assert.DoesNotContain("Runs against production by default", Read(@"e2e\README.md"));
    }

    // ---- harness ----------------------------------------------------------------------------------------------

    // The triggers of a workflow: the keys directly under its top-level "on:" (comment lines left out).
    private static List<string> TopLevelTriggers(string yml)
    {
        var lines = yml.Split('\n');
        var at = Array.FindIndex(lines, l => l.TrimEnd() == "on:");
        Assert.True(at >= 0, "the workflow has no plain top-level 'on:' block");
        var triggers = new List<string>();
        for (var i = at + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;
            if (!line.StartsWith(" ", StringComparison.Ordinal)) break;      // the next top-level key
            if (line.StartsWith("  ", StringComparison.Ordinal) && !line.StartsWith("   ", StringComparison.Ordinal)) triggers.Add(line.Trim());
        }
        return triggers;
    }

    // The single-quoted pattern that follows `marker` on its line in a PowerShell script.
    private static string PatternAfter(string code, string marker)
    {
        var start = code.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "not found in the script: " + marker);
        start += marker.Length;
        var lineEnd = code.IndexOf('\n', start);
        var line = code.Substring(start, lineEnd - start);
        var end = line.LastIndexOf('\'');
        Assert.True(end > 0, "the pattern is not single-quoted: " + line);
        return line.Substring(0, end);
    }

    // A PowerShell script without its comment lines (a comment may name what the code must no longer do).
    private static string CodeOf(string relative) => CodeOnly(Read(relative));

    private static string CodeOnly(string script) =>
        string.Join("\n", script.Split('\n').Where(l => !l.TrimStart().StartsWith("#", StringComparison.Ordinal)));

    // The file with \n line ends, whatever the checkout gave it.
    private static string Read(string relative) =>
        File.ReadAllText(FindRepoFile(relative)).Replace("\r\n", "\n");

    private static string FindRepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return Path.Combine(dir!, relative);
    }
}
