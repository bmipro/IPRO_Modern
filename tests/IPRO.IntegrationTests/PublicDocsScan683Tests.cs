using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26, O02-10): this repository is public. DOCUMENTATION_STANDARD.md said "never place passwords,
// API secrets, private keys, or live tokens in documentation", and nothing enforced it: a pasted connection string
// or a person's private email address went public with the next push. Every .md file under DOCS/, ops/ and the
// repository root is now read, and a key, token or password pattern, or a personal (consumer) email address, fails
// the test with its file and line. Addresses at example.com and iPro's own domains are fine.
// 683 (O01-01, O02-05): the old Azure template and the three root guides that ran it are gone; they defaulted to the
// live production names and their "one command" would have replaced production's settings.
// 683 (O02-06): guide 25 says what the nightly AI run sends, as AiDailyDigestJob does it.
// TODO 725 (2026-12-03): a real adviser's name and the owner's own address sat in code comments and a test, where the
// .md-only scan never looked. The scan now reads the scripts (.ps1, .sh), the workflows (.yml) and the code (.cs,
// .cshtml) as well, everywhere except tests/ and build output. The password rule stays on documents and scripts: code
// says "Password = null" and "password = Convert..." on purpose. The invented Gmail examples the code explains Gmail's
// dot and plus rules with are allowed by name.
public class PublicDocsScan683Tests
{
    private static readonly (string What, Regex Pattern)[] SecretPatterns =
    {
        ("a private key block", new Regex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----")),
        ("an AWS access key", new Regex(@"\bAKIA[0-9A-Z]{16}\b")),
        ("a Stripe live key", new Regex(@"\b[sr]k_live_[0-9A-Za-z]{8,}")),
        ("a PayPal live access token", new Regex(@"access_token\$production\$")),
        ("an Azure storage account key", new Regex(@"AccountKey=[A-Za-z0-9+/]{40,}")),
    };

    // "password=..." or "pwd=..." in any spelling (dbPassword=, Password =), the value optionally quoted.
    private static readonly Regex PasswordValue = new(@"(?:password|pwd)\s*=\s*[""']?([^;""'`\s]*)", RegexOptions.IgnoreCase);

    // A value that is plainly a stand-in: <password>, {secret}, $env:X, ***, ..., YOUR_PASSWORD, PASS, CHANGEME.
    private static readonly Regex Placeholder = new(
        @"^$|^[<{\[($%]|^[*.xX_-]+$|your|pass|changeme|placeholder|redacted|example|secret|here|xxx",
        RegexOptions.IgnoreCase);

    private static readonly Regex ConsumerEmail = new(
        @"[A-Za-z0-9._%+-]+@(?:gmail\.com|googlemail\.com|yahoo\.[a-z.]+|hotmail\.[a-z.]+|outlook\.com|live\.[a-z.]+|msn\.com|icloud\.com|me\.com|aol\.com|protonmail\.[a-z.]+|proton\.me)\b",
        RegexOptions.IgnoreCase);

    // Gmail ignores dots and anything after a plus, so these are compared that way. Invented names only.
    private static readonly HashSet<string> InventedExampleMailboxes = new(StringComparer.OrdinalIgnoreCase) { "johnsmith", "firstlast", "ab" };

    private static readonly string[] ScannedExtensions = { ".md", ".ps1", ".sh", ".yml", ".cs", ".cshtml" };
    private static readonly string[] PasswordRuleExtensions = { ".md", ".ps1", ".sh", ".yml" };

    // TODO 738 (10), batch 26: empty. ops/New-AgentCert.ps1 was left out by name while it held a person's own
    // address (TODO 725); the address went in batch 25, so the script is read like every other.
    private static readonly string[] NotScanned = { };

    [Fact]
    public void No_public_document_holds_a_key_a_live_token_a_real_password_or_a_personal_email_address()
    {
        var root = SolutionRoot();
        var files = PublicDocuments(root).ToList();
        Assert.True(files.Count > 20, $"only {files.Count} documents found under {root}: the scan is looking in the wrong place");

        var hits = new List<string>();
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(root, file);
            var passwords = PasswordRuleExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
                hits.AddRange(Scan(lines[i], passwords).Select(what => $"{relative}:{i + 1}: {what}"));
        }

        Assert.True(hits.Count == 0, "Public documents must not hold these (replace the value with a placeholder or a generic description):\n  "
            + string.Join("\n  ", hits));
    }

    [Fact]
    public void The_scan_catches_each_kind_of_secret_and_personal_address_and_lets_placeholders_through()
    {
        // Built in pieces so this file itself holds nothing a secret scanner would flag.
        var caught = new[]
        {
            "-----BEGIN " + "RSA PRIVATE KEY-----",
            "key: AKIA" + new string('Q', 16),
            "sk_" + "live_" + new string('a', 24),
            "rk_" + "live_" + new string('b', 24),
            "token access_token$" + "production$abc",
            "DefaultEndpointsProtocol=https;AccountName=x;AccountKey=" + new string('A', 86) + "==",
            "server=db;user=admin;password=Tr0ub4dor-9;SslMode=Required",
            "Pwd=hunter2-real;",
            "dbPassword='Kx7-quiet-river'",
            "write to jane.doe@" + "gmail.com",
            "j.doe@" + "yahoo.ca",
            "someone@" + "hotmail.com",
            "someone@" + "outlook.com",
            "someone@" + "icloud.com",
        };
        foreach (var line in caught)
            Assert.True(Scan(line).Any(), $"the scan missed: {line}");

        var allowed = new[]
        {
            "server=HOSTNAME;user=ADMIN;password=<password>;SslMode=Required",
            "password=YOUR_PASSWORD;",
            "Password=***",
            "Pwd=...;",
            "dbPassword='<a new strong password, typed by you>'",
            "password=$env:DB_PASSWORD",
            "write to jane.doe@example.com or support@iproadvisers.com",
            "Choose a strong password and keep it in a password manager.",
        };
        foreach (var line in allowed)
            Assert.False(Scan(line).Any(), $"the scan flagged a placeholder: {line}");
    }

    // TODO 725: the code, the scripts and the workflows are read too; tests/ and build output are not. No script
    // is left out by name any more (TODO 738 (10)).
    [Fact]
    public void The_scan_reads_code_scripts_and_workflows_but_not_tests_or_build_output()
    {
        var root = SolutionRoot();
        var files = PublicDocuments(root).Select(f => Path.GetRelativePath(root, f)).ToList();
        foreach (var ext in new[] { ".md", ".ps1", ".yml", ".cs", ".cshtml" })
            Assert.Contains(files, f => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(Path.Combine("src", "IPRO.Entities", "AgentNameFormatter.cs"), files);
        Assert.Contains(Path.Combine("src", "IPRO.Web", "Views", "PublicWebsite", "_ClassicSidebar.cshtml"), files);
        Assert.Contains(Path.Combine("ops", "Start-LocalEnv.ps1"), files);
        Assert.DoesNotContain(files, f => f.StartsWith("tests" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, f => IsBuildOutput(root, Path.Combine(root, f)));
        Assert.Contains(Path.Combine("ops", "New-AgentCert.ps1"), files);

        // In code the password rule is off ("Password = null" is code, not a password); in a script it is on.
        Assert.Empty(Scan("var password = Convert.ToBase64String(bytes);", checkPasswords: false));
        Assert.NotEmpty(Scan("$dbPassword = 'Kx7-quiet-river'", checkPasswords: true));
        // The invented Gmail examples are allowed, in any spelling Gmail treats as the same; another mailbox is not.
        Assert.Empty(Scan("// john.smith+ipro@" + "gmail.com and JohnSmith@" + "googlemail.com, first.last@" + "gmail.com, a.b@" + "gmail.com"));
        Assert.NotEmpty(Scan("// write to pat.sample@" + "gmail.com"));
    }

    [Fact]
    public void The_old_azure_template_and_the_three_guides_that_deployed_it_stay_deleted()
    {
        var root = SolutionRoot();
        foreach (var gone in new[] { "COMPLETE_GUIDE.md", "DEPLOYMENT_GUIDE.md", "MASTER_DEPLOYMENT_GUIDE.md", Path.Combine("infra", "azure", "main.bicep") })
            Assert.False(File.Exists(Path.Combine(root, gone)), $"{gone} is back: it described production's names and would overwrite its settings");
    }

    [Fact]
    public void Guide_25_says_the_nightly_run_sends_no_follow_up_title_and_how_to_turn_AI_off()
    {
        var guide = File.ReadAllText(Path.Combine(SolutionRoot(), "DOCS", "25_AI_DAILY_ASSISTANT.md")).Replace("\r\n", "\n");
        Assert.DoesNotContain("the **title you typed on the follow-up** is included", guide);
        Assert.Contains("not the title or notes of your follow-up", guide);
        Assert.Contains("## Turning AI Off", guide);

        // The sentence the guide quotes is the one the job sends.
        var job = File.ReadAllText(Path.Combine(SolutionRoot(), "src", "IPRO.Scheduler", "AiDailyDigestJob.cs"));
        Assert.Contains("aiSituation = $\"A client follow-up is {daysOverdue} day", job);
        Assert.Contains("\"A client follow-up is 3 days overdue.\"", guide);
    }

    private static IEnumerable<string> Scan(string line, bool checkPasswords = true)
    {
        foreach (var (what, pattern) in SecretPatterns)
            if (pattern.IsMatch(line))
                yield return what;

        if (checkPasswords)
            foreach (Match m in PasswordValue.Matches(line))
                if (!Placeholder.IsMatch(m.Groups[1].Value))
                    yield return "a password value (" + m.Groups[1].Value.Length + " characters)";

        foreach (Match m in ConsumerEmail.Matches(line))
            if (!InventedExampleMailboxes.Contains(GmailMailbox(m.Value)))
                yield return "a personal email address (" + m.Value.Substring(m.Value.IndexOf('@')) + ")";
    }

    private static string GmailMailbox(string address)
    {
        var local = address.Substring(0, address.IndexOf('@'));
        var plus = local.IndexOf('+');
        return (plus >= 0 ? local.Substring(0, plus) : local).Replace(".", "");
    }

    // Every scanned file in the repository: walked folder by folder so build output, node_modules and .git are never
    // entered, and tests/ (invented addresses and fake keys on purpose) is left out.
    private static IEnumerable<string> PublicDocuments(string root)
    {
        var folders = new Stack<string>();
        folders.Push(root);
        while (folders.Count > 0)
        {
            var dir = folders.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (name is "node_modules" or "bin" or "obj" or ".git") continue;
                if (dir == root && string.Equals(name, "tests", StringComparison.OrdinalIgnoreCase)) continue;
                folders.Push(sub);
            }
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (!ScannedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
                if (NotScanned.Contains(Path.GetRelativePath(root, file), StringComparer.OrdinalIgnoreCase)) continue;
                yield return file;
            }
        }
    }

    private static bool IsBuildOutput(string root, string file) =>
        Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part is "node_modules" or "bin" or "obj");

    private static string SolutionRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }
}
