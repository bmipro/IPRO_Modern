using System;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 497 (2026-09-18), found by the truth sweep and confirmed on the live site: every accountant's
// Resources menu showed "Calculators" TWICE. The Accountants library files one article ("Which
// Calculator Do You Actually Need?") under a category called Calculators, and the provisioning code
// then built its own Calculators section for the real calculators beside it, at /calculators-2. The
// /accountants landing page frames that very menu. The calculators now go under the category that is
// already there; an edition with no such article category gets the section exactly as before. The
// real provisioning and the preview's zero-write mirror are fixed together, as they must be.
public class ResourcesMenu497Tests
{
    [Fact]
    public async Task An_accountants_site_has_one_calculators_entry_holding_the_guide_and_the_calculators()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterContentAsync(db);
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, "Accountants");

        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, website, agentId);
        db.ChangeTracker.Clear();

        var pages = await db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == website.Id).ToListAsync();
        var resources = pages.Single(p => p.Slug == "resources");
        var calculators = pages.Where(p => p.ParentPageId == resources.Id && p.Title == "Calculators").ToList();
        Assert.Single(calculators);
        Assert.DoesNotContain(pages, p => p.Slug == "calculators-2");

        var children = pages.Where(p => p.ParentPageId == calculators[0].Id).OrderBy(p => p.SortOrder).ToList();
        var expected = VerticalCalculatorCatalog.ForBusinessType("Accountants").Count + 1;   // the guide article first
        Assert.Equal(expected, children.Count);
        Assert.Equal("Which Calculator Do You Actually Need?", children[0].Title);
        Assert.Equal(children.Count, children.Select(c => c.SortOrder).Distinct().Count());
    }

    [Fact]
    public async Task The_preview_shows_the_same_single_calculators_entry()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterContentAsync(db);

        var model = await ProspectWebsitePreviewBuilder.BuildAsync(db, new ProspectPreviewInput
        {
            FirstName = "Nora", LastName = "Field", CompanyName = "Field Accounting", BusinessType = "Accountants"
        });

        Assert.NotNull(model);
        var calculators = model!.Pages.Where(p => p.Title == "Calculators").ToList();
        Assert.Single(calculators);
        Assert.DoesNotContain(model.Pages, p => p.Slug == "calculators-2");
        var children = model.Pages.Where(p => p.ParentPageId == calculators[0].Id).ToList();
        Assert.Equal(VerticalCalculatorCatalog.ForBusinessType("Accountants").Count + 1, children.Count);
    }

    [Fact]
    public async Task An_edition_without_such_an_article_category_gets_its_calculators_section_as_before()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterContentAsync(db);
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, "Mortgage");

        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, website, agentId);
        db.ChangeTracker.Clear();

        var pages = await db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == website.Id).ToListAsync();
        var calculators = Assert.Single(pages, p => p.Title == "Calculators");
        Assert.Equal("calculators", calculators.Slug);
        Assert.Equal(VerticalCalculatorCatalog.ForBusinessType("Mortgage").Count, pages.Count(p => p.ParentPageId == calculators.Id));
    }

    // 683 (audit 2026-11-26, W12-04): Resources is built ONCE. Its only guard was "a page at /resources exists",
    // checked on every Website Pages and Menu visit and at every publish.
    [Fact]
    public async Task Resources_deleted_or_given_another_address_does_not_come_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterContentAsync(db);
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, "Accountants");
        async Task<System.Collections.Generic.List<WebsitePage>> PagesAsync()
        {
            db.ChangeTracker.Clear();
            return await db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == website.Id).ToListAsync();
        }
        Task<DateTime?> BuiltAtAsync() => db.AgentWebsites.AsNoTracking().Where(w => w.Id == website.Id).Select(w => w.ResourcesProvisionedAt).SingleAsync();

        Assert.Null(await BuiltAtAsync());
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, website, agentId);
        var built = await PagesAsync();
        Assert.Contains(built, p => p.Slug == "resources");
        Assert.NotNull(await BuiltAtAsync());

        // The adviser gives Resources another address. The next visit used to build a second Resources beside
        // it, with every article page again at a "-2" address.
        await db.WebsitePages.Where(p => p.AgentWebsiteId == website.Id && p.Slug == "resources").ExecuteUpdateAsync(u => u.SetProperty(p => p.Slug, "insights"));
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, website, agentId);
        var moved = await PagesAsync();
        Assert.Equal(built.Count, moved.Count);
        Assert.DoesNotContain(moved, p => p.Slug == "resources" || p.Slug.EndsWith("-2"));

        // The adviser deletes it (its pages move up a level, as the portal's Delete does).
        var section = moved.Single(p => p.Slug == "insights");
        await db.WebsitePages.Where(p => p.ParentPageId == section.Id).ExecuteUpdateAsync(u => u.SetProperty(p => p.ParentPageId, (int?)null));
        await db.WebsiteContentBlocks.Where(b => b.WebsitePageId == section.Id).ExecuteDeleteAsync();
        await db.WebsitePages.Where(p => p.Id == section.Id).ExecuteDeleteAsync();
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, website, agentId);
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, website, agentId);
        var deleted = await PagesAsync();
        Assert.Equal(built.Count - 1, deleted.Count);
        Assert.DoesNotContain(deleted, p => p.Slug == "resources" || p.Slug.EndsWith("-2"));

        // SuperAdmin's Rebuild (and "Start the website again") is how it is built again.
        Assert.Equal(1, await WebsiteStarterResourcesHelper.BuildAgainAsync(db, website.Id));
        Assert.Null(await BuiltAtAsync());
        await db.WebsitePages.Where(p => p.AgentWebsiteId == website.Id && p.ParentPageId != null).ExecuteUpdateAsync(u => u.SetProperty(p => p.ParentPageId, (int?)null));
        await db.WebsiteContentBlocks.Where(b => b.WebsitePage.AgentWebsiteId == website.Id).ExecuteDeleteAsync();
        await db.WebsitePages.Where(p => p.AgentWebsiteId == website.Id).ExecuteDeleteAsync();
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, website, agentId);
        var again = await PagesAsync();
        Assert.Equal(built.Count, again.Count);
        Assert.Contains(again, p => p.Slug == "resources");
        Assert.NotNull(await BuiltAtAsync());
        var admin = Read(@"src\IPRO.Admin\Controllers\AgentsController.cs");
        Assert.Equal(2, admin.Split("WebsiteStarterResourcesHelper.BuildAgainAsync(_db, website.Id)").Length - 1);
        Assert.Contains("await WebsiteStarterResourcesHelper.BuildAgainAsync(db, site.Id);", Read(@"src\IPRO.Business\SiteImport\SiteStartAgainService.cs"));
    }

    // A website that has Resources from before this (no mark yet) is marked, at start-up and on its next visit,
    // and gets nothing added; one that never had it is still given it once.
    [Fact]
    public async Task A_website_that_already_has_resources_is_marked_as_built_and_one_without_is_still_given_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterContentAsync(db);
        var (withId, with) = await SeedAgentWithWebsiteAsync(db, "Accountants");
        var (withoutId, without) = await SeedAgentWithWebsiteAsync(db, "Accountants");
        var (visitId, visit) = await SeedAgentWithWebsiteAsync(db, "Accountants");
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, with, withId);
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, visit, visitId);
        // Production before this release: the column is new and empty everywhere.
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE `AgentWebsites` DROP COLUMN `ResourcesProvisionedAt`");
        await StartupSchemaRepair.EnsureWebsiteTemplateSchemaAsync(db);
        db.ChangeTracker.Clear();
        async Task<bool> MarkedAsync(int websiteId) => await db.AgentWebsites.AsNoTracking().Where(w => w.Id == websiteId).Select(w => w.ResourcesProvisionedAt).SingleAsync() != null;
        Assert.False(await MarkedAsync(with.Id));

        // On its next visit, before any start-up step has marked it.
        var before = await db.WebsitePages.CountAsync(p => p.AgentWebsiteId == visit.Id);
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, visit, visitId);
        Assert.True(await MarkedAsync(visit.Id));
        Assert.Equal(before, await db.WebsitePages.CountAsync(p => p.AgentWebsiteId == visit.Id));

        // At start-up: the ones that have the page, and only those; twice over changes nothing.
        await StartupSchemaRepair.EnsureResourcesProvisionedOnceAsync(db);
        var markedAt = await db.AgentWebsites.AsNoTracking().Where(w => w.Id == with.Id).Select(w => w.ResourcesProvisionedAt).SingleAsync();
        await StartupSchemaRepair.EnsureResourcesProvisionedOnceAsync(db);
        Assert.NotNull(markedAt);
        Assert.Equal(markedAt, await db.AgentWebsites.AsNoTracking().Where(w => w.Id == with.Id).Select(w => w.ResourcesProvisionedAt).SingleAsync());
        Assert.False(await MarkedAsync(without.Id));

        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, without, withoutId);
        Assert.True(await MarkedAsync(without.Id));
        Assert.True(await db.WebsitePages.AnyAsync(p => p.AgentWebsiteId == without.Id && p.Slug == "resources"));
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "IPRO.sln"))) dir = System.IO.Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return System.IO.File.ReadAllText(System.IO.Path.Combine(dir!, relative));
    }

    private static async Task SeedStarterContentAsync(IPRODbContext db)
    {
        await WebsiteTemplateSeeder.SeedAsync(db);
        await WebsiteStarterContentSeeder.SeedAsync(db);
        await WebsiteStarterContentSeeder.SeedNavV2AdditionsAsync(db);
        await WebsiteStarterContentSeeder.SeedGenericEditionAsync(db);
        await WebsiteStarterFormSeeder.SeedAsync(db);
        await WebsiteStarterArticleSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
    }

    private static async Task<(int AgentId, AgentWebsite Website)> SeedAgentWithWebsiteAsync(IPRODbContext db, string businessType)
    {
        var rule = new BillingRule { PackageName = ($"T497-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t497-{Guid.NewGuid():N}")[..20],
            Email = $"{Guid.NewGuid():N}@example.test",
            FirstName = "Nora", LastName = "Field", CompanyName = "Field Accounting",
            DomainName = ($"t497-{Guid.NewGuid():N}")[..24],
            Country = "Canada", Province = "Ontario",
            PackageId = rule.Id, BusinessType = businessType
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var template = await db.WebsiteTemplates.FirstAsync(t => t.TemplateKey == WebsiteTemplateSeeder.DefaultTemplateKey);
        var website = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, SiteTitle = "Field Accounting" };
        db.AgentWebsites.Add(website);
        await db.SaveChangesAsync();
        return (agent.Id, website);
    }
}
