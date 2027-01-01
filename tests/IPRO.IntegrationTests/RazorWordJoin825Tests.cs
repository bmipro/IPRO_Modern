using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace IPRO.IntegrationTests;

// 825 (2027-01-01). Razor reads a letter or digit straight before "@" as part of a word, as it would an email
// address, and prints the code that follows as text. Twice in one day: "builder@if (...)" on the local look of 823
// (caught before it shipped), and "v@design.Version" on SuperAdmin's Website Templates screen, there since
// 2026-07-11 and seen on the owner's own screenshot after the release. Every view is read here so a third one cannot
// ship: code after a word needs a space before it, or the explicit form "@( ... )".
public class RazorWordJoin825Tests
{
    // A word character, then "@", then code Razor would have run had the word not been there: a property of
    // something ("design.Version": the part after the dot starts with a capital, which no email's domain does), or
    // a statement. "@@" (a real at sign) and "@(" (the explicit form, which does run) are left alone.
    private static readonly Regex Joined = new(@"(?<![@\w.])[A-Za-z0-9]+@(?:[A-Za-z_][A-Za-z0-9_]*\.[A-Z]|if\s*\(|foreach\s*\(|await\s)", RegexOptions.Compiled);

    [Fact]
    public void No_view_joins_a_word_to_code_so_that_the_code_is_printed()
    {
        var found = new List<string>();
        foreach (var project in new[] { "IPRO.Web", "IPRO.Admin" })
        {
            var views = Path.Combine(RepoRoot(), "src", project);
            foreach (var file in Directory.EnumerateFiles(views, "*.cshtml", SearchOption.AllDirectories)
                         .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                                  && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)))
            {
                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                    if (Joined.IsMatch(lines[i]))
                        found.Add($"{Path.GetRelativePath(RepoRoot(), file)}:{i + 1}: {lines[i].Trim()}");
            }
        }
        Assert.True(found.Count == 0, "Code joined to a word is printed as text. Put a space before it or write @( ... ):\n" + string.Join("\n", found));
    }

    [Theory]
    [InlineData("<div>v@design.Version</div>", true)]
    [InlineData("Edit your pages in the builder@if (Model.Beta) {<span>Beta</span>}", true)]
    [InlineData("<div>v@(design.Version)</div>", false)]
    [InlineData("Edit your pages in the builder @if (Model.Beta) {<span>Beta</span>}", false)]
    [InlineData("<a href=\"mailto:support@iproadvisers.com\">support@iproadvisers.com</a>", false)]
    [InlineData("<p>Write to privacy@iProAdvisers.com</p>", false)]
    [InlineData("<span>@Model.Name</span> <b>@item.Title</b>", false)]
    [InlineData("name@@example.com", false)]
    public void The_check_knows_code_from_an_email_address(string line, bool joined)
    {
        Assert.Equal(joined, Joined.IsMatch(line));
    }

    [Fact]
    public void The_website_templates_screen_shows_the_renderers_version_as_a_number()
    {
        var view = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Admin", "Views", "WebsiteTemplates", "Index.cshtml"));
        Assert.Contains("v@(design.Version)</div>", view);
        Assert.DoesNotContain("v@design.Version", view);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
