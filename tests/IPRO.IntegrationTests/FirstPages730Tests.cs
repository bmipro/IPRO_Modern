using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 730 (decision 74, 2026-12-20): the AI drafts a new adviser's first pages from their own answers, for any profession;
// nothing on the website changes until the adviser uses a page; nothing the adviser did not give is stated.
public class FirstPages730Tests
{
    [Fact]
    public void A_profession_names_the_work_and_sits_on_one_of_the_four_editions()
    {
        Assert.Equal("Generic", Professions.EditionFor("plumber"));
        Assert.Equal("Accountants", Professions.EditionFor(" Bookkeeper "));
        Assert.Equal("Insurance / Financial", Professions.EditionFor("Financial planner"));
        Assert.Equal("Mortgage", Professions.EditionFor("MORTGAGE BROKER"));
        Assert.Equal("Generic", Professions.EditionFor("Beekeeper"));   // typed, not listed
        Assert.Equal("Generic", Professions.EditionFor(null));
        // Every edition a profession names is one the product ships.
        Assert.All(Professions.Offered, o => Assert.Contains(o.Edition, StarterBusinessTypes.Known));
        Assert.True(Professions.Offered.Count >= 70);
        Assert.Equal(Professions.Offered.Count, Professions.Offered.Select(o => o.Name.ToLowerInvariant()).Distinct().Count());
        // What is stored is one plain line of at most 80 characters.
        Assert.Equal("Dog walker and sitter", Professions.Clean("  Dog <b>walker</b>\n and   sitter "));
        Assert.Equal(Professions.MaxLength, Professions.Clean(new string('x', 300)).Length);
        // The adviser's own edition comes first in the list a form offers.
        Assert.Equal("Mortgage broker", Professions.NamesFor("Mortgage").First());
    }

    private static readonly FirstPagesWriter.Facts PlumberFacts = new("Harbour Plumbing", "Halifax", "NS", new FirstPagesAnswers
    {
        Profession = "Plumber", Services = "Leak repair\nWater heaters\nDrain cleaning", Area = "Halifax and Dartmouth",
        YearsInBusiness = 12, WhoYouHelp = "Homeowners and small landlords", SetsYouApart = "Same-day call-backs. Licensed and insured.",
    });

    private static FirstPagesWriter.Block Block(int id, string type = "Text", string heading = "About us", string body = "We take pride in doing careful work.") =>
        new(id, 7, "About", type, heading, "Experienced and easy to reach.", body);

    [Fact]
    public void Only_what_the_adviser_gave_is_sent_and_the_rules_are_in_the_instructions()
    {
        var message = FirstPagesWriter.UserMessage(PlumberFacts, new[] { Block(41) });
        Assert.Contains("Business name: Harbour Plumbing", message);
        Assert.Contains("Line of work: Plumber", message);
        Assert.Contains("Based in: Halifax, NS", message);
        Assert.Contains("Years in business: 12", message);
        Assert.Contains("\"id\":41", message);
        // A question left empty is not sent as a line at all.
        var bare = FirstPagesWriter.UserMessage(new("Bare Co", "", "", new FirstPagesAnswers { Services = "Tutoring" }), new[] { Block(1) });
        Assert.DoesNotContain("Area served", bare);
        Assert.DoesNotContain("Years in business", bare);
        Assert.DoesNotContain("Based in", bare);

        Assert.Contains("Use ONLY the facts given", FirstPagesWriter.SystemPrompt);
        Assert.Contains("Never invent or imply a number", FirstPagesWriter.SystemPrompt);
        Assert.Contains("no HTML", FirstPagesWriter.SystemPrompt);
        // Found on the first real drafts (staging, 2026-12-20): told to keep each block's length, the AI edited the
        // starter text by a word or two. It is told to write, block kind by block kind.
        Assert.Contains("WRITE NEW WORDING", FirstPagesWriter.SystemPrompt);
        Assert.Contains("Do not lightly edit the placeholder", FirstPagesWriter.SystemPrompt);
        Assert.Contains("Do not keep the placeholder's subheading", FirstPagesWriter.SystemPrompt);   // "Experienced, ..." stayed on staging
        Assert.Contains("a service, tool or method the owner did not list", FirstPagesWriter.SystemPrompt);
        // The owner's own try on staging (2026-12-21, snow removal): a slogan sat in the list of services, the About
        // page's two paragraphs ran together, and its second block kept the placeholder about confidentiality.
        Assert.Contains("a slogan or a promise", FirstPagesWriter.SystemPrompt);
        Assert.Contains("ONE paragraph of three to five", FirstPagesWriter.SystemPrompt);
        Assert.Contains("A second Text block on the About page", FirstPagesWriter.SystemPrompt);
        // The live walk with the owner (2026-12-22, an accountant): 'CPA' came back as 'We are CPAs', and the services
        // line and the call to action kept their placeholders.
        Assert.Contains("never 'CPAs' or 'our CPAs'", FirstPagesWriter.SystemPrompt);
        Assert.Contains("do not keep a placeholder such as 'Solutions designed around your needs'", FirstPagesWriter.SystemPrompt);
        Assert.Contains("Write a CallToAction's", FirstPagesWriter.SystemPrompt);
    }

    [Fact]
    public void A_passage_that_states_a_number_or_a_claim_the_adviser_did_not_give_is_not_kept()
    {
        var blocks = new[] { Block(1), Block(2), Block(3), Block(4), Block(5), Block(6) };
        const string answer = "Here you go:\n[" +
            "{\"id\":1,\"heading\":\"Plumbing in Halifax and Dartmouth\",\"subheading\":\"12 years of careful work\",\"body\":\"We look after homeowners and small landlords. Licensed and insured.\"}," +
            "{\"id\":2,\"heading\":\"Trusted since 1998\",\"subheading\":\"\",\"body\":\"Over 5,000 happy customers.\"}," +          // invented numbers
            "{\"id\":3,\"heading\":\"Award-winning service\",\"subheading\":\"\",\"body\":\"Every job is guaranteed.\"}," +             // claims not given
            "{\"id\":4,\"heading\":\"<b>Call us</b> today\",\"subheading\":\"We <i>answer</i>\",\"body\":\"Line one\\n\\n<script>x</script>Line two\"}," +
            "{\"id\":5,\"heading\":\"About us\",\"subheading\":\"Experienced and easy to reach.\",\"body\":\"We take pride in doing careful work.\"}," +   // unchanged
            "{\"id\":99,\"heading\":\"Not a block of this site\",\"subheading\":\"\",\"body\":\"x\"}," +
            "{\"id\":1,\"heading\":\"A second answer for the same block\",\"subheading\":\"\",\"body\":\"x\"}]";

        var page = Assert.Single(FirstPagesWriter.Keep(answer, PlumberFacts, blocks));
        Assert.Equal(7, page.PageId);
        Assert.Equal(new[] { 1, 4 }, page.Blocks.Select(b => b.BlockId));
        Assert.Equal("12 years of careful work", page.Blocks[0].Subheading);   // 12 and "licensed", "insured" are the adviser's own
        Assert.Equal("Call us today", page.Blocks[1].Heading);
        Assert.Equal("We answer", page.Blocks[1].Subheading);
        Assert.Equal("Line one\nx Line two", page.Blocks[1].Body);

        // An answer that cannot be read keeps nothing.
        Assert.Empty(FirstPagesWriter.Keep("I am sorry, I cannot help with that.", PlumberFacts, blocks));
        Assert.Empty(FirstPagesWriter.Keep("[{\"id\":1,", PlumberFacts, blocks));
        Assert.Empty(FirstPagesWriter.Keep(null, PlumberFacts, blocks));
        // A claim word the block already carried is not a new claim.
        var carried = Block(8, body: "Our work is guaranteed.");
        Assert.Single(FirstPagesWriter.Keep("[{\"id\":8,\"heading\":\"Our promise\",\"subheading\":\"\",\"body\":\"Our plumbing work is guaranteed.\"}]", PlumberFacts, new[] { carried }));
        // The years the adviser gave may be stated as years in business or of experience; with no years given, neither may.
        const string years = "[{\"id\":1,\"heading\":\"Plumbing in Halifax\",\"subheading\":\"12 years of experience, 12 years in business\",\"body\":\"\"}]";
        Assert.Single(FirstPagesWriter.Keep(years, PlumberFacts, blocks));
        // A word of the same family as the adviser's own is theirs ("Licensed" allows "licence"), and "designation" beside
        // a name they gave is not a new claim; a family they never used still is.
        Assert.Single(FirstPagesWriter.Keep("[{\"id\":1,\"heading\":\"Plumbing in Halifax\",\"subheading\":\"We hold a plumbing licence and bring that designation to every job\",\"body\":\"\"}]", PlumberFacts, blocks));
        Assert.Empty(FirstPagesWriter.Keep("[{\"id\":1,\"heading\":\"Plumbing in Halifax\",\"subheading\":\"Certified and bonded\",\"body\":\"\"}]", PlumberFacts, blocks));
        var noYears = PlumberFacts with { Answers = new FirstPagesAnswers { Profession = "Plumber" } };
        Assert.Empty(FirstPagesWriter.Keep("[{\"id\":1,\"heading\":\"Plumbing in Halifax\",\"subheading\":\"Many years of experience\",\"body\":\"\"}]", noYears, blocks));
    }

    [Fact]
    public async Task The_draft_is_held_beside_the_pages_and_a_page_changes_only_when_the_adviser_uses_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "p730", "p730@example.test");
        var otherId = await Lock583.SeedAgentAsync(testDb, "q730", "q730@example.test");
        int homeId, aboutId, heroId, aboutBlockId, formBlockId;
        await using (var db = testDb.CreateContext())
        {
            (homeId, aboutId, heroId, aboutBlockId, formBlockId) = await SeedSiteAsync(db, agentId);
            await SeedSiteAsync(db, otherId);
            Assert.True(await FirstPagesController.OfferedAsync(db, agentId, DateTime.UtcNow));
            Assert.False(await FirstPagesController.OfferedAsync(db, agentId, DateTime.UtcNow.AddDays(FirstPagesController.OfferedForDays + 1)));
        }

        // Nothing typed: nothing is saved and nothing is sent.
        await using (var db = testDb.CreateContext())
        {
            Assert.IsType<RedirectToActionResult>(await Controller(db, agentId).Answers(new FirstPagesController.AnswersForm { Profession = "Plumber" }));
            Assert.False(await db.FirstPagesDrafts.AnyAsync());
        }

        int draftId;
        await using (var db = testDb.CreateContext())
        {
            await Controller(db, agentId).Answers(new FirstPagesController.AnswersForm
            {
                Profession = " Plumber ", Services = "Leak repair\r\nWater heaters", Area = "Halifax", YearsInBusiness = 12, WhoYouHelp = "Homeowners",
            });
            var draft = await db.FirstPagesDrafts.SingleAsync();
            draftId = draft.Id;
            Assert.Equal(FirstPagesStatus.Writing, draft.Status);
            Assert.Equal("Leak repair\nWater heaters", draft.Answers().Services);
            Assert.Equal("Plumber", (await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId)).Profession);
            Assert.False(await FirstPagesController.OfferedAsync(db, agentId, DateTime.UtcNow));
            // A second press makes no second draft.
            await Controller(db, agentId).Answers(new FirstPagesController.AnswersForm { Services = "Other" });
            Assert.Equal(1, await db.FirstPagesDrafts.CountAsync());
        }

        var ai = new PagesAi
        {
            Answer = "[{\"id\":" + heroId + ",\"heading\":\"Plumbing help in Halifax\",\"subheading\":\"For homeowners, 12 years on\",\"body\":\"\"}," +
                     "{\"id\":" + aboutBlockId + ",\"heading\":\"About our plumbing work\",\"subheading\":\"Careful and on time\",\"body\":\"We repair leaks and fit water heaters for homeowners in Halifax.\"}," +
                     "{\"id\":" + formBlockId + ",\"heading\":\"A form is not a block we showed\",\"subheading\":\"\",\"body\":\"x\"}]",
        };
        await using (var db = testDb.CreateContext())
        {
            await new FirstPagesJob(db, ai, NullLogger<FirstPagesJob>.Instance).WriteAsync(draftId);
        }
        Assert.Equal(1, ai.Calls);
        Assert.Contains("Line of work: Plumber", ai.UserMessages.Single());
        Assert.DoesNotContain("p730@example.test", ai.UserMessages.Single());
        Assert.DoesNotContain("\"id\":" + formBlockId + ",", ai.UserMessages.Single());   // a form block is never shown to the AI

        await using (var db = testDb.CreateContext())
        {
            var draft = await db.FirstPagesDrafts.AsNoTracking().SingleAsync();
            Assert.Equal(FirstPagesStatus.Ready, draft.Status);
            Assert.Equal(new[] { homeId, aboutId }, draft.Proposal().Select(p => p.PageId));
            Assert.DoesNotContain(draft.Proposal().SelectMany(p => p.Blocks), b => b.BlockId == formBlockId);
            // The website has not changed.
            Assert.Equal("Good work starts with a conversation.", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == heroId)).Heading);
            Assert.True(await FirstPagesController.WaitingAsync(db, agentId));
            Assert.Equal(1, (await db.AiAdviserDailyUsages.AsNoTracking().SingleAsync(u => u.AgentUserId == agentId)).CallCount);
            // The review shows each proposed block beside the block as it is.
            var screen = Assert.IsType<FirstPagesController.ScreenModel>(Assert.IsType<ViewResult>(await Controller(db, agentId).Index()).Model);
            Assert.Equal(2, screen.Pages.Count);
            Assert.Equal("Good work starts with a conversation.", screen.Pages[0].Blocks.Single().Now.Heading);
            Assert.Equal("Plumbing help in Halifax", screen.Pages[0].Blocks.Single().Proposed.Heading);
        }

        // Another adviser cannot use it, on this adviser's page or their own.
        await using (var db = testDb.CreateContext())
        {
            await Controller(db, otherId).Use(homeId);
            Assert.Equal("Good work starts with a conversation.", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == heroId)).Heading);
        }

        await using (var db = testDb.CreateContext())
        {
            await Controller(db, agentId).Use(homeId);
            var hero = await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == heroId);
            Assert.Equal("Plumbing help in Halifax", hero.Heading);
            Assert.Equal("For homeowners, 12 years on", hero.Subheading);
            Assert.Equal("Get in touch", hero.ButtonText);   // a button is not the AI's to change
            Assert.Equal("/contact", hero.ButtonUrl);
            // The other page is still as it was, and the draft still waits for it.
            Assert.Equal("About us", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == aboutBlockId)).Heading);
            Assert.Equal(FirstPagesStatus.Ready, (await db.FirstPagesDrafts.AsNoTracking().SingleAsync()).Status);
        }
        await using (var db = testDb.CreateContext())
        {
            await Controller(db, agentId).Keep(aboutId);
            Assert.Equal("About us", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == aboutBlockId)).Heading);
            Assert.Equal(FirstPagesStatus.Done, (await db.FirstPagesDrafts.AsNoTracking().SingleAsync()).Status);
            // A page already decided is not written a second time.
            await Controller(db, agentId).Use(aboutId);
            Assert.Equal("About us", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == aboutBlockId)).Heading);
            Assert.False(await FirstPagesController.WaitingAsync(db, agentId));
        }

        // Start again (the owner, 2026-12-20): from a finished draft back to the questions with the earlier answers
        // filled in; the same row is written again, the earlier wording is not offered a second time, and a page
        // taken with Use this keeps what it took.
        await using (var db = testDb.CreateContext())
        {
            var heroNow = (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == heroId)).Heading;
            await Controller(db, agentId).StartAgain();
            Assert.Equal(FirstPagesStatus.Asking, (await db.FirstPagesDrafts.AsNoTracking().SingleAsync()).Status);
            var screen = Assert.IsType<FirstPagesController.ScreenModel>(Assert.IsType<ViewResult>(await Controller(db, agentId).Index()).Model);
            Assert.Equal("Plumber", screen.Form.Profession);
            Assert.False(string.IsNullOrWhiteSpace(screen.Form.Services));

            await Controller(db, agentId).Answers(new FirstPagesController.AnswersForm { Profession = "Plumber", Services = "Drain cleaning" });
            var again = await db.FirstPagesDrafts.AsNoTracking().SingleAsync();
            Assert.Equal(draftId, again.Id);
            Assert.Equal(FirstPagesStatus.Writing, again.Status);
            Assert.Empty(again.Proposal());
            Assert.Equal("Drain cleaning", again.Answers().Services);
            Assert.Equal(heroNow, (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == heroId)).Heading);
            // While it is being written, Start again does nothing.
            await Controller(db, agentId).StartAgain();
            Assert.Equal(FirstPagesStatus.Writing, (await db.FirstPagesDrafts.AsNoTracking().SingleAsync()).Status);
        }
        await using (var db = testDb.CreateContext())
        {
            await new FirstPagesJob(db, ai, NullLogger<FirstPagesJob>.Instance).WriteAsync(draftId);
            Assert.Equal(2, ai.Calls);
            Assert.Equal(2, (await db.AiAdviserDailyUsages.AsNoTracking().SingleAsync(u => u.AgentUserId == agentId)).CallCount);   // each draft counts
        }
        // Skipped is not final either: Skip from the questions, then back to them.
        await using (var db = testDb.CreateContext())
        {
            await Controller(db, agentId).StartAgain();
            await Controller(db, agentId).Skip();
            Assert.Equal(FirstPagesStatus.Skipped, (await db.FirstPagesDrafts.AsNoTracking().SingleAsync()).Status);
            await Controller(db, agentId).StartAgain();
            Assert.Equal(FirstPagesStatus.Asking, (await db.FirstPagesDrafts.AsNoTracking().SingleAsync()).Status);
        }
    }

    [Fact]
    public async Task With_AI_off_nothing_is_sent_and_an_answer_with_nothing_usable_leaves_the_pages_alone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var offId = await Lock583.SeedAgentAsync(testDb, "off730", "off730@example.test");
        var badId = await Lock583.SeedAgentAsync(testDb, "bad730", "bad730@example.test");
        var skipId = await Lock583.SeedAgentAsync(testDb, "skip730", "skip730@example.test");
        int heroId;
        await using (var db = testDb.CreateContext())
        {
            await SeedSiteAsync(db, offId);
            (_, _, heroId, _, _) = await SeedSiteAsync(db, badId);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE `AgentUsers` SET `AiDisabled` = 1 WHERE `Id` = {offId}");
        }

        await using (var db = testDb.CreateContext())
        {
            Assert.False(await FirstPagesController.OfferedAsync(db, offId, DateTime.UtcNow));
            await Controller(db, offId).Answers(new FirstPagesController.AnswersForm { Services = "Tutoring" });
            Assert.False(await db.FirstPagesDrafts.AnyAsync(d => d.AgentUserId == offId));   // refused at the screen
            // Even a draft row that got there another way sends nothing.
            db.FirstPagesDrafts.Add(new FirstPagesDraft { AgentUserId = offId, AnswersJson = "{\"Services\":\"Tutoring\"}" });
            db.FirstPagesDrafts.Add(new FirstPagesDraft { AgentUserId = badId, AnswersJson = "{\"Services\":\"Tutoring\"}" });
            await db.SaveChangesAsync();
        }

        var ai = new PagesAi { Answer = "[{\"id\":" + heroId + ",\"heading\":\"Rated number one since 1990\",\"subheading\":\"\",\"body\":\"\"}]" };
        await using (var db = testDb.CreateContext())
        {
            foreach (var id in await db.FirstPagesDrafts.AsNoTracking().Select(d => d.Id).ToListAsync())
                await new FirstPagesJob(db, ai, NullLogger<FirstPagesJob>.Instance).WriteAsync(id);
        }
        Assert.Equal(1, ai.Calls);   // the AI-off account's draft never reached it
        await using (var db = testDb.CreateContext())
        {
            Assert.All(await db.FirstPagesDrafts.AsNoTracking().ToListAsync(), d => Assert.Equal(FirstPagesStatus.Failed, d.Status));
            Assert.Equal("Good work starts with a conversation.", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == heroId)).Heading);
            // A stand-in AI that writes no pages (the interface's own answer) ends the same way.
            db.FirstPagesDrafts.Add(new FirstPagesDraft { AgentUserId = skipId, AnswersJson = "{\"Services\":\"Tutoring\"}" });
            await db.SaveChangesAsync();
        }

        // Skip is remembered, and the Dashboard stops offering.
        await using (var db = testDb.CreateContext())
        {
            db.FirstPagesDrafts.Remove(await db.FirstPagesDrafts.SingleAsync(d => d.AgentUserId == skipId));
            await db.SaveChangesAsync();
            Assert.True(await FirstPagesController.OfferedAsync(db, skipId, DateTime.UtcNow));
            Assert.IsType<RedirectResult>(await Controller(db, skipId).Skip());
            Assert.Equal(FirstPagesStatus.Skipped, (await db.FirstPagesDrafts.AsNoTracking().SingleAsync(d => d.AgentUserId == skipId)).Status);
            Assert.False(await FirstPagesController.OfferedAsync(db, skipId, DateTime.UtcNow));
        }

        // A draft left "Writing" past the limit is shown as failed, not as a spinner for ever.
        await using (var db = testDb.CreateContext())
        {
            var stuck = await db.FirstPagesDrafts.SingleAsync(d => d.AgentUserId == skipId);
            stuck.Status = FirstPagesStatus.Writing;
            stuck.UpdatedAt = DateTime.UtcNow - FirstPagesController.WritingLimit - TimeSpan.FromMinutes(1);
            await db.SaveChangesAsync();
            await Controller(db, skipId).Index();
            Assert.Equal(FirstPagesStatus.Failed, (await db.FirstPagesDrafts.AsNoTracking().SingleAsync(d => d.AgentUserId == skipId)).Status);
        }
    }

    [Fact]
    public void The_screen_says_where_the_answers_go_and_the_guide_and_the_Dashboard_name_it()
    {
        var screen = Lock583.Read(@"src\IPRO.Web\Views\FirstPages\Index.cshtml");
        Assert.Contains("Your answers are sent to our AI provider, Anthropic (United States), to draft your pages. Nothing is published until you approve it.", screen);
        Assert.Contains("Skip: I will write my own pages", screen);
        Assert.Contains("Use this", screen);
        Assert.Contains("Keep what I have", screen);
        Assert.Contains("## Write My First Pages", Lock583.Read(@"DOCS\04_WEBSITE_BUILDER.md"));
        Assert.Contains("\"write-my-first-pages\"", Lock583.Read(@"src\IPRO.Web\Infrastructure\HelpLinks.cs"));
        Assert.Contains("href=\"/portal/FirstPages\"", Lock583.Read(@"src\IPRO.Web\Views\Dashboard\Index.cshtml"));
        // The job never retries: one account, one call.
        Assert.Contains("[Hangfire.AutomaticRetry(Attempts = 0)]", Lock583.Read(@"src\IPRO.Scheduler\FirstPagesJob.cs"));
    }

    private static async Task<(int HomeId, int AboutId, int HeroId, int AboutBlockId, int FormBlockId)> SeedSiteAsync(IPRODbContext db, int agentId)
    {
        var agent = await db.AgentUsers.SingleAsync(a => a.Id == agentId);
        agent.CompanyName = "Harbour Plumbing"; agent.City = "Halifax"; agent.Province = "NS"; agent.BusinessType = "Generic";
        var template = new WebsiteTemplate { TemplateKey = ($"fp-{Guid.NewGuid():N}")[..16], Name = "FP", BusinessType = "Generic" };
        db.Add(template);
        await db.SaveChangesAsync();
        var site = new AgentWebsite { AgentUserId = agentId, TemplateId = template.Id, IsPublished = true };
        db.AgentWebsites.Add(site);
        await db.SaveChangesAsync();
        var hero = new WebsiteContentBlock { BlockType = WebsiteBlockTypes.Hero, Heading = "Good work starts with a conversation.", Subheading = "Tell us what you need.", ButtonText = "Get in touch", ButtonUrl = "/contact", SortOrder = 0 };
        var about = new WebsiteContentBlock { BlockType = WebsiteBlockTypes.Text, Heading = "About us", Subheading = "Experienced and easy to reach.", Body = "We take pride in doing careful work.", SortOrder = 0 };
        var form = new WebsiteContentBlock { BlockType = WebsiteBlockTypes.NewsletterSignup, Heading = "Stay in the loop", SortOrder = 1 };
        var home = new WebsitePage { AgentWebsiteId = site.Id, Title = "Home", Slug = "home", NavigationLabel = "Home", IsHomePage = true, SortOrder = 0, Blocks = { hero } };
        var aboutPage = new WebsitePage { AgentWebsiteId = site.Id, Title = "About", Slug = "about", NavigationLabel = "About", SortOrder = 1, Blocks = { about, form } };
        // A page the draft does not cover.
        var other = new WebsitePage { AgentWebsiteId = site.Id, Title = "Testimonials", Slug = "testimonials", NavigationLabel = "Testimonials", SortOrder = 2,
            Blocks = { new WebsiteContentBlock { BlockType = WebsiteBlockTypes.Text, Heading = "Kind words", SortOrder = 0 } } };
        db.WebsitePages.AddRange(home, aboutPage, other);
        await db.SaveChangesAsync();
        return (home.Id, aboutPage.Id, hero.Id, about.Id, form.Id);
    }

    private static FirstPagesController Controller(IPRODbContext db, int agentId)
    {
        var controller = new FirstPagesController(db);
        var ctx = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test")) };
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        controller.TempData = new TempDataDictionary(ctx, new NoTempData());
        return controller;
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class PagesAi : IAiSuggestionService
    {
        public string? Answer { get; init; }
        public int Calls { get; private set; }
        public List<string> UserMessages { get; } = new();
        public Task<AiActionReasonResult> DraftFirstPagesAsync(string systemPrompt, string userMessage, CancellationToken cancellationToken = default)
        {
            Calls++;
            UserMessages.Add(userMessage);
            return Task.FromResult(new AiActionReasonResult(Answer, 900, 600));
        }
        public Task<AiActionReasonResult> GenerateActionReasonAsync(string situation, CancellationToken cancellationToken = default) => Task.FromResult(AiActionReasonResult.Empty);
        public Task<AiActionReasonResult> DraftSocialPostAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default) => Task.FromResult(AiActionReasonResult.Empty);
        public Task<AiNewsletterDraftResult> DraftNewsletterAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default) => Task.FromResult(AiNewsletterDraftResult.Empty);
        public Task<AiBlogPostDraftResult> DraftBlogPostAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default) => Task.FromResult(AiBlogPostDraftResult.Empty);
    }
}
