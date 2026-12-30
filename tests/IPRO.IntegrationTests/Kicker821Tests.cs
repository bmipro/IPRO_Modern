using System;
using System.IO;
using System.Linq;
using Xunit;

namespace IPRO.IntegrationTests;

// 821 (decision 96, the owner's word 2026-12-30: "Yes, remove it"). The side-menu (Classic) layout printed the fixed
// label "Stay connected" above every call-to-action band, whatever the band said: above a trade's "Something not
// working?" it read oddly. The three call-to-action layouts no longer print it. The newsletter sign-up keeps it: there
// it says what the section is. The builder draws the same page and dropped the label with it.
public class Kicker821Tests
{
    [Fact]
    public void A_call_to_action_has_no_fixed_label_above_it_and_the_newsletter_sign_up_keeps_its_own()
    {
        var view = File.ReadAllLines(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Views", "PublicWebsite", "_ClassicManagedPage.cshtml"));
        var labelled = view.Where(line => line.Contains(">Stay connected</div>", StringComparison.Ordinal)).ToList();

        var only = Assert.Single(labelled);
        Assert.Contains("WebsiteBlockTypes.NewsletterSignup", only);
        // The three layouts of a call to action still open with their heading.
        Assert.Contains(view, line => line.Contains("<div class=\"cp-cta-card\"><h2 class=\"h2 fw-bold\">@block.Heading</h2>", StringComparison.Ordinal));
        Assert.Contains(view, line => line.Contains("<div class=\"cp-cta-split-grid\"><div><h2 class=\"h2 fw-bold\">@block.Heading</h2>", StringComparison.Ordinal));
        Assert.Contains(view, line => line.Contains("<section class=\"cp-section cp-cta-band\"><h2 class=\"h2 fw-bold\">@block.Heading</h2>", StringComparison.Ordinal));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
