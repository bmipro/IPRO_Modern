using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 814, what staging walk 2 found (2026-12-29: three fresh sign-ups, a plumber, a lawyer and a salon, walked from
// sign-up to the builder): a typed line of work had no family and was shown two look-alike designs; the gallery's Find
// box did not find a kind of business; an account that gave only its line of work learned at step 3 that nothing was
// written; "Add detail" led through "Your look" again; a hair salon was "health and wellness"; a new account was
// welcomed "back"; "1 of your pages have"; a trade's website was titled with the owner's name; and the drafts dropped
// the last word of the business name.
public class Fixes814Tests
{
    private static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Theory]
    [InlineData("Plumbing and drain cleaning", DesignFamilies.HomeTrades)]   // the walk's own words
    [InlineData("Drain cleaning", DesignFamilies.HomeTrades)]                // not a cleaning service
    [InlineData("HVAC", DesignFamilies.HomeTrades)]
    [InlineData("Paintless dent repair", DesignFamilies.HomeTrades)]         // not a dentist
    [InlineData("Kitchen and bathroom renovations", DesignFamilies.Building)]
    [InlineData("Roofing", DesignFamilies.Building)]
    [InlineData("Windows and doors", DesignFamilies.Building)]
    [InlineData("Window cleaning", DesignFamilies.Outdoor)]
    [InlineData("House cleaning", DesignFamilies.Outdoor)]
    [InlineData("Lawn care", DesignFamilies.Outdoor)]                        // a lawn is not the law
    [InlineData("Landscape architect", DesignFamilies.Outdoor)]
    [InlineData("Nail salon", DesignFamilies.Health)]
    [InlineData("Registered massage therapy", DesignFamilies.Health)]
    [InlineData("Day spa", DesignFamilies.Health)]
    [InlineData("Law firm", DesignFamilies.Offices)]
    [InlineData("Family lawyer", DesignFamilies.Offices)]
    [InlineData("Health insurance broker", DesignFamilies.Offices)]          // insurance, whatever it insures
    [InlineData("Tax returns", DesignFamilies.Offices)]
    [InlineData("Wedding photography", DesignFamilies.Creative)]
    [InlineData("Dog training", DesignFamilies.Creative)]                    // as the listed Dog trainer is
    [InlineData("Graphic and web design", DesignFamilies.Creative)]
    public void A_typed_line_of_work_finds_its_family_by_its_words(string typed, string family)
    {
        Assert.Equal(family, DesignFamilies.For(typed, Professions.Generic));
        Assert.Equal(family, DesignFamilies.For("  " + typed.ToUpperInvariant() + " ", Professions.Generic));
    }

    [Fact]
    public void Words_are_read_from_their_start_and_a_listed_line_of_work_still_goes_by_its_name()
    {
        // A word that only contains one of the starts, or one nobody knows, settles nothing.
        Assert.Equal(string.Empty, DesignFamilies.For("Space planner", Professions.Generic));        // not a spa
        Assert.Equal(string.Empty, DesignFamilies.For("Taxi", Professions.Generic));                 // not tax
        Assert.Equal(string.Empty, DesignFamilies.For("Estate liquidator", Professions.Generic));
        Assert.Equal(DesignFamilies.Offices, DesignFamilies.For("Estate liquidator", Professions.Mortgage));   // the edition, as before
        // Every listed one keeps the family its name was given, whatever its words would say.
        Assert.Equal(DesignFamilies.Outdoor, DesignFamilies.For("Window cleaner", Professions.Generic));
        Assert.Equal(DesignFamilies.Building, DesignFamilies.For("Home inspector", Professions.Generic));
        Assert.Equal(DesignFamilies.Offices, DesignFamilies.For("Driving instructor", Professions.Generic));
        foreach (var (name, edition) in Professions.Offered)
            Assert.True(DesignFamilies.IsKey(DesignFamilies.For(name, edition)), name);
        // W2-6: the family a hair salon is in names it.
        Assert.Equal("Health, beauty and wellness", DesignFamilies.NameOf(DesignFamilies.Health));
        Assert.Contains("hair salon", DesignFamilies.All.Single(f => f.Key == DesignFamilies.Health).Examples);
    }

    // The three designs step 2 shows, on the designs iPro ships: they differ at a glance for an account with no family
    // (where they were Professional Adviser, Blueprint and Calm Care: two dark Modern banners), for the walk's typed
    // plumber (now a home trade), and for a salon, whose family has two designs of its own.
    [Fact]
    public async Task The_three_designs_shown_first_differ_at_a_glance_with_few_or_no_recommended_designs()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        var present = WebsiteTemplateSeeder.DefaultTemplateKey;   // what a new account's website has

        foreach (var profession in new[] { "Estate liquidator", "Plumbing and drain cleaning", "Hair salon", "Lawyer" })
        {
            var catalog = await SiteDesigns.CatalogAsync(db, new AgentUser { Profession = profession, BusinessType = Professions.Generic });
            var keys = SiteDesigns.FirstThreeKeys(catalog, present);
            Assert.Equal(3, keys.Count);
            Assert.Equal(3, keys.Distinct().Count());
            var looks = keys.Select(k => SiteDesigns.Glance(catalog.Find(k)!.Own)).ToList();
            Assert.True(looks.Distinct().Count() == 3, profession + ": two of the three look alike: " + string.Join(", ", keys.Zip(looks, (k, l) => k + " (" + l + ")")));
            // The recommended ones still come first, in the catalogue's order.
            var recommended = catalog.Items.Where(i => i.Recommended).Select(i => i.Key).Take(3).ToList();
            Assert.Equal(recommended, keys.Take(recommended.Count).ToList());
            if (recommended.Count < 3) Assert.Contains(present, keys);   // then the design the website has
        }

        // No family: nothing recommended, so the website's own design leads.
        var none = await SiteDesigns.CatalogAsync(db, new AgentUser { Profession = "Estate liquidator", BusinessType = Professions.Generic });
        Assert.Equal(present, SiteDesigns.FirstThreeKeys(none, present)[0]);
        // The typed plumber is offered home-trade designs.
        var plumber = await SiteDesigns.CatalogAsync(db, new AgentUser { Profession = "Plumbing and drain cleaning", BusinessType = Professions.Generic });
        Assert.All(SiteDesigns.FirstThreeKeys(plumber, present).Take(Math.Min(3, plumber.Items.Count(i => i.Recommended))),
            k => Assert.Contains(DesignFamilies.HomeTrades, plumber.Find(k)!.Own.Families));
        Assert.Contains(plumber.Items, i => i.Recommended);
        // A design the website no longer has a name for (withdrawn) is simply not among them.
        Assert.Equal(3, SiteDesigns.FirstThreeKeys(none, string.Empty).Count);
        Assert.Equal(3, SiteDesigns.FirstThreeKeys(none, null).Count);
    }

    [Fact]
    public async Task The_find_box_also_looks_in_the_kinds_of_business_and_the_description()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        var catalog = await SiteDesigns.CatalogAsync(db, new AgentUser { Profession = "Lawyer", BusinessType = Professions.Generic });
        var words = SiteDesigns.SearchWords(catalog);
        Assert.Equal(catalog.Items.Count, words.Count);

        // "trades", the box's own example, found one design of 21 by its name; it now finds every home-trade design.
        var trades = catalog.Items.Where(i => i.Own.Families.Contains(DesignFamilies.HomeTrades)).Select(i => i.Key).ToList();
        Assert.True(trades.Count >= 2, "home-trade designs shipped: " + trades.Count);
        Assert.All(trades, k => Assert.Contains("trades", words[k], StringComparison.OrdinalIgnoreCase));
        Assert.All(trades, k => Assert.Contains("plumber", words[k], StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(catalog.Items.Where(i => !i.Own.Families.Contains(DesignFamilies.HomeTrades)),
            i => words[i.Key].Contains("Home trades", StringComparison.Ordinal));
        // The description is in it too.
        var calm = catalog.Find("calm-care")!;
        Assert.Contains(calm.Template.Description.Trim(), words["calm-care"]);

        // The page hands the words to its script, and the script looks in them.
        var page = Read("src", "IPRO.Web", "Views", "Website", "Design.cshtml");
        Assert.Contains("<script type=\"application/json\" id=\"designWords\">@Html.Raw(Model.WordsJson)</script>", page);
        var script = Read("src", "IPRO.Web", "wwwroot", "js", "design-page.js");
        Assert.Contains("const searchWords = read(\"designWords\");", script);
        Assert.Contains("searchWords[item.key] || \"\"", script.Split('\n').Single(l => l.Contains("const text = [item.name")));
        Assert.Contains("WordsJson = JsonSerializer.Serialize(IPRO.Business.SiteImport.SiteDesigns.SearchWords(catalog))",
            Read("src", "IPRO.Web", "Controllers", "WebsiteController.cs"));
    }

    [Fact]
    public void The_set_up_says_early_when_nothing_is_written_and_does_not_ask_for_the_look_twice()
    {
        // W2-4: step 1 no longer promises pages whatever was answered, and step 2 says when none were written.
        var business = Read("src", "IPRO.Web", "Views", "Setup", "Business.cshtml");
        Assert.DoesNotContain("While you choose your look, your pages are written.", business);
        Assert.Contains("With more than your line of work filled in, your pages are written while you choose your look.", business);
        // W2-5: opened again after the look was chosen, step 1 says where its button leads.
        Assert.Contains("@(Model.LookChosen ? \"Next: your pages\" : \"Next: your look\")", business);
        Assert.Contains("Your look is chosen already, so your pages come next.", business);
        var page = Read("src", "IPRO.Web", "Views", "Website", "Design.cshtml");
        Assert.Contains("else if (Model.NothingWritten)", page);
        Assert.Contains("no new wording was written: each design shows your starter pages", page);
        Assert.Contains("<a href=\"/portal/Setup/Business\">add detail about your business</a>", page);
        var controller = Read("src", "IPRO.Web", "Controllers", "WebsiteController.cs");
        Assert.Contains("NothingWritten = draftStatus == FirstPagesStatus.Skipped,", controller);
        Assert.Contains("SiteDesigns.FirstThreeKeys(catalog, current.Template)", controller);

        // W2-5: step 1 posted by someone whose look is chosen goes on to the pages (SetupFixes811Tests walks it).
        var setup = Read("src", "IPRO.Web", "Controllers", "SetupController.cs");
        Assert.Contains("var lookChosen = draft?.Answers().Setup == SetupSteps.Pages;", setup);
        Assert.Contains("answers.Setup = lookChosen ? SetupSteps.Pages : SetupSteps.Look;", setup);
        Assert.Contains("return RedirectToAction(lookChosen ? nameof(Pages) : nameof(Look));", setup);
        Assert.Contains("LookChosen = saved?.Setup == SetupSteps.Pages,", setup);
        // W2-8: one page "has".
        Assert.Contains("used == 1 ? \"1 of your pages has the wording written from your answers.\"", setup);

        // W2-7: a first-day account is welcomed, not welcomed back.
        Assert.Contains("@(ViewBag.FirstDay == true ? \"Welcome\" : \"Welcome back\"), @ViewBag.AgentName!", Read("src", "IPRO.Web", "Views", "Dashboard", "Index.cshtml"));
        Assert.Contains("ViewBag.FirstDay = await _db.AgentUsers.AsNoTracking().AnyAsync(a => a.Id == agentId && a.CreatedAt > DateTime.UtcNow.AddDays(-1));",
            Read("src", "IPRO.Web", "Controllers", "DashboardController.cs"));
    }

    // W2-9: a new website on the Generic edition is titled with the business name (the footer and the browser tab read
    // it); an adviser's keeps the adviser's name, and so does a trade's that gave no business name.
    [Fact]
    public void A_new_trade_website_is_titled_with_the_business_name()
    {
        AgentUser A(string edition, string company) => new() { FirstName = "Sara", LastName = "Salonwalk", CompanyName = company, BusinessType = edition };
        Assert.Equal("Maple Hair Studio", WebsiteProvisioning.DefaultSiteTitle(A(Professions.Generic, " Maple Hair Studio ")));
        Assert.Equal("Sara Salonwalk", WebsiteProvisioning.DefaultSiteTitle(A(Professions.Generic, " ")));
        Assert.Equal("Sara Salonwalk", WebsiteProvisioning.DefaultSiteTitle(A(Professions.Accountants, "Maple Books Inc.")));
        Assert.Equal("Sara Salonwalk", WebsiteProvisioning.DefaultSiteTitle(A(Professions.InsuranceFinancial, "Maple Wealth")));
        Assert.Equal("Sara Salonwalk", WebsiteProvisioning.DefaultSiteTitle(A(Professions.Mortgage, "Maple Mortgages")));
    }

    // W2-11: the writer is told to keep the business name whole ("Lakeshore Plumbing Test" came back without "Test").
    [Fact]
    public void The_writer_is_told_to_write_the_business_name_exactly_as_given()
    {
        Assert.Contains("write its name exactly as given, every word of it", FirstPagesWriter.SystemPrompt);
        Assert.Contains("do not drop a word such as 'Test', 'Inc.' or 'Ltd.'", FirstPagesWriter.SystemPrompt);
    }
}
