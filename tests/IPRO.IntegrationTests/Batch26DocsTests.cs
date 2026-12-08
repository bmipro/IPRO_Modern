using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 26, group D: what this PUBLIC repository showed that it should not. Two working
// documents left for the private notes (O02-15, O02-19), eight passages of the operator runbooks were taken out or
// rewritten (O02-14, sweep S2), the saved list of bound names became an example (D03-14), and the two policy copies
// lost a banner that was no longer true (O02-19, second half). None of this is compiled, so each change is pinned by
// its text. The guards describe the SHAPE of what must not come back (a host before ":2083", a mailbox outside the
// example domains, a name on the free address that is not an invented one): a guard that named the real values would
// publish them again.
public class Batch26DocsTests
{
    private const string Troubleshooting = @"DOCS\09_TROUBLESHOOTING.md";
    private const string ReleaseChecklist = @"DOCS\14_BACKUP_AND_RELEASE_CHECKLIST.md";
    private const string DnsRunbook = @"DOCS\DNS_ZONE_RUNBOOK.md";
    private const string SwitchRunbook = @"DOCS\DOMAIN_SWITCH_RUNBOOK.md";
    private const string PrivacyMarkdown = @"DOCS\legal\privacy-policy.md";
    private const string TermsMarkdown = @"DOCS\legal\terms-of-service.md";
    private const string PrivacyView = @"src\IPRO.Web\Views\Shared\_LegalPrivacy.cshtml";
    private const string TermsView = @"src\IPRO.Web\Views\Shared\_LegalTerms.cshtml";
    private const string OrphanSql = @"ops\sql\orphan-bindings.sql";

    private static readonly Regex FreeAddressName = new(@"([a-z0-9-]+)\.247advisers\.com", RegexOptions.IgnoreCase);
    private static readonly Regex Mailbox = new(@"[A-Za-z0-9._%+-]+@([A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,})\b");
    private static readonly Regex RazorComment = new(@"@\*.*?\*@", RegexOptions.Singleline);

    // ---- O02-15, O02-19 (first half): the two working documents live in the private notes ----------------------

    [Theory]
    [InlineData(@"DOCS\AUDIT_RECONCILIATION_2026-08-17.md", "an old audit list with open items, a payment reference and test accounts' names")]
    [InlineData(@"DOCS\legal\README-review-notes.md", "the frank notes written for the reviewing lawyer")]
    public void A_working_document_moved_to_the_private_notes_stays_out_of_this_repository(string relative, string what)
    {
        Assert.False(File.Exists(FindRepoFile(relative)), $"{relative} is back in the public repository: it is {what}, and belongs in the private notes");
    }

    [Fact]
    public void Nothing_in_the_documents_scripts_or_code_points_at_the_moved_documents()
    {
        var root = RepoRoot();
        var extensions = new[] { ".md", ".cs", ".cshtml", ".ps1", ".sh", ".sql", ".yml", ".txt" };
        var read = 0;
        foreach (var top in new[] { "DOCS", "ops", "src", ".github" })
        {
            var folders = new Stack<string>();
            folders.Push(Path.Combine(root, top));
            while (folders.Count > 0)
            {
                var dir = folders.Pop();
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (name is "node_modules" or "bin" or "obj" or "lib") continue;
                    folders.Push(sub);
                }
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (!extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
                    var text = File.ReadAllText(file);
                    read++;
                    var relative = Path.GetRelativePath(root, file);
                    Assert.False(text.Contains("README-review-notes", StringComparison.OrdinalIgnoreCase), $"{relative} still points at the reviewer's notes, which are private now");
                    Assert.False(text.Contains("AUDIT_RECONCILIATION_2026-08-17", StringComparison.OrdinalIgnoreCase), $"{relative} still points at the old reconciliation, which is private now");
                }
            }
        }
        Assert.True(read > 200, $"only {read} files read under {root}: the scan is looking in the wrong place");
    }

    // ---- O02-19 (first half): the comment in the public view told the same story as the notes ------------------

    [Fact]
    public void The_privacy_views_comments_no_longer_tell_what_was_taken_out_of_the_policy_or_why()
    {
        var view = Read(PrivacyView);
        var comments = RazorComment.Matches(view).Select(m => m.Value).ToList();
        Assert.True(comments.Count >= 4, "the view's Razor comments were not found");
        foreach (var comment in comments)
        {
            // The policy itself names the Commissioner once, in the breach paragraph a visitor reads. A comment must not.
            Assert.DoesNotContain("Commissioner", comment, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("omission", comment, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("reopen", comment, StringComparison.OrdinalIgnoreCase);
            // Review D-2: nor that something "was not disclosed", nor what was "flagged" to the lawyer.
            Assert.DoesNotContain("not disclosed", comment, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("flagged", comment, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains("@* Wording settled with the owner, 15 Aug 2026; see the reviewer's change log (private notes). *@", view);

        // The paragraph a visitor reads on either side of that comment is as it was.
        Assert.Contains("something the subscription depends on may mean we can no longer provide it.</p>\n@* Wording settled", view);
        Assert.Contains("(private notes). *@\n<p>If you are unhappy with how we have handled your information, tell us first &mdash; we try our best to\nhelp you out.", view);
        Assert.Contains("the Privacy Commissioner of Canada", RazorComment.Replace(view, ""));
        Assert.Contains("<code>ipro_poll_voted</code> for a year, so the visitor is shown the results rather than asked to vote again.</p>\n@* Analytics paragraph added 16 Aug 2026; see the reviewer's change log (private notes). *@\n<p>We also count page views", view);
    }

    [Theory]
    [InlineData(PrivacyView, "    Markdown source: DOCS/legal/privacy-policy.md\n")]
    [InlineData(TermsView, "    Markdown source: DOCS/legal/terms-of-service.md\n")]
    public void Each_legal_view_names_its_markdown_copy_and_says_the_change_log_is_private(string file, string source)
    {
        var view = Read(file);
        Assert.Contains(source + "    The reviewer's change log is in the private notes (683, O02-19); every edit here is dated there.\n*@", view);
    }

    // ---- O02-19 (second half): the policy copies said "not reviewed by a lawyer" long after counsel approved ---

    [Theory]
    [InlineData(PrivacyMarkdown, "This is the text published at `/privacy`", "`src/IPRO.Web/Views/Shared/_LegalPrivacy.cshtml`")]
    [InlineData(TermsMarkdown, "This is the text published at `/terms` and accepted at sign-up", "`src/IPRO.Web/Views/Shared/_LegalTerms.cshtml`")]
    public void A_policy_copy_says_it_was_reviewed_and_released_not_that_no_lawyer_has_seen_it(string file, string published, string view)
    {
        // A quoted block breaks its lines with "> ": read it as one run of words.
        var text = Regex.Replace(Read(file), @"\n> ?", " ");
        Assert.DoesNotContain("Not yet legal advice", text);
        Assert.DoesNotMatch(new Regex(@"\bnot\s+(?:yet\s+)?(?:been\s+)?reviewed\s+by\s+a\s+lawyer", RegexOptions.IgnoreCase), text);
        Assert.DoesNotContain("one of them is material", text);
        Assert.Contains("**Working copy for maintainers.**", text);
        Assert.Contains(published, text);
        Assert.Contains(view, text);
        Assert.Contains("Reviewed by counsel and released 17 August 2026; later edits are dated in the reviewer's change log.", text);
        // The view the banner names is the one the site renders.
        Assert.True(File.Exists(FindRepoFile(view.Trim('`').Replace('/', Path.DirectorySeparatorChar))), view + " does not exist");
    }

    // ---- O02-14: the release checklist -----------------------------------------------------------------------

    [Fact]
    public void The_release_checklist_names_no_database_login_and_no_end_date_of_the_sign_in_secret()
    {
        var doc = Read(ReleaseChecklist);

        // Every mysql command line gives the user as a stand-in in angle brackets.
        var commands = doc.Split('\n').Where(l => l.Contains("mysql.exe", StringComparison.Ordinal) && l.Contains(" -u ", StringComparison.Ordinal)).ToList();
        Assert.True(commands.Count >= 2, "the mysql command lines were not found");
        foreach (var line in commands)
            Assert.Matches(new Regex(@" -u <[^<>]+> -p "), line);

        // The secret's end date is in the private notes; the checklist only says there is one and how to renew it.
        Assert.DoesNotMatch(new Regex(@"secret\s+expires\s+\d{4}-\d{2}-\d{2}", RegexOptions.IgnoreCase), doc);
        Assert.DoesNotContain("nothing warns beforehand", doc);
        Assert.Contains("**The client secret has an end date** (the date is in the private notes).", doc);
        Assert.Contains("Certificates & secrets -> new client secret", doc);
    }

    // ---- O02-14: the DNS runbook -----------------------------------------------------------------------------

    [Fact]
    public void The_dns_runbook_names_no_advisers_free_address_and_not_where_the_owners_alerts_go()
    {
        var doc = Read(DnsRunbook);

        var names = FreeAddressName.Matches(doc).Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { "acme-dns", "name" }, names.ToArray());
        var wildcard = doc.Split('\n').Single(l => l.StartsWith("| `*` (wildcard) | CNAME |", StringComparison.Ordinal));
        Assert.Contains("ALL agent subdomains (`name.247advisers.com`, etc.)", wildcard);
        Assert.Contains("Verified: two advisers' names both resolve via it", wildcard);
        Assert.DoesNotContain("Verified: `", wildcard);

        var start = doc.IndexOf("- **Action group** `ipro-prod-oncall`", StringComparison.Ordinal);
        Assert.True(start > 0, "the action group's line was not found");
        var paging = doc.Substring(start, doc.IndexOf("\n- ", start + 1, StringComparison.Ordinal) - start);
        Assert.Contains("owner email + owner SMS (which mailbox and\n  which number are in the private notes).", paging);
        Assert.DoesNotMatch(new Regex(@"yahoo|gmail|outlook|hotmail|icloud|cpanel|bounced", RegexOptions.IgnoreCase), paging);
    }

    // ---- O02-14: the domain-switch runbook -------------------------------------------------------------------

    [Fact]
    public void The_domain_switch_runbook_does_not_give_the_dns_panels_login_address()
    {
        var doc = Read(SwitchRunbook);
        // A host name in front of the panel's port. The stand-in `https://<domain>:2083` stays: it is no address.
        Assert.DoesNotMatch(new Regex(@"[a-z0-9-]+\.[a-z]{2,}:2083", RegexOptions.IgnoreCase), doc);
        Assert.Contains("`https://<domain>:2083`", doc);
        Assert.Contains("the DNS panel has its own login address that does not depend on the zone (it is in the\n  private notes)", doc);
    }

    // ---- O02-14 and sweep S2: the incident log ---------------------------------------------------------------

    [Fact]
    public void The_incident_log_names_only_invented_mailboxes_and_invented_free_addresses()
    {
        var doc = Read(Troubleshooting);

        var ownOrExample = new Regex(@"^(?:example\.(?:com|test|org)|(?:[a-z0-9-]+\.)?(?:iproadvisers|iproaccountants|ipromortgages)\.com)$", RegexOptions.IgnoreCase);
        var mailboxes = Mailbox.Matches(doc).Select(m => m.Value).ToList();
        Assert.Contains("test@example.com", mailboxes);
        foreach (Match m in Mailbox.Matches(doc))
            Assert.True(ownOrExample.IsMatch(m.Groups[1].Value), $"a mailbox at {m.Groups[1].Value} is in the incident log: use test@example.com");

        var names = FreeAddressName.Matches(doc).Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { "agent", "janedoe", "janeexample" }, names.ToArray());
        Assert.Contains("An agent signed in at `janeexample.247advisers.com/portal/Account/Login`", doc);
    }

    [Fact]
    public void The_incident_log_names_no_real_business_as_its_example_of_a_domain_or_a_mail_host()
    {
        var doc = Read(Troubleshooting);

        // The site that had lived on its short address for years: an invented name.
        Assert.Contains("(yourfirm.ca: four menu and gallery pages in search results).", doc);
        Assert.DoesNotMatch(new Regex(@"\((?!yourfirm\.ca:)[a-z0-9.-]+\.[a-z]{2,}: four menu and gallery pages", RegexOptions.IgnoreCase), doc);

        // The host with the strict filter is described, not named.
        Assert.Contains("such as a small business's own mail host", doc);
        Assert.DoesNotMatch(new Regex(@"SpamCop\s+enabled[^\n]*`[a-z0-9.-]+\.[a-z]{2,}`", RegexOptions.IgnoreCase), doc);
    }

    [Fact]
    public void The_incident_log_dates_its_sentence_about_telemetry_not_flowing()
    {
        var doc = Read(Troubleshooting);
        Assert.DoesNotContain("Telemetry for these two apps is not flowing at all", doc);
        Assert.Contains("**As of 2026-07-29, telemetry for these two apps was not flowing at all, for reasons\n  then unknown**", doc);
    }

    // ---- D03-14: the saved list of bound names is an example ---------------------------------------------------

    [Fact]
    public void The_saved_list_of_bound_names_holds_only_iPros_own_names_and_invented_ones()
    {
        var sql = Read(OrphanSql);
        var begin = sql.IndexOf("  -- bound names: begin (example list; the script prints the real one)\n", StringComparison.Ordinal);
        var end = sql.IndexOf("  -- bound names: end\n", StringComparison.Ordinal);
        Assert.True(begin > 0 && end > begin, "the two marker lines were not found as they must be spelled");

        var hosts = Regex.Matches(sql.Substring(begin, end - begin), @"SELECT '([^']+)'").Select(m => m.Groups[1].Value).ToList();
        Assert.True(hosts.Count >= 8, "the saved list was not read");
        // iPro's own names (the SELECT's own rule), iPro's demo domain, or a name that can never be anyone's.
        var own = new Regex(@"(^|[.])(iproadvisers|iproaccountants|ipromortgages|247advisers)[.]com$|(^|[.])crm[.]to$|(^|[.])azurewebsites[.]net$");
        foreach (var host in hosts)
            Assert.True(own.IsMatch(host) || host == "www.411trades.com" || host.EndsWith(".example.test", StringComparison.Ordinal),
                $"{host} is in the saved list: a real adviser's domain does not belong in a public file (the script prints the real list)");
        // The three cases the SELECT tells apart each keep an example, and one row is named properly.
        foreach (var example in new[] { "www.411trades.com", "www.sitefield592.example.test", "www.setup592.example.test", "www.named592.example.test", "named592.example.test" })
            Assert.Contains(example, hosts);
        Assert.Contains("The list in the\n-- repository's copy is an EXAMPLE (683, D03-14:", sql);

        // The script finds the list by these two markers, whatever stands in the brackets.
        var script = Read(@"ops\domain-ownership\orphan-bindings.sh");
        Assert.Contains("/-- bound names: begin/", script);
        Assert.Contains("/-- bound names: end/", script);
    }

    [Fact]
    public void The_check_before_the_592_release_names_no_advisers_sign_in_name()
    {
        var sql = Read(@"ops\sql\domains-needing-proof.sql");
        Assert.Contains("The owner's own 2026-10-15 test on the demo address\n-- (www.411trades.com) is expected here.", sql);
        Assert.DoesNotMatch(new Regex(@"www\.411trades\.com\s+on\s+[a-z0-9]", RegexOptions.IgnoreCase), sql);
    }

    // The file with \n line ends, whatever the checkout gave it.
    private static string Read(string relative) =>
        File.ReadAllText(FindRepoFile(relative)).Replace("\r\n", "\n");

    private static string FindRepoFile(string relative) => Path.Combine(RepoRoot(), relative);

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }
}
