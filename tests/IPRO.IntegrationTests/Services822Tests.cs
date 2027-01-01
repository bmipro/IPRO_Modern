using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using IPRO.Business.Services;
using IPRO.Entities;
using Xunit;

namespace IPRO.IntegrationTests;

// 822 (decision 97). The owner's staging try, 2026-12-30: an electrician answered "What services do you offer?" with
// one sentence, the draft named two services where the page had six, and the Home page and the Services page came
// out the same ("NOT GOOD"). Three things answer it: the usual services of a line of work are offered as boxes to
// tick, so a full list is the owner's own; the Services page names every service with one sentence each while the
// Home page names the first few; and the model that writes is a setting.
public class Services822Tests
{
    // ---- the lists that are offered ----

    [Fact]
    public void Every_line_of_work_the_forms_offer_has_its_usual_services()
    {
        foreach (var offered in Professions.Offered)
        {
            Assert.True(TypicalServices.ByLineOfWork.TryGetValue(offered.Name, out var services), offered.Name);
            Assert.InRange(services!.Length, TypicalServices.Fewest, TypicalServices.Most);
            Assert.Equal(services.Length, services.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(services, s =>
            {
                Assert.False(string.IsNullOrWhiteSpace(s), offered.Name);
                Assert.Equal(s.Trim(), s);
                Assert.True(s.Length <= 60, s);
                // A name never reads as "name: sentence" (ServiceLines) and is one line.
                Assert.DoesNotContain(": ", s);
                Assert.DoesNotContain("\n", s);
            });
            // Every box ticked still fits the answer.
            Assert.True(string.Join("\n", services).Length <= FirstPagesAnswers.ServicesMax, offered.Name);
        }
        Assert.Equal(Professions.Offered.Count, TypicalServices.ByLineOfWork.Count);
    }

    [Fact]
    public void A_typed_line_of_work_finds_its_list_by_its_name_or_by_the_name_it_holds()
    {
        Assert.Contains("Panel upgrades", TypicalServices.For("Electrician"));
        Assert.Contains("Panel upgrades", TypicalServices.For("  electrician "));
        Assert.Contains("Panel upgrades", TypicalServices.For("Master electrician"));
        // The longest name held wins: an "Insurance broker" is not an "Insurance adviser" and not a "Mortgage broker".
        Assert.Contains("Home insurance", TypicalServices.For("Independent insurance broker"));
        // In its own words (the first local look: "Plumbing and drain cleaning" showed no boxes). The narrower trade
        // stands before the wider one.
        Assert.Equal("Plumber", TypicalServices.LineOfWorkFor("Plumbing and drain cleaning"));
        Assert.Equal("Electrician", TypicalServices.LineOfWorkFor("Residential electrical contractor"));
        Assert.Equal("Contractor", TypicalServices.LineOfWorkFor("General contracting"));
        Assert.Equal("Landscaper", TypicalServices.LineOfWorkFor("Lawn care"));
        Assert.Equal("Lawyer", TypicalServices.LineOfWorkFor("Law firm"));
        Assert.Equal("Massage therapist", TypicalServices.LineOfWorkFor("Massage therapy clinic"));
        Assert.Equal("Accountant", TypicalServices.LineOfWorkFor("Tax accountant"));
        Assert.Equal("Tax preparer", TypicalServices.LineOfWorkFor("Tax preparation"));
        Assert.Equal("Heating and cooling", TypicalServices.LineOfWorkFor("HVAC"));
        Assert.Equal("Window cleaner", TypicalServices.LineOfWorkFor("Window cleaning"));
        // A word only counts at the start of a word: "outlaw" is no lawyer.
        Assert.Null(TypicalServices.LineOfWorkFor("Outlaw country band"));
        // Every word leads to a line of work that has a list, and is written as it is matched.
        Assert.All(TypicalServices.Words, w =>
        {
            Assert.True(TypicalServices.ByLineOfWork.ContainsKey(w.LineOfWork), w.LineOfWork);
            Assert.Equal(w.Start.Trim().ToLowerInvariant(), w.Start);
        });
        Assert.Equal(TypicalServices.Words.Count, TypicalServices.Words.Select(w => w.Start).Distinct().Count());
        Assert.Empty(TypicalServices.For("Astronaut"));
        Assert.Empty(TypicalServices.For(""));
        Assert.Empty(TypicalServices.For(null));
    }

    [Fact]
    public void The_question_screens_are_handed_every_list_under_its_line_of_work_in_lower_case()
    {
        using var data = JsonDocument.Parse(TypicalServices.Json());
        var lists = data.RootElement.GetProperty("lists").Deserialize<Dictionary<string, string[]>>()!;
        var words = data.RootElement.GetProperty("words").Deserialize<string[][]>()!;

        Assert.Equal(TypicalServices.ByLineOfWork.Count, lists.Count);
        Assert.All(lists.Keys, k => Assert.Equal(k.ToLowerInvariant(), k));
        Assert.Equal(TypicalServices.ByLineOfWork["Hair salon"], lists["hair salon"]);
        // The words in their order, each leading to a list the screen holds.
        Assert.Equal(TypicalServices.Words.Select(w => w.Start).ToArray(), words.Select(w => w[0]).ToArray());
        Assert.All(words, w => Assert.True(lists.ContainsKey(w[1]), w[1]));
        // Written into a script block of the page: nothing that could end it.
        Assert.DoesNotContain("<", TypicalServices.Json());
    }

    [Fact]
    public void Both_screens_that_ask_for_the_services_offer_the_boxes_and_the_answer_box_stays_what_is_saved()
    {
        var views = Path.Combine(RepoRoot(), "src", "IPRO.Web", "Views");
        Assert.Contains("@await Html.PartialAsync(\"_TypicalServices\", (\"fpProfession\", \"fpServices\"))", File.ReadAllText(Path.Combine(views, "FirstPages", "Index.cshtml")));
        Assert.Contains("@await Html.PartialAsync(\"_TypicalServices\", (\"suProfession\", \"suServices\"))", File.ReadAllText(Path.Combine(views, "Setup", "Business.cshtml")));

        var partial = File.ReadAllText(Path.Combine(views, "Shared", "_TypicalServices.cshtml"));
        Assert.Contains("data-typical-work=\"@Model.Work\"", partial);
        Assert.Contains("data-typical-answer=\"@Model.Answer\"", partial);
        Assert.Contains("<legend", partial);
        Assert.Contains("id=\"typicalServicesData\"", partial);
        Assert.Contains("~/js/typical-services.js", partial);
        // The boxes carry no name: a tick writes its line into the answer box, which is the one thing posted.
        Assert.DoesNotContain("name=", partial);

        var script = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "wwwroot", "js", "typical-services.js"));
        Assert.Contains("answer.value = text;", script);
        Assert.Contains("answer.addEventListener(\"input\", sync);", script);
        // The script goes by the same words, in the same order, as TypicalServices.LineOfWorkFor.
        Assert.Contains("padded.indexOf(\" \" + words[i][0]) >= 0", script);
        Assert.DoesNotContain("innerHTML", script);
    }

    // ---- a service line and its sentence ----

    [Fact]
    public void A_service_line_may_carry_a_sentence_after_its_name()
    {
        var line = ServiceLines.Parse("Panel upgrades: Replacing an old panel or adding room for new circuits.");
        Assert.Equal("Panel upgrades", line.Name);
        Assert.Equal("Replacing an old panel or adding room for new circuits.", line.Detail);
        Assert.True(line.HasDetail);

        // A name alone is drawn exactly as before.
        Assert.Equal(new ServiceLines.Line("Repairs", ""), ServiceLines.Parse("  Repairs "));
        // A colon that is part of a name (no space after it), or one too far in to be a name's end, splits nothing.
        Assert.False(ServiceLines.Parse("Open 9:00 to 5:00").HasDetail);
        Assert.False(ServiceLines.Parse(new string('a', ServiceLines.NameMax + 1) + ": too long to be a name").HasDetail);
        Assert.False(ServiceLines.Parse("Wills: ").HasDetail);

        Assert.Equal(new[] { "One", "Two" }, ServiceLines.Of("One: first.\r\n\r\nTwo\n").Select(l => l.Name).ToArray());
    }

    [Fact]
    public void A_see_all_link_leads_to_the_published_services_page_from_any_other_page()
    {
        var home = new WebsitePage { Id = 1, Slug = "home", IsHomePage = true, IsPublished = true };
        var services = new WebsitePage { Id = 2, Slug = "Services", IsPublished = true };
        var pages = new[] { home, services };

        Assert.Same(services, ServiceLines.PageToLinkTo(pages, home));
        Assert.Null(ServiceLines.PageToLinkTo(pages, services));
        services.IsPublished = false;
        Assert.Null(ServiceLines.PageToLinkTo(pages, home));
        Assert.Null(ServiceLines.PageToLinkTo(new[] { home }, home));
        Assert.Null(ServiceLines.PageToLinkTo(null, home));
    }

    [Theory]
    [InlineData("_ClassicManagedPage.cshtml", "classic-managed")]
    [InlineData("_ModernManagedPage.cshtml", "modern-page")]
    [InlineData("_EditorialManagedPage.cshtml", "editorial-page")]
    public void Each_layout_draws_a_services_sentence_under_its_name_and_the_see_all_link(string view, string root)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Views", "PublicWebsite", view));

        Assert.Contains("IPRO.Entities.ServiceLines.Of(block.Body)", text);
        Assert.Contains("IPRO.Entities.ServiceLines.PageToLinkTo(Model.Pages, Model.CurrentPage)", text);
        // Three layouts of a Services section, each with the sentence only where a line has one.
        Assert.Equal(3, Count(text, "HasDetail)"));
        Assert.Contains("<a href=\"@PageHref(allServices.Slug)\" lang=\"@en\">@IPRO.Entities.ServiceLines.SeeAll</a>", text);
        Assert.Contains("." + root + " .svc-detail {", text);
        Assert.Contains("." + root + " .svc-all a { color:var(--site-theme-ink); }", text);
    }

    // ---- what the writer keeps ----

    private const string Samples = "Repairs\nInstallations and replacements\nMaintenance and inspections";
    private const string Ticked = "Wiring and rewiring\nPanel upgrades\nLighting installation\nOutlets and switches\nTroubleshooting and repairs\nEV charger installation";

    private static FirstPagesWriter.Facts Electrician(string services) => new("3rd inc.", "Toronto", "ON", new FirstPagesAnswers
    {
        Profession = "Electrician", Services = services, Area = "Toronto and the GTA",
    });

    private static FirstPagesWriter.Block Services(int id, int pageId, string page, bool servicesPage) =>
        new(id, pageId, page, WebsiteBlockTypes.Services, "What we do", "The work we are called for most.", Samples, servicesPage);

    private static string Json(int id, string body) =>
        "{\"id\":" + id + ",\"heading\":\"What we do\",\"subheading\":\"Electrical work for homes and businesses.\",\"body\":\"" +
        body.Replace("\n", "\\n") + "\"}";

    private const string Full =
        "Wiring and rewiring: Running new wiring or replacing old wiring.\n" +
        "Panel upgrades: Replacing an old panel or adding room for new circuits.\n" +
        "Lighting installation: Putting in new light fixtures.\n" +
        "Outlets and switches: Adding, moving or replacing outlets and switches.\n" +
        "Troubleshooting and repairs: Finding the cause of an electrical problem and fixing it.\n" +
        "EV charger installation: Installing a charger for an electric vehicle.";

    [Fact]
    public void The_services_page_names_every_service_with_its_sentence_and_the_home_page_the_first_four()
    {
        var blocks = new[] { Services(1, 10, "Home", false), Services(2, 11, "Services", true) };
        // The Home page's draft came back with sentences and in another order: it follows the Services page all the same.
        var answer = "[" + Json(1, "Panel upgrades: Something.\nWiring and rewiring\nRepairs") + "," + Json(2, Full) + "]";

        var kept = FirstPagesWriter.Keep(answer, Electrician(Ticked), blocks).SelectMany(p => p.Blocks).ToDictionary(b => b.BlockId);

        Assert.Equal(Full, kept[2].Body);
        Assert.Equal("Wiring and rewiring\nPanel upgrades\nLighting installation\nOutlets and switches", kept[1].Body);
        Assert.Equal(FirstPagesWriter.HomeServices, kept[1].Body.Split('\n').Length);
    }

    [Fact]
    public void A_sentence_stays_only_on_the_services_page()
    {
        var home = Services(1, 10, "Home", false);
        var body = FirstPagesWriter.ServicesBody("Panel upgrades: Replacing an old panel.\nRepairs", home, "");

        Assert.Equal("Panel upgrades\nRepairs", body);
    }

    [Fact]
    public void A_sentence_that_states_what_the_owner_did_not_give_is_let_go_and_the_service_stays()
    {
        var page = Services(2, 11, "Services", true);
        var body = FirstPagesWriter.ServicesBody(
            "Panel upgrades: Replacing an old panel, by licensed electricians.\n" +
            "EV charger installation: Installing a 240 volt charger.\n" +
            "Lighting installation: Putting in new light fixtures.", page, "electrician toronto");

        Assert.Equal("Panel upgrades\nEV charger installation\nLighting installation: Putting in new light fixtures.", body);
    }

    [Fact]
    public void A_services_body_that_is_too_long_lets_its_sentences_go_from_the_last_line_up()
    {
        var page = Services(2, 11, "Services", true);
        var lines = Enumerable.Range(1, 12).Select(i => "Service number " + Words(i) + ": " + new string('x', 150) + ".").ToList();

        var body = FirstPagesWriter.ServicesBody(string.Join("\n", lines), page, "");

        Assert.True(body.Length <= FirstPagesWriter.BodyMax);
        var kept = ServiceLines.Of(body);
        Assert.Equal(12, kept.Count);
        Assert.True(kept[0].HasDetail);
        Assert.False(kept[^1].HasDetail);
        // No sentence is cut in the middle: one a line is whole or gone.
        Assert.All(kept.Where(l => l.HasDetail), l => Assert.EndsWith(".", l.Detail));
    }

    [Fact]
    public void A_sample_is_still_let_go_when_it_comes_back_with_a_sentence()
    {
        // 819's rule goes by the line's name now.
        Assert.Equal("Panel upgrades: Replacing an old panel.",
            FirstPagesWriter.OwnServices("Panel upgrades: Replacing an old panel.\nRepairs: Fixing what is broken.", Samples, Ticked.Replace("Troubleshooting and repairs\n", "")));
    }

    [Fact]
    public void The_writer_is_shown_which_services_section_is_the_services_page_and_told_what_each_gets()
    {
        var home = new WebsitePage { Id = 10, Title = "Home", Slug = "home", IsHomePage = true, SortOrder = 1 };
        home.Blocks.Add(new WebsiteContentBlock { Id = 1, BlockType = WebsiteBlockTypes.Services, Heading = "What we do", Body = Samples, IsVisible = true });
        var services = new WebsitePage { Id = 11, Title = "Services", Slug = " Services ", SortOrder = 2 };
        services.Blocks.Add(new WebsiteContentBlock { Id = 2, BlockType = WebsiteBlockTypes.Services, Heading = "What we do", Body = Samples, IsVisible = true });

        var blocks = FirstPagesWriter.BlocksOf(new[] { home, services });

        Assert.False(blocks.Single(b => b.Id == 1).ServicesPage);
        Assert.True(blocks.Single(b => b.Id == 2).ServicesPage);
        var message = FirstPagesWriter.UserMessage(Electrician(Ticked), blocks);
        Assert.Equal(1, Count(message, "\"detail\":\"full\""));

        Assert.Contains("A Services block marked \\\"detail\\\": \\\"full\\\" (the Services page) gives EVERY service the owner".Replace("\\\"", "\""), FirstPagesWriter.SystemPrompt);
        Assert.Contains("then ONE plain sentence of at most twenty words", FirstPagesWriter.SystemPrompt);
        Assert.Contains("A Services block without that mark gives the names only", FirstPagesWriter.SystemPrompt);
        Assert.Contains("or anything about this business the owner did not give", FirstPagesWriter.SystemPrompt);
    }

    // ---- the model that writes ----

    [Fact]
    public void Sonnet_5_6_drafts_first_pages_and_a_setting_can_name_another_model()
    {
        // Decision 98 (2027-01-01): the owner chose it after reading its drafts on the work PC.
        Assert.Equal("claude-sonnet-5-6", AnthropicAiSuggestionService.FirstPagesDefaultModel);
        Assert.Equal("claude-sonnet-5-6", AnthropicAiSuggestionService.FirstPagesModelOf(new AiSettings()));
        Assert.Equal("claude-sonnet-5-6", AnthropicAiSuggestionService.FirstPagesModelOf(new AiSettings { FirstPagesModel = "  " }));
        Assert.Equal("claude-haiku-4-5-20251001", AnthropicAiSuggestionService.FirstPagesModelOf(new AiSettings { FirstPagesModel = " claude-haiku-4-5-20251001 " }));
        // A model that thinks first is given room for it and an effort level; the first one takes neither.
        Assert.False(AnthropicAiSuggestionService.ThinksByDefault("claude-haiku-4-5-20251001"));
        Assert.True(AnthropicAiSuggestionService.ThinksByDefault("claude-sonnet-5-6"));
        Assert.True(AnthropicAiSuggestionService.FirstPagesThinkingMaxTokens > AnthropicAiSuggestionService.FirstPagesMaxTokens);

        var service = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Business", "Services", "AnthropicAiSuggestionService.cs"));
        // The answer's text is read by the kind of block, not by its place: a thinking block may come first.
        Assert.Contains("kind.GetString() == \"text\"", service);
        Assert.DoesNotContain("GetProperty(\"content\")[0]", service);
        Assert.Contains("payload[\"output_config\"] = new { effort = \"medium\" }", service);
    }

    [Fact]
    public void A_declined_request_is_run_again_on_the_recommended_substitute_and_a_refusal_is_not_read_as_wording()
    {
        // The models that can decline take the parameter; the Haiku models do not.
        Assert.True(AnthropicAiSuggestionService.TakesFallbacks("claude-sonnet-5-6"));
        Assert.True(AnthropicAiSuggestionService.TakesFallbacks("claude-sonnet-5-5"));
        Assert.True(AnthropicAiSuggestionService.TakesFallbacks("claude-opus-5-6"));
        Assert.False(AnthropicAiSuggestionService.TakesFallbacks("claude-haiku-5-5"));
        Assert.False(AnthropicAiSuggestionService.TakesFallbacks("claude-haiku-4-5-20251001"));
        Assert.False(AnthropicAiSuggestionService.TakesFallbacks("claude-sonnet-5"));
        Assert.Equal("server-side-fallback-2026-07-01", AnthropicAiSuggestionService.FallbackBeta);

        var service = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Business", "Services", "AnthropicAiSuggestionService.cs"));
        Assert.Contains("if (fallbacks) payload[\"fallbacks\"] = \"default\";", service);
        Assert.Contains("if (fallbacks) request.Headers.Add(\"anthropic-beta\", FallbackBeta);", service);
        // The other helpers keep the service's own model and are sent neither field.
        Assert.Contains("var fallbacks = useModel != Model && TakesFallbacks(useModel);", service);
        Assert.Contains("stop.GetString() == \"refusal\"", service);
    }

    [Fact]
    public void A_change_of_the_line_of_work_takes_out_the_earlier_trades_ticked_lines_only_when_the_field_is_left()
    {
        // The owner's local test, 2027-01-01: a salon was left listing "Leak repairs".
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "wwwroot", "js", "typical-services.js"));
        Assert.Contains("work.addEventListener(\"change\", settle);", script);
        Assert.Contains("work.addEventListener(\"input\", draw);", script);
        Assert.Contains("if (found !== null && settled !== null && found.name !== settled.name)", script);
        // A line the new trade offers too stays; so does anything that is not exactly one of the earlier boxes.
        Assert.Contains("return gone.indexOf(key) < 0 || stays.indexOf(key) >= 0;", script);
        // No trade matched: nothing is taken out, and the earlier trade is still the one remembered.
        Assert.Contains("if (found !== null) settled = found;", script);
    }

    private static string Words(int n) => new[] { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve" }[n];

    private static int Count(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
