using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 820 (the owner's staging try as an electrician, 2026-12-30): he added a call to action to his About page in the
// builder and asked for one on every About page, "without it it looks empty". Every starter set's About page gets
// one as its last section, once: a pack's own request button, Contact for the other sets. Only what a NEW website
// starts with changes.
public class AboutCta820Tests
{
    [Fact]
    public async Task Every_starter_About_page_ends_with_a_call_to_action()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedEverythingAsync(db);

        var abouts = await db.WebsiteStarterPages.AsNoTracking().Include(p => p.Blocks).Where(p => p.Slug == "about").ToListAsync();
        // The five packs, "Generic", "All" and the three editions.
        Assert.Equal(10, abouts.Count);
        foreach (var about in abouts)
        {
            var last = about.Blocks.OrderBy(b => b.SortOrder).Last();
            Assert.Equal(WebsiteBlockTypes.CallToAction, last.BlockType);
            Assert.Single(about.Blocks, b => b.BlockType == WebsiteBlockTypes.CallToAction);
            Assert.True(last.IsVisible);
            Assert.NotEqual("", last.Heading);
            Assert.NotEqual("", last.Subheading);
            Assert.Equal("", last.Body);
            var pack = StarterPacks.All.FirstOrDefault(p => p.Name == about.BusinessType);
            Assert.Equal(pack?.RequestButton ?? "Contact us", last.ButtonText);
            Assert.Equal(pack == null ? "/contact" : "/" + pack.RequestSlug, last.ButtonUrl);
            // The page the button opens is a page of the same set.
            Assert.True(await db.WebsiteStarterPages.AnyAsync(p => p.BusinessType == about.BusinessType && p.Slug == last.ButtonUrl.TrimStart('/')),
                about.BusinessType + " has no page at " + last.ButtonUrl);
        }
    }

    [Fact]
    public async Task It_is_put_in_once_and_what_SuperAdmin_wrote_or_removed_stays()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteStarterContentSeeder.SeedAsync(db);
        await WebsiteStarterContentSeeder.SeedNavV2AdditionsAsync(db);
        await WebsiteStarterContentSeeder.SeedGenericEditionAsync(db);
        await WebsiteStarterPackSeeder.SeedAsync(db);

        // SuperAdmin already gave one About page a call to action of their own.
        var own = await db.WebsiteStarterPages.Include(p => p.Blocks).SingleAsync(p => p.Slug == "about" && p.BusinessType == "Mortgage");
        own.Blocks.Add(new WebsiteStarterBlock
        {
            BlockType = WebsiteBlockTypes.CallToAction, Heading = "Our own words", Subheading = "Ours.", ButtonText = "Call us", ButtonUrl = "/contact", SortOrder = 9,
        });
        await db.SaveChangesAsync();

        await WebsiteStarterAboutSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        Assert.Contains(WebsiteStarterAboutSeeder.Step, await SeedLedger.RecordedAsync(db, SeedLedger.FixUps));
        var mortgage = await db.WebsiteStarterPages.AsNoTracking().Include(p => p.Blocks).SingleAsync(p => p.Slug == "about" && p.BusinessType == "Mortgage");
        Assert.Equal("Our own words", Assert.Single(mortgage.Blocks, b => b.BlockType == WebsiteBlockTypes.CallToAction).Heading);

        // SuperAdmin removes the one a pack was given: the next start does not bring it back.
        var trades = await db.WebsiteStarterPages.Include(p => p.Blocks).SingleAsync(p => p.Slug == "about" && p.BusinessType == StarterPacks.HomeTrades);
        db.Remove(trades.Blocks.Single(b => b.BlockType == WebsiteBlockTypes.CallToAction));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await WebsiteStarterAboutSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        trades = await db.WebsiteStarterPages.AsNoTracking().Include(p => p.Blocks).SingleAsync(p => p.Slug == "about" && p.BusinessType == StarterPacks.HomeTrades);
        Assert.DoesNotContain(trades.Blocks, b => b.BlockType == WebsiteBlockTypes.CallToAction);
    }

    [Theory]
    [InlineData("Generic", "Electrician", "Request service", "/request-service")]
    [InlineData("Generic", "Hair salon", "Book a visit", "/book-visit")]
    [InlineData("Generic", "Lawyer", "Contact us", "/contact")]
    [InlineData("Accountants", "", "Contact us", "/contact")]
    public async Task A_new_website_gets_it_on_its_About_page(string businessType, string profession, string button, string url)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedEverythingAsync(db);
        var rule = new BillingRule { PackageName = ($"T820-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t820-{Guid.NewGuid():N}")[..20], Email = $"{Guid.NewGuid():N}@example.test",
            FirstName = "Sam", LastName = "Lee", CompanyName = "Lee and Company", DomainName = ($"t820-{Guid.NewGuid():N}")[..24],
            Country = "Canada", Province = "Ontario", PackageId = rule.Id, BusinessType = businessType, Profession = profession,
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var template = await db.WebsiteTemplates.FirstAsync(t => t.TemplateKey == WebsiteTemplateSeeder.DefaultTemplateKey);
        var website = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, SiteTitle = "Lee and Company" };
        db.AgentWebsites.Add(website);
        await db.SaveChangesAsync();

        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agent.Id);
        db.ChangeTracker.Clear();

        var about = await db.WebsitePages.AsNoTracking().Include(p => p.Blocks).SingleAsync(p => p.AgentWebsiteId == website.Id && p.Slug == "about");
        var last = about.Blocks.OrderBy(b => b.SortOrder).Last();
        Assert.Equal(WebsiteBlockTypes.CallToAction, last.BlockType);
        Assert.Equal(button, last.ButtonText);
        Assert.Equal(url, last.ButtonUrl);
        Assert.True(await db.WebsitePages.AnyAsync(p => p.AgentWebsiteId == website.Id && p.Slug == url.TrimStart('/')));
    }

    [Fact]
    public void The_step_runs_at_the_start_of_both_apps_after_the_packs_and_the_guides_say_so()
    {
        foreach (var program in new[] { "src/IPRO.Web/Program.cs", "src/IPRO.Admin/Program.cs" })
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot(), program));
            var packs = text.IndexOf("WebsiteStarterPackSeeder.SeedAsync(db, seedLogger)", StringComparison.Ordinal);
            var about = text.IndexOf("WebsiteStarterAboutSeeder.SeedAsync(db, seedLogger)", StringComparison.Ordinal);
            Assert.True(packs > 0 && about > packs, program);
        }
        Assert.Contains("the **About** page ends with a short invitation and a button", File.ReadAllText(Path.Combine(RepoRoot(), "DOCS/04_WEBSITE_BUILDER.md")).Replace("\r\n", "\n").Replace("\n", " "));
        Assert.Contains("was given a call to", File.ReadAllText(Path.Combine(RepoRoot(), "DOCS/07_SUPER_ADMIN.md")));
    }

    private static async Task SeedEverythingAsync(IPRODbContext db)
    {
        await WebsiteTemplateSeeder.SeedAsync(db);
        await WebsiteStarterContentSeeder.SeedAsync(db);
        await WebsiteStarterContentSeeder.SeedNavV2AdditionsAsync(db);
        await WebsiteStarterContentSeeder.SeedGenericEditionAsync(db);
        await WebsiteStarterPackSeeder.SeedAsync(db);
        await WebsiteStarterAboutSeeder.SeedAsync(db);
        await WebsiteStarterFormSeeder.SeedAsync(db);
        await WebsiteStarterArticleSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
