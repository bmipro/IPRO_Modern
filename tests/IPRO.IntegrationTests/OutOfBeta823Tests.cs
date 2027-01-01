using System;
using System.IO;
using System.Net;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Xunit;

namespace IPRO.IntegrationTests;

// 823 (decision 101, 2027-01-01: "Yes, prepare it"). What leaving Beta needs is built ahead of the owner's word: the
// word "Beta" in the adviser's portal follows one setting and comes off without a release; the guide chapter reads as
// a normal chapter; and when the builder is not answering, iPro says so itself in place of the host's error page.
public class OutOfBeta823Tests
{
    // ---- the word Beta ----

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("true", true)]
    [InlineData("anything else", true)]
    [InlineData("false", false)]
    [InlineData(" FALSE ", false)]
    public void The_badge_stays_until_the_setting_says_false(string? setting, bool beta)
    {
        Assert.Equal(beta, BuilderWords.IsOn(setting));
        Assert.Equal("Builder:BetaLabel", BuilderWords.Setting);
    }

    [Fact]
    public void With_the_badge_off_the_portal_names_the_builder_without_the_word()
    {
        Assert.Equal("the new builder (Beta)", BuilderWords.Name(true));
        Assert.Equal("the new builder", BuilderWords.Name(false));
        // Nothing in these tests turns the badge off for the others: the default is what every other test reads.
        Assert.True(BuilderWords.Beta);
        Assert.Equal("the new builder (Beta)", BuilderWords.TheBuilder);
    }

    [Fact]
    public void Every_place_the_portal_said_Beta_to_an_adviser_now_asks_the_setting()
    {
        var views = Path.Combine(RepoRoot(), "src", "IPRO.Web", "Views");
        var card = File.ReadAllText(Path.Combine(views, "Website", "_BuilderBetaCard.cshtml"));
        // A space before the code: Razor reads "builder@if" as one word and prints it (seen on the local look).
        Assert.Contains("Edit your pages in the builder @if (IPRO.Web.Infrastructure.BuilderWords.Beta) {<span class=\"badge bg-warning text-dark align-middle ms-1\">Beta</span>}</h5>", card);
        Assert.DoesNotContain("builder@if", card);
        foreach (var (folder, file) in new[] { ("FirstPages", "Index.cshtml"), ("WebsiteBuilder", "Open.cshtml"), ("WebsitePages", "Index.cshtml") })
        {
            var view = File.ReadAllText(Path.Combine(views, folder, file));
            Assert.Contains("@IPRO.Web.Infrastructure.BuilderWords.TheBuilder", view);
            Assert.DoesNotContain("(Beta)", WithoutComments(view));
        }
        var program = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Program.cs"));
        Assert.Contains("IPRO.Web.Infrastructure.BuilderWords.Configure(app.Configuration[IPRO.Web.Infrastructure.BuilderWords.Setting]);", program);
    }

    [Fact]
    public void The_guide_chapter_is_a_normal_chapter_and_the_help_link_leads_to_it()
    {
        var guide = File.ReadAllText(Path.Combine(RepoRoot(), "DOCS", "04_WEBSITE_BUILDER.md"));
        Assert.Contains("\n## The Website Builder", guide.Replace("\r\n", "\n"));
        Assert.DoesNotContain("Try the New Builder", guide);
        Assert.DoesNotContain("It is a Beta", guide);
        Assert.DoesNotContain("While the Beta is new", guide);
        // It still says what the badge is, while it is there.
        Assert.Contains("it may carry a **Beta** badge", guide);
        var links = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Infrastructure", "HelpLinks.cs"));
        Assert.Contains("Article(\"website-builder\", \"Help: the website builder\", \"the-website-builder\")", links);
    }

    // ---- the privacy page ----

    [Fact]
    public void The_privacy_page_says_how_long_the_builder_keeps_a_draft_in_the_wording_the_owner_approved()
    {
        var page = System.Text.RegularExpressions.Regex.Replace(
            File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Views", "Shared", "_LegalPrivacy.cshtml")), @"\s+", " ");
        // Decision 102, 2027-01-01, word for word.
        Assert.Contains("If you use the website builder, it keeps a working copy of your pages (your draft and its earlier versions) until 90 days after you last opened it, then deletes it. " +
            "Your previous website is kept for 90 days after a change made from the builder, so you can put it back.", page);
        // It sits with the other periods, and its figure is the code's own.
        Assert.True(page.IndexOf("6. How long we keep things", StringComparison.Ordinal) < page.IndexOf("<strong>The website builder</strong>", StringComparison.Ordinal));
        Assert.True(page.IndexOf("<strong>The website builder</strong>", StringComparison.Ordinal) < page.IndexOf("7. How we protect it", StringComparison.Ordinal));
        Assert.Equal(90, IPRO.Business.SiteImport.BuilderBeta.KeepDays);
    }

    // ---- a builder that is not answering ----

    [Theory]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.NotFound, false)]           // something answered: not ours to refuse
    [InlineData(HttpStatusCode.Forbidden, true)]           // the host's answer for an app that is stopped
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.GatewayTimeout, true)]
    public void Not_answering_is_an_answer_that_says_the_app_is_down(HttpStatusCode status, bool down)
    {
        Assert.Equal(down, WebsiteBuilderController.NotAnswering(status));
    }

    [Fact]
    public void The_portal_asks_before_it_issues_a_pass_and_says_so_itself()
    {
        Assert.Equal("The builder is not answering right now. Your website is not affected. Please try again in a few minutes.",
            WebsiteBuilderController.BuilderNotAnsweringMessage);
        Assert.True(WebsiteBuilderController.BuilderHealthWait <= TimeSpan.FromSeconds(10));

        var controller = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Controllers", "WebsiteBuilderController.cs")).Replace("\r\n", "\n");
        var asks = controller.IndexOf("if (await BuilderNotAnsweringAsync(builder))", StringComparison.Ordinal);
        var pass = controller.IndexOf("await BuilderBeta.IssuePassAsync(", StringComparison.Ordinal);
        Assert.True(asks > 0 && pass > asks, "the builder is asked before a pass is issued, so nothing is spent on a builder that is down");
        Assert.Contains("client.GetAsync(builder + \"/health\"", controller);
        // No answer at all decides nothing: a builder that is only waking up is never refused.
        Assert.Contains("catch (Exception)\n        {\n            return false;\n        }", controller);
        var guide = File.ReadAllText(Path.Combine(RepoRoot(), "DOCS", "04_WEBSITE_BUILDER.md"));
        Assert.Contains("**If the builder is not answering**", guide);
    }

    private static string WithoutComments(string view)
    {
        var text = view;
        while (true)
        {
            var start = text.IndexOf("@*", StringComparison.Ordinal);
            if (start < 0) return text;
            var end = text.IndexOf("*@", start + 2, StringComparison.Ordinal);
            if (end < 0) return text[..start];
            text = text[..start] + text[(end + 2)..];
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
