using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using IPRO.Business.SiteImport;
using IPRO.Entities;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 818, the owner's own staging test of 2026-12-30 (account "abc inc", a general contractor):
//   (a) decision 93: the words of a locked section are changed in the builder. The plan-level and package-level
//       tests are in HostSections576Tests; here, that only a builder that asks is given the words.
//   (c) decision 94: the blog section has two layouts, List (also when none is chosen) and Cards, where the builder
//       drew it three across and the website drew one column.
public class Builder818Tests
{
    private static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void The_blog_section_has_a_list_and_cards_and_the_list_is_what_it_is_when_none_is_chosen()
    {
        Assert.Equal(new[] { "list", "cards" }, WebsiteBlockLayoutVariants.AllowedFor(WebsiteBlockTypes.Blog));
        Assert.Equal("cards", WebsiteBlockLayoutVariants.Normalize(WebsiteBlockTypes.Blog, " Cards "));
        Assert.Equal("list", WebsiteBlockLayoutVariants.Normalize(WebsiteBlockTypes.Blog, "list"));
        Assert.Equal(string.Empty, WebsiteBlockLayoutVariants.Normalize(WebsiteBlockTypes.Blog, "grid"));
        Assert.Equal(string.Empty, WebsiteBlockLayoutVariants.Normalize(WebsiteBlockTypes.Blog, null));
        // One article on a page has no layout to choose.
        Assert.Empty(WebsiteBlockLayoutVariants.AllowedFor(WebsiteBlockTypes.ArticleContent));

        // Each of the three layouts draws the posts side by side only when the section says cards and a list of
        // posts is shown (a single post is read in the column it always had).
        const string columns = "grid-template-columns:repeat(auto-fit,minmax(min(260px,100%),1fr))";
        foreach (var layout in new[] { "_ModernManagedPage.cshtml", "_ClassicManagedPage.cshtml", "_EditorialManagedPage.cshtml" })
        {
            var page = Read("src", "IPRO.Web", "Views", "PublicWebsite", layout);
            Assert.Contains("var blogCards = block.LayoutVariant == \"cards\" && blog.SelectedPost == null;", page);
            Assert.Equal(1, page.Split(columns).Length - 1);
            Assert.Contains("@(blogCards ? \"", page.Split('\n').Single(line => line.Contains(columns)));
        }
        // Modern keeps its narrow column for the list, as before.
        Assert.Contains("<div class=\"mp-inner\" style=\"@(blogCards ? null : \"max-width:860px\")\">", Read("src", "IPRO.Web", "Views", "PublicWebsite", "_ModernManagedPage.cshtml"));

        // The page editor offers the two under Layout; "Match template default" is the list.
        var editor = Read("src", "IPRO.Web", "Views", "WebsitePages", "Edit.cshtml");
        Assert.Contains("or IPRO.Entities.WebsiteBlockTypes.PriceList or IPRO.Entities.WebsiteBlockTypes.Blog)", editor);
        Assert.Contains("<option value=\"list\" selected=\"@(block.LayoutVariant == \"list\" ? \"selected\" : null)\">List (one column)</option>", editor);
        Assert.Contains("<option value=\"cards\" selected=\"@(block.LayoutVariant == \"cards\" ? \"selected\" : null)\">Cards (three across)</option>", editor);
    }

    [Fact]
    public void A_package_may_say_list_or_cards_on_its_blog_and_nothing_else()
    {
        string[] Problems(string layoutVariant)
        {
            var (template, files) = BuilderImport571Tests.Designer();
            var blog = template["pages"]!.AsArray().SelectMany(p => p!["blocks"]!.AsArray()).Select(b => b!.AsObject()).First(b => b["type"]!.GetValue<string>() == WebsiteBlockTypes.Blog);
            blog["layoutVariant"] = layoutVariant;
            return BuilderPackageReader.Read(BuilderImport571Tests.Zip(template, files), BuilderImportContext.DesignerTemplate()).Problems.Select(p => p.Message).ToArray();
        }

        Assert.Empty(Problems(""));
        Assert.Empty(Problems("list"));
        Assert.Empty(Problems("cards"));
        Assert.Equal("layoutVariant \"grid\" is not one a Blog section has: empty, or list, cards.", Assert.Single(Problems("grid")));
    }

    [Fact]
    public void Only_a_builder_that_asks_is_given_the_words_of_locked_sections()
    {
        var api = Read("src", "IPRO.Web", "Controllers", "BuilderApiController.cs");
        Assert.Contains("public async Task<IActionResult> Handover([FromQuery] bool hostWords = false, [FromQuery] bool businessKinds = false)", api);
        Assert.Contains("ReadStarterBannerAsync, ReadPortalImageAsync, hostWords, businessKinds);", api);
        var service = Read("src", "IPRO.Business", "SiteImport", "SiteHandoverService.cs");
        Assert.Contains("bool hostWords = false,", service);
        Assert.Contains("bool businessKinds = false)", service);
        Assert.Contains("{ HostWords = hostWords, BusinessKinds = businessKinds, Profession = agent.Profession ?? string.Empty };", service);
        Assert.Contains("if (input.HostWords) entry[\"words\"] = SiteHandover.HostWords(h);", Read("src", "IPRO.Business", "SiteImport", "SiteHandoverBuilder.cs"));

        // What the catalogue gives: the three words every section has, and the button's words for the kinds with a
        // button of their own.
        var newsletter = new HandoverHostSection(1, "home", WebsiteBlockTypes.NewsletterSignup, "Stay in the loop", "Short updates", "Sign up.", "", "Join", "/x", "{}", "", true);
        Assert.Equal(new[] { "heading", "subheading", "body" }, SiteHandover.HostWords(newsletter).Keys);
        Assert.Equal("Sign up.", SiteHandover.HostWords(newsletter)["body"]);
        var booking = newsletter with { BlockType = WebsiteBlockTypes.Booking, ButtonText = "Book a meeting" };
        Assert.Equal(new[] { "heading", "subheading", "body", "buttonText" }, SiteHandover.HostWords(booking).Keys);
        Assert.Equal("Book a meeting", SiteHandover.HostWords(booking)["buttonText"]);

        // The contract says both things, and the builder's copy is this one byte for byte (BuilderContract tests).
        var contract = Read("DOCS", "TEMPLATE_BUILDER_CONTRACT.md");
        Assert.Contains("and may also hold `words` (below).", contract);
        Assert.Contains("`layoutVariant`: `\"\"` or `\"list\"`", contract);
    }

    // 818 (b), the owner's test: a general contractor's added Services section read "Retirement planning". The builder
    // has wording for more kinds of business now, and iPro tells a builder that asks which kind a site is.
    [Theory]
    [InlineData("Accountants", "Plumber", "accountants")]
    [InlineData("Mortgage", "", "mortgage")]
    [InlineData("Insurance / Financial", "Hair salon", "advisers")]
    [InlineData("Generic", "Plumber", "home-trades")]
    [InlineData("Generic", "Plumbing and drain cleaning", "home-trades")]
    [InlineData("Generic", "General contractor", "building")]
    [InlineData("Generic", "Landscaper", "outdoor")]
    [InlineData("Generic", "Hair salon", "health")]
    [InlineData("Generic", "Photographer", "creative")]
    [InlineData("Generic", "Lawyer", "general")]            // an office: wording true of any business
    [InlineData("Generic", "Estate liquidator", "general")] // nobody knows the kind
    [InlineData("Generic", "", "general")]
    [InlineData(" generic ", "Roofer", "building")]
    public void A_builder_that_asks_is_told_the_kind_of_business(string edition, string profession, string kind)
    {
        Assert.Equal(kind, SiteHandoverBuilder.KindFor(edition, profession));
        // A builder that does not ask is told one of the three it has always known.
        Assert.Contains(SiteHandoverBuilder.VerticalFor(edition), new[] { "advisers", "accountants", "mortgage" });
        Assert.True(kind.Length <= 20);
    }

    [Fact]
    public void The_kind_goes_only_to_a_builder_that_asked()
    {
        Assert.Contains("[\"vertical\"] = input.BusinessKinds ? KindFor(input.BusinessType, input.Profession) : VerticalFor(input.BusinessType) }",
            Read("src", "IPRO.Business", "SiteImport", "SiteHandoverBuilder.cs"));
        Assert.Contains("`\"general\"`, `\"home-trades\"`, `\"building\"`, `\"outdoor\"`, `\"health\"` or `\"creative\"`", Read("DOCS", "TEMPLATE_BUILDER_CONTRACT.md"));
    }
}
