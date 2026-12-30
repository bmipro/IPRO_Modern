using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 816 (decisions 89 and 92, 2026-12-30). The owner's second staging walk met a hair salon and a plumber whose new
// websites had a Free Newsletter page, a Request Meeting page and ten articles written for advice firms. A Generic
// account whose line of work falls in one of five families now starts with that family's own starter pack
// (StarterPacks): six pages in the menu's order, its own request page and form, three short articles under "Tips",
// no calculators, and nothing of the shared set. The line of work is asked on the sign-up form, so the pack is there
// from the account's first minute. Offices, the three financial editions, a line of work nobody can place, and
// every website that already exists are as they were.
public class StarterPacks816Tests
{
    [Theory]
    [InlineData("Generic", "Plumber", StarterPacks.HomeTrades)]
    [InlineData("Generic", "Electrician", StarterPacks.HomeTrades)]
    [InlineData("Generic", "Contractor", StarterPacks.Building)]
    [InlineData("Generic", "Roofer", StarterPacks.Building)]
    [InlineData("Generic", "Landscaper", StarterPacks.Outdoor)]
    [InlineData("Generic", "Cleaning service", StarterPacks.Outdoor)]
    [InlineData("Generic", "Hair salon", StarterPacks.Health)]
    [InlineData("Generic", "Dentist", StarterPacks.Health)]
    [InlineData("Generic", "Photographer", StarterPacks.Creative)]
    [InlineData("Generic", "Wedding planner", StarterPacks.Creative)]
    [InlineData("Generic", "Plumbing and drain cleaning", StarterPacks.HomeTrades)]   // typed, read by its words (814)
    [InlineData("Generic", "Lawyer", null)]                 // an office keeps the general set
    [InlineData("Generic", "Zebra trainer", null)]          // nobody can place it
    [InlineData("Generic", "", null)]
    [InlineData("Generic", null, null)]
    [InlineData("Accountants", "Plumber", null)]            // only "Another profession" has packs
    [InlineData("Mortgage", "Photographer", null)]
    public void A_line_of_work_finds_its_pack(string edition, string? profession, string? expected)
    {
        Assert.Equal(expected, StarterPacks.For(edition, profession)?.Name);
    }

    [Fact]
    public void The_five_packs_are_named_for_their_families_and_fit_the_columns()
    {
        Assert.Equal(5, StarterPacks.All.Count);
        Assert.Equal(5, StarterPacks.All.Select(p => p.Name).Distinct().Count());
        Assert.Equal(5, StarterPacks.All.Select(p => p.Family).Distinct().Count());
        Assert.DoesNotContain(StarterPacks.All, p => p.Family == DesignFamilies.Offices);
        foreach (var pack in StarterPacks.All)
        {
            Assert.True(DesignFamilies.IsKey(pack.Family));
            Assert.InRange(pack.Name.Length, 1, 80);            // WebsiteStarterPages.BusinessType
            Assert.InRange(pack.RequestSlug.Length, 1, 40);     // WebsiteStarterForms.SystemKey
            Assert.False(ReservedPageAddresses.IsReserved(pack.RequestSlug));
            Assert.True(StarterPacks.IsPack(pack.Name));
        }
        Assert.False(ReservedPageAddresses.IsReserved(WebsiteStarterPackSeeder.ReviewsSlug));
        Assert.False(StarterPacks.IsPack("Generic"));
        Assert.False(StarterPacks.IsPack("All"));
    }

    [Fact]
    public async Task The_packs_are_put_in_once_and_what_SuperAdmin_removes_stays_removed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedEverythingAsync(db);
        await SeedEverythingAsync(db);

        foreach (var pack in StarterPacks.All)
        {
            var pages = await db.WebsiteStarterPages.AsNoTracking().Include(p => p.Blocks).Where(p => p.BusinessType == pack.Name).OrderBy(p => p.SortOrder).ToListAsync();
            Assert.Equal(new[] { "home", "services", "about", "reviews", "contact", pack.RequestSlug }, pages.Select(p => p.Slug).ToArray());
            Assert.Equal(new[] { true, true, true, true, true, false }, pages.Select(p => p.ShowInNavigation).ToArray());   // the buttons lead to the request page
            Assert.Equal(new[] { 0, 1, 2, 3, 5, 6 }, pages.Select(p => p.SortOrder).ToArray());                              // 4 is kept for Tips
            var home = pages[0];
            Assert.True(home.IsHomePage);
            Assert.Equal("/" + pack.RequestSlug, home.Blocks.Single(b => b.BlockType == WebsiteBlockTypes.Hero).ButtonUrl);
            Assert.Equal(pack.RequestButton, home.Blocks.Single(b => b.BlockType == WebsiteBlockTypes.Hero).ButtonText);
            Assert.Equal(3, home.Blocks.Single(b => b.BlockType == WebsiteBlockTypes.Services).Body.Split('\n').Length);
            Assert.Equal(1, await db.WebsiteStarterForms.CountAsync(f => f.BusinessType == pack.Name && f.SystemKey == pack.RequestSlug && f.IsActive));
            Assert.Equal(3, await db.WebsiteStarterArticles.CountAsync(a => a.BusinessType == pack.Name));
        }
        Assert.Equal("Reliable help when something needs fixing.", await HeroAsync(db, StarterPacks.HomeTrades));
        Assert.Equal("Building and renovation work, done properly.", await HeroAsync(db, StarterPacks.Building));
        Assert.Equal("Your property, looked after.", await HeroAsync(db, StarterPacks.Outdoor));
        Assert.Equal("Welcome. We look forward to seeing you.", await HeroAsync(db, StarterPacks.Health));
        Assert.Equal("Let us make something you will be proud of.", await HeroAsync(db, StarterPacks.Creative));

        // The older sets are untouched by it.
        Assert.Equal(6, await db.WebsiteStarterPages.CountAsync(p => p.BusinessType == StarterBusinessTypes.Generic));

        // A page SuperAdmin deletes does not come back at the next start of either app.
        var gone = await db.WebsiteStarterPages.FirstAsync(p => p.BusinessType == StarterPacks.Creative && p.Slug == "about");
        db.WebsiteStarterPages.Remove(gone);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await WebsiteStarterPackSeeder.SeedAsync(db);
        Assert.Equal(5, await db.WebsiteStarterPages.CountAsync(p => p.BusinessType == StarterPacks.Creative));
    }

    [Fact]
    public async Task A_plumber_starts_with_the_home_trades_pack_and_nothing_of_the_shared_set()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedEverythingAsync(db);
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, "Generic", "Plumber");

        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, website, agentId);
        db.ChangeTracker.Clear();

        var pages = await db.WebsitePages.AsNoTracking().Include(p => p.Blocks).Where(p => p.AgentWebsiteId == website.Id).ToListAsync();
        var top = pages.Where(p => p.ParentPageId == null).OrderBy(p => p.SortOrder).ToList();
        Assert.Equal(new[] { "home", "services", "about", "reviews", "resources", "contact", "request-service" }, top.Select(p => p.Slug).ToArray());
        Assert.Equal(new[] { "Home", "Services", "About", "Reviews", "Tips", "Contact" }, top.Where(p => p.ShowInNavigation).Select(p => p.NavigationLabel).ToArray());
        Assert.DoesNotContain(pages, p => p.Slug is "free-newsletter" or "request-meeting" or "testimonials" or "calculators");
        Assert.All(pages, p => Assert.True(p.IsPublished));

        // The request page carries the pack's own form, copied to the account, not a plain contact block.
        var request = pages.Single(p => p.Slug == "request-service");
        var formBlock = Assert.Single(request.Blocks);
        Assert.Equal(WebsiteBlockTypes.Form, formBlock.BlockType);
        var formId = WebsiteFormSettings.FromJson(formBlock.SettingsJson).WebsiteFormId;
        var form = await db.WebsiteForms.AsNoTracking().SingleAsync(f => f.Id == formId);
        Assert.Equal(agentId, form.AgentUserId);
        Assert.Equal("Request Service", form.Title);
        Assert.Equal(new[] { "What do you need?", "Describe the problem", "Address or postal code of the job", "How soon?", "Best way to reach you" },
            (await db.WebsiteFormFields.AsNoTracking().Where(f => f.WebsiteFormId == formId).OrderBy(f => f.SortOrder).Select(f => f.Label).ToListAsync()).ToArray());
        Assert.Equal(1, await db.WebsiteForms.CountAsync(f => f.AgentUserId == agentId));   // and no meeting form beside it

        // Tips: the pack's three articles, each on its own page, and no money calculators.
        var tips = pages.Single(p => p.Slug == "resources");
        Assert.Equal(WebsiteStarterResourcesHelper.PackSortOrder, tips.SortOrder);
        Assert.Equal("Tips", tips.Blocks.OrderBy(b => b.SortOrder).First().Heading);
        var under = pages.Where(p => p.ParentPageId == tips.Id).OrderBy(p => p.SortOrder).Select(p => p.Title).ToArray();
        Assert.Equal(PackStarterArticles.ByPack[StarterPacks.HomeTrades].Select(a => a.Title).ToArray(), under);
        Assert.Equal(3, await db.Articles.CountAsync(a => a.AgentUserId == agentId));

        // The finish list's "Pages you may not need" has nothing to offer such a website (815).
        Assert.Empty(await SetupController.ExtrasAsync(db, agentId));
    }

    [Fact]
    public async Task A_salon_s_booking_page_has_the_booking_section_above_its_form()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedEverythingAsync(db);
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, "Generic", "Hair salon");

        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        db.ChangeTracker.Clear();

        var page = await db.WebsitePages.AsNoTracking().Include(p => p.Blocks).SingleAsync(p => p.AgentWebsiteId == website.Id && p.Slug == "book-visit");
        Assert.Equal("Book a Visit", page.Title);
        Assert.False(page.ShowInNavigation);
        Assert.Equal(new[] { WebsiteBlockTypes.Booking, WebsiteBlockTypes.Form }, page.Blocks.OrderBy(b => b.SortOrder).Select(b => b.BlockType).ToArray());
    }

    [Theory]
    [InlineData("Generic", "Lawyer")]
    [InlineData("Generic", "Zebra trainer")]
    [InlineData("Generic", "")]
    public async Task An_office_and_a_line_of_work_nobody_can_place_keep_the_general_set(string edition, string profession)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedEverythingAsync(db);
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, edition, profession);

        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, website, agentId);
        db.ChangeTracker.Clear();

        var pages = await db.WebsitePages.AsNoTracking().Include(p => p.Blocks).Where(p => p.AgentWebsiteId == website.Id).ToListAsync();
        Assert.Equal(new[] { "home", "about", "testimonials", "contact", "free-newsletter", "request-meeting" },
            pages.Where(p => p.ParentPageId == null && p.Slug != "resources").OrderBy(p => p.SortOrder).Select(p => p.Slug).ToArray());
        Assert.Equal("Good work starts with a conversation.", pages.Single(p => p.IsHomePage).Blocks.OrderBy(b => b.SortOrder).First().Heading);
        Assert.Equal("Resources", pages.Single(p => p.Slug == "resources").Title);
        Assert.DoesNotContain(pages, p => p.Slug is "reviews" or "services");
    }

    [Fact]
    public async Task A_pack_with_every_page_switched_off_gives_way_to_the_general_set_whole()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedEverythingAsync(db);
        await db.WebsiteStarterPages.Where(p => p.BusinessType == StarterPacks.Outdoor).ExecuteUpdateAsync(u => u.SetProperty(p => p.IsActive, false));
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, "Generic", "Landscaper");

        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, website, agentId);
        db.ChangeTracker.Clear();

        var pages = await db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == website.Id).ToListAsync();
        Assert.Contains(pages, p => p.Slug == "request-meeting");
        Assert.DoesNotContain(pages, p => p.Slug == "request-quote");
        Assert.Equal("Resources", pages.Single(p => p.Slug == "resources").Title);
    }

    [Fact]
    public async Task A_trade_website_made_before_the_packs_is_still_offered_its_pages_to_hide()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedEverythingAsync(db);
        // As every account before 816: the line of work was asked after the pages were made.
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, "Generic", "");
        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, website, agentId);
        await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.Profession, "Plumber"));
        db.ChangeTracker.Clear();

        var offered = await SetupController.ExtrasAsync(db, agentId);
        Assert.Equal(new[] { "free-newsletter", "request-meeting", "resources" }, offered.Select(e => e.Slug).ToArray());
    }

    [Fact]
    public void Every_pack_article_obeys_the_house_rules()
    {
        Assert.Equal(StarterPacks.All.Select(p => p.Name).OrderBy(n => n).ToArray(), PackStarterArticles.ByPack.Keys.OrderBy(n => n).ToArray());
        var all = PackStarterArticles.ByPack.SelectMany(p => p.Value).ToList();
        Assert.Equal(15, all.Count);
        Assert.Equal(15, all.Select(a => a.Title).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var allowedTags = new[] { "p", "h3", "ul", "li", "strong" };
        foreach (var (pack, articles) in PackStarterArticles.ByPack.Select(p => (p.Key, p.Value)))
        {
            Assert.Equal(3, articles.Length);
            foreach (var article in articles)
            {
                var tags = Regex.Matches(article.Content, @"</?([a-zA-Z0-9]+)").Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct();
                Assert.All(tags, tag => Assert.Contains(tag, allowedTags));
                Assert.DoesNotMatch(@"<[a-zA-Z0-9]+\s[^>]*>", article.Content);             // no attributes, so no styles, classes or links
                var words = Regex.Replace(article.Content, "<[^>]+>", " ").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                Assert.InRange(words, 150, 400);                                            // short: three to a pack
                Assert.InRange(article.Summary.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length, 6, 30);
                Assert.InRange(article.Title.Length, 1, WebsiteStarterResourcesHelper.PageLabelLength);
                Assert.Matches("^[A-Z]", article.Title);

                // True of any business in the family: no figure, price, year, promise or licence, and no policy.
                var everything = article.Title + " " + article.Summary + " " + Regex.Replace(article.Content, "<[^>]+>", " ");
                Assert.DoesNotMatch(@"[%$]|\d", everything);
                foreach (var word in new[] { "guarantee", "warrant", "licen", "insured", "certified", "refund", "deposit", "fee ", "fees", "free ", "discount", "best in", "award" })
                    Assert.DoesNotContain(word, everything, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotMatch(@"[^\x00-\x7F]", everything);                           // plain characters only
                if (pack == StarterPacks.Health)
                    foreach (var word in new[] { "treat", "diagnos", "symptom", "medic", "cure", "pain", "heal ", "healing", "therapy", "prescri" })
                        Assert.DoesNotContain(word, everything, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void The_pack_pages_make_no_promise_a_business_might_not_keep()
    {
        var source = Read("src", "IPRO.DataAccess", "WebsiteStarterPackSeeder.cs");
        var wording = string.Join(" ", Regex.Matches(source, "\"((?:[^\"\\\\]|\\\\.)*)\"").Select(m => m.Groups[1].Value));
        Assert.DoesNotMatch(@"[%$]", wording);
        foreach (var word in new[] { "guarantee", "warrant", "licen", "insured", "certified", "years of", "since ", "award", "best in", "cheapest", "lowest" })
            Assert.DoesNotContain(word, wording, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("advis", wording, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("meeting", wording, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("newsletter", wording, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sign_up_asks_the_line_of_work_of_another_profession_and_keeps_it()
    {
        var form = Read("src", "IPRO.Web", "Views", "Account", "Register.cshtml");
        Assert.Contains("<div class=\"form-row\" id=\"professionRow\">", form);
        Assert.Contains("<label asp-for=\"Profession\">Your line of work (optional):</label>", form);
        Assert.Contains("list=\"signupProfessions\"", form);
        Assert.Contains(".form-row[hidden]{display:none;}", form);   // the row's own display:flex outranked the hidden attribute
        Assert.Contains("IPRO.Entities.Professions.NamesFor(IPRO.DataAccess.StarterBusinessTypes.Generic)", form);
        Assert.Contains("row.hidden = type.value !== '@IPRO.DataAccess.StarterBusinessTypes.Generic';", form);
        Assert.True(form.IndexOf("id=\"professionRow\"", StringComparison.Ordinal) > form.IndexOf("<select asp-for=\"BusinessType\"", StringComparison.Ordinal));

        var model = Read("src", "IPRO.Web", "Models", "AgentRegistrationViewModel.cs");
        Assert.Contains("public string? Profession { get; set; }", model);

        var controller = Read("src", "IPRO.Web", "Controllers", "AccountController.cs");
        Assert.Contains("Profession = string.Equals(model.BusinessType?.Trim(), StarterBusinessTypes.Generic, StringComparison.OrdinalIgnoreCase)", controller);
        Assert.Contains("? Professions.Clean(model.Profession)", controller);
    }

    [Theory]
    [InlineData("IPRO.Web")]
    [InlineData("IPRO.Admin")]
    public void Both_apps_put_the_packs_in_at_start_up_after_the_general_set(string app)
    {
        var program = Read("src", app, "Program.cs");
        var generic = program.IndexOf("WebsiteStarterContentSeeder.SeedGenericEditionAsync(db", StringComparison.Ordinal);
        var packs = program.IndexOf("WebsiteStarterPackSeeder.SeedAsync(db", StringComparison.Ordinal);
        Assert.True(generic > 0 && packs > generic, "the packs' pages are put in after the general set, in both apps");
    }

    [Fact]
    public void The_form_library_and_the_start_again_screen_follow_the_pack()
    {
        var forms = Read("src", "IPRO.Web", "Controllers", "FormsController.cs");
        Assert.Equal(2, Regex.Matches(forms, Regex.Escape("f.BusinessType == packType ||")).Count);
        var again = Read("src", "IPRO.Business", "SiteImport", "SiteStartAgainService.cs");
        Assert.Contains("var pack = await StarterPacks.ForSiteAsync(db, agent);", again);
        Assert.Contains("SelectArticlesAsync(db, pack?.Name ?? businessType)", again);
    }

    [Fact]
    public void The_guides_say_what_a_new_website_starts_with()
    {
        var signUp = Read("DOCS", "08_PUBLIC_REGISTRATION.md");
        Assert.Contains("With **Another profession** chosen, one more field appears: **Your line of work**.", signUp);
        var website = Read("DOCS", "04_WEBSITE_BUILDER.md");
        Assert.Contains("**What a new website starts with.**", website);
        foreach (var pack in StarterPacks.All) Assert.Contains("| " + pack.RequestTitle + " |", website);
        Assert.Contains("A website\nthat already exists is never changed by this.", website);
        var superAdmin = Read("DOCS", "07_SUPER_ADMIN.md");
        foreach (var pack in StarterPacks.All)
        {
            Assert.Contains("**" + pack.Name + "**", superAdmin);
            Assert.Contains("`" + pack.RequestSlug + "`", superAdmin);
        }
    }

    // ---- harness ----------------------------------------------------------------------------

    private static async Task SeedEverythingAsync(IPRODbContext db)
    {
        await WebsiteTemplateSeeder.SeedAsync(db);
        await WebsiteStarterContentSeeder.SeedAsync(db);
        await WebsiteStarterContentSeeder.SeedNavV2AdditionsAsync(db);
        await WebsiteStarterContentSeeder.SeedGenericEditionAsync(db);
        await WebsiteStarterPackSeeder.SeedAsync(db);
        await WebsiteStarterFormSeeder.SeedAsync(db);
        await WebsiteStarterArticleSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
    }

    private static async Task<(int AgentId, AgentWebsite Website)> SeedAgentWithWebsiteAsync(IPRODbContext db, string businessType, string profession)
    {
        var rule = new BillingRule { PackageName = ($"T816-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t816-{Guid.NewGuid():N}")[..20],
            Email = $"{Guid.NewGuid():N}@example.test",
            FirstName = "Sam", LastName = "Lee", CompanyName = "Lee and Company",
            DomainName = ($"t816-{Guid.NewGuid():N}")[..24],
            Country = "Canada", Province = "Ontario",
            PackageId = rule.Id, BusinessType = businessType, Profession = profession
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var template = await db.WebsiteTemplates.FirstAsync(t => t.TemplateKey == WebsiteTemplateSeeder.DefaultTemplateKey);
        var website = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, SiteTitle = "Lee and Company" };
        db.AgentWebsites.Add(website);
        await db.SaveChangesAsync();
        return (agent.Id, website);
    }

    private static async Task<string> HeroAsync(IPRODbContext db, string pack) =>
        (await db.WebsiteStarterPages.AsNoTracking().Include(p => p.Blocks).SingleAsync(p => p.BusinessType == pack && p.IsHomePage))
        .Blocks.Single(b => b.BlockType == WebsiteBlockTypes.Hero).Heading;

    private static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }
}
