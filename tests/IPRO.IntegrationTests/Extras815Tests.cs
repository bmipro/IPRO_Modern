using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 815 (decision 88, the owner 2026-12-29: "Yes, add it"): the finish list's line "Pages you may not need".
// Staging walk 2 showed a hair salon and a plumber the starter pages written for advice businesses (Free Newsletter,
// Request Meeting, Resources with ten articles). The line offers to hide them: unpublished, never deleted. It is
// offered on the Generic edition to every kind of business but a professional office; a button that opened Request
// Meeting is pointed at the Contact page before that page is hidden.
public class Extras815Tests
{
    private static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    // An account with the starter pages that matter here: Home (with the starter "Request a meeting" button), Contact,
    // Free Newsletter, Request Meeting, and Resources with a group page and two articles beneath it.
    private static async Task<int> AccountAsync(IPRODbContext db, string edition, string profession, bool contact = true)
    {
        var (agentId, siteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var agent = await db.AgentUsers.FirstAsync(a => a.Id == agentId);
        agent.BusinessType = edition;
        agent.Profession = profession;
        WebsitePage P(string title, string slug, int order, bool home = false) => new()
        {
            AgentWebsiteId = siteId, Title = title, Slug = slug, NavigationLabel = title, IsHomePage = home, IsPublished = true, ShowInNavigation = true, SortOrder = order
        };
        var home = P("Home", "home", 0, true);
        var newsletter = P("Free Newsletter", "free-newsletter", 4);
        var meeting = P("Request Meeting", "request-meeting", 5);
        var resources = P("Resources", "resources", 6);
        db.AddRange(home, newsletter, meeting, resources);
        if (contact) db.Add(P("Contact", "contact", 3));
        await db.SaveChangesAsync();
        var group = P("Working Together", "working-together", 0);
        group.ParentPageId = resources.Id;
        db.Add(group);
        await db.SaveChangesAsync();
        var one = P("What to Expect", "what-to-expect", 0);
        one.ParentPageId = group.Id;
        var two = P("Questions Worth Asking", "questions-worth-asking", 1);
        two.ParentPageId = resources.Id;
        db.AddRange(one, two);
        db.Add(new WebsiteContentBlock { WebsitePageId = home.Id, BlockType = WebsiteBlockTypes.CallToAction, Heading = "Ready to talk it through?", ButtonText = "Request a meeting", ButtonUrl = "/request-meeting", SortOrder = 3, IsVisible = true });
        db.Add(new WebsiteContentBlock { WebsitePageId = home.Id, BlockType = WebsiteBlockTypes.Hero, Heading = "Good work", ButtonText = "Get in touch", ButtonUrl = "/contact", SortOrder = 0, IsVisible = true });
        var draft = new FirstPagesDraft { AgentUserId = agentId, Status = FirstPagesStatus.Done };
        draft.Set(new FirstPagesAnswers { Profession = profession, Setup = SetupSteps.Done });
        db.Add(draft);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return agentId;
    }

    private static async Task<string[]> PublishedAsync(IPRODbContext db, int agentId)
    {
        db.ChangeTracker.Clear();
        return await db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsite.AgentUserId == agentId && p.IsPublished).OrderBy(p => p.Slug).Select(p => p.Slug).ToArrayAsync();
    }

    [Fact]
    public async Task The_line_is_offered_to_a_trade_and_not_to_an_office_or_an_adviser()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        var salon = await AccountAsync(db, Professions.Generic, "Hair salon");
        var extras = await SetupController.ExtrasAsync(db, salon);
        Assert.Equal(new[] { "free-newsletter", "request-meeting", "resources" }, extras.Select(e => e.Slug).ToArray());
        Assert.Equal(new[] { 1, 1, 4 }, extras.Select(e => e.Pages).ToArray());            // Resources, a group and two articles
        Assert.All(extras, e => Assert.True(e.Shown));
        Assert.Equal("Free Newsletter", extras[0].Title);

        // A typed trade (814) and a trade nobody knows are offered it too; a lawyer's office and the financial editions are not.
        Assert.Equal(3, (await SetupController.ExtrasAsync(db, await AccountAsync(db, Professions.Generic, "Plumbing and drain cleaning"))).Count);
        Assert.Equal(3, (await SetupController.ExtrasAsync(db, await AccountAsync(db, Professions.Generic, "Estate liquidator"))).Count);
        Assert.Empty(await SetupController.ExtrasAsync(db, await AccountAsync(db, Professions.Generic, "Lawyer")));
        Assert.Empty(await SetupController.ExtrasAsync(db, await AccountAsync(db, Professions.Accountants, "Accountant")));
        Assert.Empty(await SetupController.ExtrasAsync(db, await AccountAsync(db, Professions.InsuranceFinancial, "Hair salon")));
        Assert.Empty(await SetupController.ExtrasAsync(db, 987654));
    }

    [Fact]
    public async Task Hiding_unpublishes_the_chosen_pages_and_everything_under_them_and_deletes_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var salon = await AccountAsync(db, Professions.Generic, "Hair salon");
        var before = await db.WebsitePages.CountAsync(p => p.AgentWebsite.AgentUserId == salon);

        var (hidden, notes) = await SetupController.HideExtrasAsync(db, salon, new[] { "free-newsletter", "RESOURCES", "home", "contact", "no-such-page" });
        Assert.Equal(new[] { "Free Newsletter", "Resources and the 3 pages under it" }, hidden.ToArray());
        Assert.Empty(notes);
        // Only what was offered and chosen: Home and Contact cannot be hidden through this line.
        Assert.Equal(new[] { "contact", "home", "request-meeting" }, await PublishedAsync(db, salon));
        Assert.Equal(before, await db.WebsitePages.CountAsync(p => p.AgentWebsite.AgentUserId == salon));          // nothing deleted
        // The Home page's button to Request Meeting is left alone: that page was not hidden.
        Assert.Equal("/request-meeting", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.BlockType == WebsiteBlockTypes.CallToAction && b.WebsitePage.AgentWebsite.AgentUserId == salon)).ButtonUrl);

        // The line now shows them as hidden, and offers only what is still on the website.
        var extras = await SetupController.ExtrasAsync(db, salon);
        Assert.Equal(new[] { false, true, false }, extras.Select(e => e.Shown).ToArray());
        // Asked again for what is hidden already, or for nothing: nothing happens.
        Assert.Empty((await SetupController.HideExtrasAsync(db, salon, new[] { "resources" })).Hidden);
        Assert.Empty((await SetupController.HideExtrasAsync(db, salon, null)).Hidden);
        Assert.Empty((await SetupController.HideExtrasAsync(db, salon, Array.Empty<string>())).Hidden);
    }

    [Fact]
    public async Task Request_Meeting_is_hidden_only_after_the_buttons_that_open_it_point_at_Contact()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        var salon = await AccountAsync(db, Professions.Generic, "Hair salon");
        var (hidden, notes) = await SetupController.HideExtrasAsync(db, salon, new[] { "request-meeting" });
        Assert.Equal(new[] { "Request Meeting" }, hidden.ToArray());
        Assert.Equal(new[] { "1 button that opened Request Meeting now opens your Contact page." }, notes.ToArray());
        db.ChangeTracker.Clear();
        var buttons = await db.WebsiteContentBlocks.AsNoTracking().Where(b => b.WebsitePage.AgentWebsite.AgentUserId == salon).OrderBy(b => b.SortOrder).Select(b => b.ButtonUrl).ToArrayAsync();
        Assert.Equal(new[] { "/contact", "/contact" }, buttons);
        Assert.DoesNotContain("request-meeting", await PublishedAsync(db, salon));

        // No published Contact page to send the button to: the page stays, and the owner is told why.
        var bare = await AccountAsync(db, Professions.Generic, "Plumber", contact: false);
        (hidden, notes) = await SetupController.HideExtrasAsync(db, bare, new[] { "request-meeting", "free-newsletter" });
        Assert.Equal(new[] { "Free Newsletter" }, hidden.ToArray());
        Assert.Contains("Request Meeting stays: buttons on your pages open it, and there is no published Contact page", Assert.Single(notes));
        Assert.Contains("request-meeting", await PublishedAsync(db, bare));
        Assert.Equal("/request-meeting", (await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.BlockType == WebsiteBlockTypes.CallToAction && b.WebsitePage.AgentWebsite.AgentUserId == bare)).ButtonUrl);

        // A header button that opens it: the page stays until the owner changes that button.
        var header = await AccountAsync(db, Professions.Generic, "Florist");
        var site = await db.AgentWebsites.FirstAsync(w => w.AgentUserId == header);
        site.HeaderSettingsJson = "{\"actions\":[{\"label\":\"Book\",\"url\":\"/Request-Meeting\"}]}";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (hidden, notes) = await SetupController.HideExtrasAsync(db, header, new[] { "request-meeting" });
        Assert.Empty(hidden);
        Assert.Contains("a button in your website's header opens it", Assert.Single(notes));
        Assert.Contains("request-meeting", await PublishedAsync(db, header));
    }

    // 816 (decision 90): the starting design is named Modern Professional. A table that still has the shipped name is
    // renamed once; a name SuperAdmin gave it stands, and so does one given after the rename.
    [Fact]
    public async Task The_starting_design_gets_its_neutral_name_once_and_a_name_SuperAdmin_gave_stands()
    {
        WebsiteTemplate Shipped(string name) => new() { Name = name, TemplateKey = WebsiteTemplateSeeder.DefaultTemplateKey, BusinessType = "All", IsActive = true, IsDefault = true };
        async Task<string[]> NamesAsync(IPRODbContext db)
        {
            db.ChangeTracker.Clear();
            return await db.WebsiteTemplates.AsNoTracking().Where(t => t.TemplateKey == WebsiteTemplateSeeder.DefaultTemplateKey).Select(t => t.Name).ToArrayAsync();
        }
        Assert.Equal("Modern Professional", WebsiteTemplateSeeder.DefaultTemplateName);

        // A new table: the design is put in with the neutral name.
        await using (var fresh = await TestDatabase.CreateAsync(applyLedgerGuard: false))
        {
            await using var db = fresh.CreateContext();
            await WebsiteTemplateSeeder.SeedAsync(db);
            Assert.Equal(new[] { "Modern Professional" }, await NamesAsync(db));
        }
        // A table from before (production's): the shipped name is replaced, no second copy is put in, and when
        // SuperAdmin later calls it something else, the old name included, the next start leaves that alone.
        await using (var older = await TestDatabase.CreateAsync(applyLedgerGuard: false))
        {
            await using var db = older.CreateContext();
            db.Add(Shipped(WebsiteTemplateSeeder.EarlierDefaultTemplateName));
            await db.SaveChangesAsync();
            await WebsiteTemplateSeeder.SeedAsync(db);
            Assert.Equal(new[] { "Modern Professional" }, await NamesAsync(db));
            var row = await db.WebsiteTemplates.SingleAsync(t => t.TemplateKey == WebsiteTemplateSeeder.DefaultTemplateKey);
            row.Name = WebsiteTemplateSeeder.EarlierDefaultTemplateName;
            await db.SaveChangesAsync();
            await WebsiteTemplateSeeder.SeedAsync(db);
            Assert.Equal(new[] { "Professional Adviser" }, await NamesAsync(db));
        }
        // A name SuperAdmin gave it before the rename stands.
        await using (var named = await TestDatabase.CreateAsync(applyLedgerGuard: false))
        {
            await using var db = named.CreateContext();
            db.Add(Shipped("Our House Style"));
            await db.SaveChangesAsync();
            await WebsiteTemplateSeeder.SeedAsync(db);
            Assert.Equal(new[] { "Our House Style" }, await NamesAsync(db));
        }
    }

    [Fact]
    public void The_finish_list_shows_the_line_with_its_two_buttons_and_the_action_keeps_or_hides()
    {
        var page = Read("src", "IPRO.Web", "Views", "Setup", "Done.cshtml");
        Assert.Contains("data-todo=\"extras\"", page);
        Assert.Contains("Pages you may not need <span class=\"fw-normal text-muted\">(optional)</span>", page);
        Assert.Contains("<form method=\"post\" action=\"/portal/Setup/Extras\" class=\"mt-2\">", page);
        Assert.Contains("name=\"hide\" value=\"@extra.Slug\"", page);
        Assert.Contains(">Hide the ticked pages</button>", page);
        Assert.Contains("name=\"keep\" value=\"true\" class=\"btn btn-sm btn-outline-secondary\">Keep them all</button>", page);
        Assert.Contains("Nothing is deleted.", page);
        // It sits before the optional domain line and is not one of the counted lines.
        Assert.True(page.IndexOf("data-todo=\"extras\"", StringComparison.Ordinal) < page.IndexOf("data-todo=\"domain\"", StringComparison.Ordinal));
        Assert.DoesNotContain("new Todo(\"extras\"", Read("src", "IPRO.Web", "Controllers", "SetupController.cs"));

        var controller = Read("src", "IPRO.Web", "Controllers", "SetupController.cs");
        Assert.Contains("public async Task<IActionResult> Extras(string[]? hide, bool keep = false)", controller);
        Assert.Contains("answers.ExtrasKept = true;", controller);
        Assert.Contains("Extras = await ExtrasAsync(_db, AgentId),", controller);
        // Only a finished set-up reaches it, as the finish list itself.
        var action = controller[controller.IndexOf("public async Task<IActionResult> Extras(", StringComparison.Ordinal)..];
        Assert.Contains("draft.Answers().Setup is not (SetupSteps.Done or SetupSteps.Closed)) return RedirectToAction(nameof(Index));", action[..600]);
        // The guide says what the line does.
        Assert.Contains("Pages you may not need", Read("DOCS", "04_WEBSITE_BUILDER.md"));
    }
}
