using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Entities;
using Xunit;
using Xunit.Abstractions;

namespace IPRO.IntegrationTests;

// TODO 811 (the owner's first staging test of the designs and the guided set-up, 2026-12-29, as a new accountant's
// account): "the blueprint and classic navy looks the same and maybe identical", "shouldnt 'on your website now' be at
// the top instead of the middle", and a services list of seven that ran as one long column down half the page.
public class Fixes811Tests
{
    private readonly ITestOutputHelper _output;
    public Fixes811Tests(ITestOutputHelper output) => _output = output;

    private static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray()));
    }

    // The three the set-up shows are the first three of the catalogue AS IT IS SHOWN (the earlier test looked at the
    // order the designs are written in the seeder, which nobody sees). "At a glance" is what SiteDesigns.Glance says:
    // the side column, the editorial layout, or Modern with a dark, a coloured or a light banner. Gradient, clean and
    // classic are all a dark banner on Modern, which is why Blueprint and Classic Navy looked the same.
    [Fact]
    public async Task The_three_designs_the_set_up_shows_differ_at_a_glance_for_every_kind_of_business()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();

        var oneOfEach = new Dictionary<string, string>
        {
            [DesignFamilies.HomeTrades] = "Plumber", [DesignFamilies.Building] = "Contractor", [DesignFamilies.Outdoor] = "Landscaper",
            [DesignFamilies.Health] = "Dentist", [DesignFamilies.Offices] = "Accountant", [DesignFamilies.Creative] = "Photographer"
        };
        Assert.Equal(DesignFamilies.All.Select(f => f.Key).OrderBy(k => k), oneOfEach.Keys.OrderBy(k => k));
        foreach (var (family, profession) in oneOfEach)
        {
            Assert.Equal(family, DesignFamilies.For(profession, Professions.Generic));
            var catalog = await SiteDesigns.CatalogAsync(db, new AgentUser { Profession = profession, BusinessType = Professions.Generic });
            var recommended = catalog.Items.TakeWhile(i => i.Recommended).ToList();
            Assert.Equal(catalog.Items.Count(i => i.Recommended), recommended.Count);          // the recommended still come first
            var three = recommended.Take(3).ToList();
            _output.WriteLine(family + ": " + string.Join(", ", three.Select(i => i.Key + " (" + SiteDesigns.Glance(i.Own) + ")")));
            Assert.True(three.Count >= 2, family + " has fewer than two recommended designs");
            var looks = three.Select(i => SiteDesigns.Glance(i.Own)).ToList();
            Assert.True(looks.Distinct().Count() == looks.Count,
                family + ": two of the three designs shown first look alike: " + string.Join(", ", three.Select(i => i.Template.Name + " (" + SiteDesigns.Glance(i.Own) + ")")));
            // A design made for this family comes before one that only also suits it.
            Assert.Equal(family, three[0].Own.Families[0]);
            // Nothing is lost or doubled by the new order.
            Assert.Equal(catalog.Items.Count, catalog.Items.Select(i => i.Key).Distinct().Count());
            Assert.Equal(await CountActiveAsync(db), catalog.Items.Count);
        }

        // The owner's own case: a new accountant saw Blueprint, Classic Navy, Classic Sidebar (two dark-blue banners).
        var accountant = await SiteDesigns.CatalogAsync(db, new AgentUser { Profession = "Accountant", BusinessType = Professions.Accountants });
        var first = accountant.Items.Take(3).Select(i => i.Key).ToArray();
        Assert.DoesNotContain("blueprint", first);
        Assert.Equal(new[] { "classic-navy", WebsiteTemplateSeeder.ClassicSidebarTemplateKey, "evidence-first" }, first);

        // What Glance calls alike.
        WebsiteTemplateDesign Modern(string hero) => new() { Renderer = "modern-professional", HeroStyle = hero };
        Assert.Equal("dark", SiteDesigns.Glance(Modern("gradient")));
        Assert.Equal("dark", SiteDesigns.Glance(Modern("clean")));
        Assert.Equal("dark", SiteDesigns.Glance(Modern("classic")));
        Assert.Equal("colour", SiteDesigns.Glance(Modern("bright")));
        Assert.Equal("light", SiteDesigns.Glance(Modern("light")));
        Assert.Equal("side", SiteDesigns.Glance(new WebsiteTemplateDesign { Renderer = "classic-sidebar", HeroStyle = "bright" }));
        Assert.Equal("editorial", SiteDesigns.Glance(new WebsiteTemplateDesign { Renderer = "editorial-visual", HeroStyle = "light" }));
    }

    private static Task<int> CountActiveAsync(IPRODbContext db) =>
        Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(db.WebsiteTemplates, t => t.IsActive);

    [Fact]
    public void The_design_in_use_comes_first_in_its_group_and_a_long_check_list_takes_two_columns()
    {
        var page = Read("src", "IPRO.Web", "wwwroot", "js", "design-page.js");
        Assert.Contains("const nowFirst = (a, b) => (b.key === current.template ? 1 : 0) - (a.key === current.template ? 1 : 0);", page);
        Assert.Contains("const recommended = shown.filter((i) => i.recommended).sort(nowFirst);", page);
        Assert.Contains("const rest = shown.filter((i) => !i.recommended).sort(nowFirst);", page);

        var modern = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_ModernManagedPage.cshtml");
        Assert.Contains("@@media (min-width:768px) { .modern-page .mp-simple-list:has(li:nth-child(6)) { max-width:none; column-count:2; column-gap:56px; }", modern);
        Assert.Contains(".modern-page .mp-simple-list:has(li:nth-child(6)) li { break-inside:avoid; }", modern);
    }
}
