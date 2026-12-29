using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 808, decision 83 (the owner, 2026-12-27, after walking staging: "for an end user is very confusing"): one word
// (design), one list, one card on My Website. Colours, font and shapes are chosen only beside a live view of the
// adviser's own website; the gallery recommends by the family of the adviser's line of work (decision 82: recommended,
// never restricted); more fonts, served by iPro itself; the banner heading follows Heading size.
public class DesignPath808Tests
{
    private const string TradesLayout = """
        { "renderer": "classic-sidebar", "accentColor": "#b42318", "backgroundColor": "#faf7f5", "fontFamily": "'Segoe UI', Arial, Helvetica, sans-serif",
          "headingFontSize": 22, "bodyFontSize": 17, "heroStyle": "classic", "sectionSpacing": "compact", "buttonStyle": "square",
          "families": [ "home-trades" ] }
        """;

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO_Modern.sln")) && !Directory.Exists(Path.Combine(dir.FullName, "src", "IPRO.Web")))
            dir = dir.Parent;
        return dir!.FullName;
    }

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray())).Replace("\r\n", "\n");

    private static string ChoiceJson(SiteDesignChoice c) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["template"] = c.Template, ["accent"] = c.Accent, ["background"] = c.Background, ["font"] = c.Font,
        ["headingSize"] = c.HeadingSize, ["bodySize"] = c.BodySize, ["buttons"] = c.Buttons, ["spacing"] = c.Spacing,
        ["heroStyle"] = c.HeroStyle, ["headerStyle"] = c.HeaderStyle, ["logoPosition"] = c.LogoPosition, ["logoSize"] = c.LogoSize
    });

    // ---------------------------------------------------------------- the six families (decision 82)

    [Fact]
    public void Every_line_of_work_offered_at_sign_up_has_a_family_and_the_profession_decides()
    {
        Assert.Equal(6, DesignFamilies.All.Count);
        foreach (var (name, edition) in Professions.Offered)
        {
            var family = DesignFamilies.For(name, edition);
            Assert.True(DesignFamilies.IsKey(family), name + " has no family");
        }

        Assert.Equal(DesignFamilies.HomeTrades, DesignFamilies.For("Plumber", Professions.Generic));
        Assert.Equal(DesignFamilies.HomeTrades, DesignFamilies.For(" plumber ", Professions.Generic));
        Assert.Equal(DesignFamilies.Outdoor, DesignFamilies.For("Snow removal", Professions.Generic));
        Assert.Equal(DesignFamilies.Health, DesignFamilies.For("Dentist", Professions.Generic));
        Assert.Equal(DesignFamilies.Offices, DesignFamilies.For("Lawyer", Professions.Generic));
        Assert.Equal(DesignFamilies.Offices, DesignFamilies.For("Accountant", Professions.Accountants));
        Assert.Equal(DesignFamilies.Creative, DesignFamilies.For("Photographer", Professions.Generic));
        // A trade nobody listed: the three financial editions are offices; a Generic account has no family, so nothing
        // is recommended over anything else.
        Assert.Equal(DesignFamilies.Offices, DesignFamilies.For("Estate liquidator", Professions.Mortgage));
        Assert.Equal(string.Empty, DesignFamilies.For("Estate liquidator", Professions.Generic));
        Assert.Equal(string.Empty, DesignFamilies.For(null, null));

        Assert.Equal("Home trades", DesignFamilies.NameOf(DesignFamilies.HomeTrades));
        Assert.Equal(string.Empty, DesignFamilies.NameOf("nothing"));
        // Known keys only, each once, in the gallery's order.
        Assert.Equal(new[] { DesignFamilies.HomeTrades, DesignFamilies.Creative },
            DesignFamilies.Clean(new[] { "creative", "home-trades", "creative", "made-up", null, " home-trades " }).ToArray());
    }

    [Fact]
    public void A_designs_families_are_kept_in_its_own_data_so_SuperAdmin_can_add_one_without_a_release()
    {
        var template = new WebsiteTemplate { TemplateKey = "on-call", Name = "On Call", LayoutJson = TradesLayout, IsActive = true };
        var design = WebsiteTemplateDesign.FromTemplate(template);
        Assert.Equal(new[] { DesignFamilies.HomeTrades }, design.Families.ToArray());

        design.Families = new List<string> { "creative", "building", "nonsense" };
        var again = WebsiteTemplateDesign.FromTemplate(new WebsiteTemplate { TemplateKey = "on-call", LayoutJson = design.ToLayoutJson() });
        Assert.Equal(new[] { DesignFamilies.Building, DesignFamilies.Creative }, again.Families.ToArray());
        Assert.Equal("classic-sidebar", again.Renderer);

        // A design stored before families existed has none, and is still a design.
        Assert.Empty(WebsiteTemplateDesign.FromTemplate(new WebsiteTemplate { TemplateKey = "old", LayoutJson = "{ \"renderer\": \"modern-professional\" }" }).Families);
    }

    [Fact]
    public void The_gallery_recommends_by_family_and_limits_nobody()
    {
        WebsiteTemplate T(int id, string key, string name, string layout) => new() { Id = id, TemplateKey = key, Name = name, BusinessType = "All", LayoutJson = layout, IsActive = true };
        var templates = new[]
        {
            T(1, "on-call", "On Call", TradesLayout),
            T(2, "private-brief", "Private Brief", "{ \"renderer\": \"editorial-visual\", \"families\": [ \"offices\" ] }"),
            T(3, "studio", "Studio", "{ \"renderer\": \"editorial-visual\", \"families\": [ \"creative\" ] }"),
            T(4, "plain", "Plain", "{ \"renderer\": \"modern-professional\" }")
        };

        var plumber = SiteDesigns.Catalog(templates, new AgentUser { Profession = "Plumber", BusinessType = Professions.Generic });
        Assert.Equal(new[] { "on-call" }, plumber.Items.Where(i => i.Recommended).Select(i => i.Key).ToArray());
        Assert.Equal("on-call", plumber.Items[0].Key);                 // the recommended one first
        Assert.Equal(4, plumber.Items.Count);                          // and every other one is still there

        var lawyer = SiteDesigns.Catalog(templates, new AgentUser { Profession = "Lawyer", BusinessType = Professions.Generic });
        Assert.Equal(new[] { "private-brief" }, lawyer.Items.Where(i => i.Recommended).Select(i => i.Key).ToArray());
        Assert.NotNull(lawyer.Find("on-call"));                        // decision 82: a lawyer may take a home-trades design

        // No family known: nothing is put ahead of anything else.
        var unknown = SiteDesigns.Catalog(templates, new AgentUser { Profession = "Estate liquidator", BusinessType = Professions.Generic });
        Assert.DoesNotContain(unknown.Items, i => i.Recommended);
    }

    // ---------------------------------------------------------------- the designs iPro ships

    [Fact]
    public async Task The_first_designs_are_put_in_once_with_their_families_and_a_removed_one_stays_removed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();

        var all = await db.WebsiteTemplates.AsNoTracking().ToListAsync();
        Assert.Equal(21, all.Count);
        Assert.Equal(18, WebsiteTemplateSeeder.ShippedDesigns808.Count);
        Assert.All(all, t => Assert.True(t.IsActive));
        Assert.Single(all, t => t.IsDefault);
        Assert.Equal(all.Count, all.Select(t => t.TemplateKey).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(all.Count, all.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Every design says whom it is recommended for, the three older ones too; every family has at least two.
        var families = all.ToDictionary(t => t.TemplateKey, t => WebsiteTemplateDesign.FromTemplate(t).Families);
        Assert.All(families, f => Assert.NotEmpty(f.Value));
        foreach (var (key, _, _) in DesignFamilies.All)
            Assert.True(families.Count(f => f.Value.Contains(key)) >= 2, key + " has fewer than two designs");
        Assert.Equal(new[] { DesignFamilies.Offices }, families[WebsiteTemplateSeeder.DefaultTemplateKey].ToArray());
        Assert.Equal(new[] { DesignFamilies.Creative }, families[WebsiteTemplateSeeder.EditorialVisualTemplateKey].ToArray());
        Assert.Equal(new[] { "on-call", "service-blue", "trades-bold" },
            families.Where(f => f.Value.Contains(DesignFamilies.HomeTrades)).Select(f => f.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());

        // Each is one of the three layouts with values iPro can draw; none is dark (a dark background does not make a
        // dark site in these layouts, the finding of 2026-12-26), and the offered fonts are fonts every device has.
        foreach (var shipped in WebsiteTemplateSeeder.ShippedDesigns808)
        {
            var design = WebsiteTemplateDesign.FromTemplate(all.Single(t => t.TemplateKey == shipped.Key));
            Assert.Contains(design.Renderer, new[] { "modern-professional", "classic-sidebar", "editorial-visual" });
            Assert.Matches("^#[0-9a-f]{6}$", design.AccentColor);
            Assert.Matches("^#[ef][0-9a-f]{5}$", design.BackgroundColor);
            Assert.Contains(SiteFonts.All, f => f.Files == null && f.List == design.FontFamily);
        }

        // What an adviser is offered: all of them, a plumber's three first.
        var catalog = await SiteDesigns.CatalogAsync(db, new AgentUser { Profession = "Plumber", BusinessType = Professions.Generic });
        Assert.Equal(21, catalog.Items.Count);
        Assert.Equal(new[] { "on-call", "service-blue", "trades-bold" }, catalog.Items.Take(3).Select(i => i.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.All(catalog.Items.Take(3), i => Assert.True(i.Recommended));

        // SuperAdmin removes one and changes another's families: the next start leaves both alone.
        db.WebsiteTemplates.Remove(await db.WebsiteTemplates.SingleAsync(t => t.TemplateKey == "gallery"));
        var studio = await db.WebsiteTemplates.SingleAsync(t => t.TemplateKey == "studio");
        var changed = WebsiteTemplateDesign.FromTemplate(studio);
        changed.Families = new List<string> { DesignFamilies.Health };
        studio.LayoutJson = changed.ToLayoutJson();
        var classic = await db.WebsiteTemplates.SingleAsync(t => t.TemplateKey == WebsiteTemplateSeeder.ClassicSidebarTemplateKey);
        var none = WebsiteTemplateDesign.FromTemplate(classic);
        none.Families = new List<string>();
        classic.LayoutJson = none.ToLayoutJson();
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await WebsiteTemplateSeeder.SeedAsync(db);   // the next start-up
        db.ChangeTracker.Clear();
        var after = await db.WebsiteTemplates.AsNoTracking().ToListAsync();
        Assert.Equal(20, after.Count);
        Assert.DoesNotContain(after, t => t.TemplateKey == "gallery");
        Assert.Equal(new[] { DesignFamilies.Health }, WebsiteTemplateDesign.FromTemplate(after.Single(t => t.TemplateKey == "studio")).Families.ToArray());
        // "No family" is a choice too, once SuperAdmin has saved one.
        Assert.Empty(WebsiteTemplateDesign.FromTemplate(after.Single(t => t.TemplateKey == WebsiteTemplateSeeder.ClassicSidebarTemplateKey)).Families);
    }

    // ---------------------------------------------------------------- the Design page

    [Fact]
    public async Task A_design_is_tried_on_the_advisers_own_pages_stored_only_by_Use_this_design_and_kept_by_Save()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var trades = new WebsiteTemplate { TemplateKey = "on-call", Name = "On Call", BusinessType = "All", LayoutJson = TradesLayout, IsActive = true };
        var retired = new WebsiteTemplate { TemplateKey = "retired-one", Name = "Retired", BusinessType = "All", LayoutJson = TradesLayout, IsActive = false };
        db.AddRange(trades, retired);
        var agent = await db.AgentUsers.SingleAsync(a => a.Id == agentId);
        agent.Profession = "Plumber";
        agent.BusinessType = Professions.Generic;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var was = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId);

        // The page: every design, the adviser's family, where the site stands.
        var page = Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).Design("current"));
        var model = Assert.IsType<WebsiteDesignViewModel>(page.Model);
        Assert.Equal(2, model.Count);
        Assert.Equal("Home trades", model.FamilyName);
        Assert.Equal("current", model.Open);
        using (var designs = JsonDocument.Parse(model.DesignsJson))
        {
            var items = designs.RootElement.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal("on-call", items[0].GetProperty("key").GetString());
            Assert.True(items[0].GetProperty("recommended").GetBoolean());
            Assert.DoesNotContain(items, i => i.GetProperty("key").GetString() == "retired-one");
            Assert.Equal(SiteFonts.All.Count, designs.RootElement.GetProperty("fonts").GetArrayLength());
        }
        using (var current = JsonDocument.Parse(model.CurrentJson))
            Assert.Equal(12, current.RootElement.EnumerateObject().Count());

        // The live view: the adviser's own site in the choice, nothing stored.
        db.ChangeTracker.Clear();
        var catalog = await SiteDesigns.CatalogAsync(db, agent);
        var choice = SiteDesigns.OwnChoice(catalog.Find("on-call")!) with { Accent = "#0b5cab", Buttons = "pill", Font = "'Open Sans', Arial, Helvetica, sans-serif", HeadingSize = 30 };
        var look = Batch21WebsiteTests.Website(db, agentId);
        var view = Assert.IsType<ViewResult>(await look.DesignPreview(ChoiceJson(choice)));
        Assert.Equal("~/Views/PublicWebsite/Index.cshtml", view.ViewName);
        Assert.Equal(true, (object?)look.ViewBag.IsTemplatePreview);                // noindex, forms switched off
        // 811: this adviser has no page yet, so the view is a sample page and its banner says so (with a published
        // page it says "Your own pages in this design", DesignFixes811Tests).
        Assert.Equal(IPRO.Web.Controllers.WebsiteController.NoPublishedPagesBanner, (string)look.ViewBag.PreviewBanner);
        var shown = Assert.IsType<PublicWebsiteViewModel>(view.Model).Website;
        Assert.Equal(trades.Id, shown.TemplateId);
        Assert.Equal("#0b5cab", shown.ThemeColor);
        Assert.Equal("pill", shown.ButtonStyleOverride);
        Assert.Equal("'Open Sans', Arial, Helvetica, sans-serif", shown.FontFamilyOverride);
        Assert.Equal(30, shown.HeadingFontSizeOverride);
        db.ChangeTracker.Clear();
        var untouched = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId);
        Assert.Equal((was.TemplateId, was.ThemeColor, was.ButtonStyleOverride), (untouched.TemplateId, untouched.ThemeColor, untouched.ButtonStyleOverride));

        // What is not a choice iPro offers is refused in a sentence, and reads nothing more.
        // 811: still a bad request, now a small page whose sentence carries a mark the Design page's script reads.
        foreach (var refusedChoice in new[] { "{ not json", null, ChoiceJson(choice with { Template = "retired-one" }), ChoiceJson(choice with { Accent = "green" }), ChoiceJson(choice with { Font = "Comic Sans MS" }) })
            Assert.Equal(400, Assert.IsType<ContentResult>(await Batch21WebsiteTests.Website(db, agentId).DesignPreview(refusedChoice)).StatusCode);

        // A refused "Use this design" changes nothing and goes back to the page with the reason.
        db.ChangeTracker.Clear();
        var refused = Batch21WebsiteTests.Website(db, agentId);
        Assert.Equal("Design", Assert.IsType<RedirectToActionResult>(await refused.DesignApply(ChoiceJson(choice with { Accent = "green" }))).ActionName);
        Assert.False(string.IsNullOrWhiteSpace(refused.TempData["Error"] as string));
        db.ChangeTracker.Clear();
        Assert.Equal(was.TemplateId, (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId)).TemplateId);

        // Use this design: the site takes the design and only what differs from it.
        var used = Batch21WebsiteTests.Website(db, agentId);
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await used.DesignApply(ChoiceJson(choice))).ActionName);
        Assert.Equal("On Call", used.TempData["DesignApplied"] as string);   // the card says it, and keeps saying it
        Assert.Null(used.TempData["Success"]);                               // not the line that closes after five seconds
        db.ChangeTracker.Clear();
        var now = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId);
        Assert.Equal(trades.Id, now.TemplateId);
        Assert.Equal("#0b5cab", now.ThemeColor);
        Assert.Equal("pill", now.ButtonStyleOverride);
        Assert.Equal("'Open Sans', Arial, Helvetica, sans-serif", now.FontFamilyOverride);
        Assert.Equal(30, now.HeadingFontSizeOverride);
        Assert.Equal((string.Empty, string.Empty, string.Empty), (now.BackgroundColorOverride, now.SectionSpacingOverride, now.HeroStyleOverride));
        Assert.Equal(was.SiteTitle, now.SiteTitle);                    // nothing else of the site moved
        Assert.Equal(was.IsPublished, now.IsPublished);

        // My Website's own form keeps the look as it is, whatever the post says (its hidden keepLook).
        db.ChangeTracker.Clear();
        await Batch21WebsiteTests.Website(db, agentId).Save(new AgentWebsite
        {
            TemplateId = was.TemplateId, SiteTitle = "Example Plumbing", ThemeColor = "#ff0000", FontFamilyOverride = "Georgia, 'Times New Roman', serif",
            HeadingFontSizeOverride = 14, ButtonStyleOverride = "square", BackgroundColorOverride = "#000000"
        }, null, applyTemplateDefaults: true, keepDomain: true, keepLook: true);
        db.ChangeTracker.Clear();
        var saved = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId);
        Assert.Equal("Example Plumbing", saved.SiteTitle);
        Assert.Equal((trades.Id, "#0b5cab", "pill", "'Open Sans', Arial, Helvetica, sans-serif", 30, string.Empty),
            (saved.TemplateId, saved.ThemeColor, saved.ButtonStyleOverride, saved.FontFamilyOverride, saved.HeadingFontSizeOverride, saved.BackgroundColorOverride));
    }

    [Fact]
    public async Task One_advisers_choice_never_touches_anothers_website()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (mine, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (theirs, theirSite) = await Batch21WebsiteTests.AdviserAsync(db);
        db.Add(new WebsiteTemplate { TemplateKey = "on-call", Name = "On Call", BusinessType = "All", LayoutJson = TradesLayout, IsActive = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == theirSite);

        var catalog = await SiteDesigns.CatalogAsync(db, null);
        var choice = ChoiceJson(SiteDesigns.OwnChoice(catalog.Find("on-call")!) with { Accent = "#0b5cab" });
        Assert.IsType<RedirectToActionResult>(await Batch21WebsiteTests.Website(db, mine).DesignApply(choice));
        db.ChangeTracker.Clear();

        var after = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == theirSite);
        Assert.Equal((before.TemplateId, before.ThemeColor), (after.TemplateId, after.ThemeColor));
        Assert.NotEqual(theirs, mine);
        // The choice carries no website and no adviser: the signed-in adviser's own site is the only one read.
        Assert.DoesNotContain("website", choice, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("agent", choice, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- fonts and headings

    [Fact]
    public void The_fonts_iPro_serves_are_its_own_files_each_with_its_licence()
    {
        Assert.Equal(13, SiteFonts.All.Count);
        Assert.Equal(new[] { "Clean Sans", "Editorial Serif", "Modern UI", "Times New Roman" }, SiteFonts.All.Take(4).Select(f => f.Name).ToArray());
        Assert.All(SiteFonts.All.Take(4), f => Assert.Null(f.Files));
        var served = SiteFonts.All.Skip(4).ToList();
        Assert.Equal(new[] { "Open Sans", "Lato", "Roboto", "Montserrat", "Poppins", "Source Sans", "Nunito", "Merriweather", "Playfair Display" }, served.Select(f => f.Name).ToArray());
        Assert.Equal(SiteFonts.All.Count, SiteFonts.All.Select(f => f.List).Distinct(StringComparer.Ordinal).Count());

        var folder = Path.Combine(RepoRoot(), "src", "IPRO.Web", "wwwroot", "fonts", "site");
        foreach (var font in served)
        {
            Assert.NotNull(font.Files);
            Assert.StartsWith(font.Family, font.List.TrimStart('\''), StringComparison.Ordinal);
            foreach (var file in font.Files!)
            {
                Assert.Matches("^[a-z0-9-]+\\.woff2$", file);
                var bytes = File.ReadAllBytes(Path.Combine(folder, file));
                Assert.Equal("wOF2", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
                Assert.True(bytes.Length < 200_000, file + " is larger than a trimmed font should be");
            }
            // The same font is asked for by whatever list starts with it.
            Assert.Same(font, SiteFonts.Served(font.List));
            var style = SiteFonts.FaceStyle(font.List);
            Assert.StartsWith("<style>@font-face{font-family:'" + font.Family + "';src:url('/fonts/site/" + font.Files[0] + "') format('woff2');", style);
            Assert.EndsWith("font-display:swap}</style>", style);
            Assert.Equal(font.Files.Count(), style.Split("@font-face").Length - 1);
            Assert.DoesNotContain("http", style);                       // never another company's server
        }

        // All of them together stay about half a megabyte.
        Assert.True(Directory.GetFiles(folder, "*.woff2").Sum(f => new FileInfo(f).Length) < 600_000);
        Assert.Equal(served.Sum(f => f.Files!.Count()), Directory.GetFiles(folder, "*.woff2").Length);

        // One licence text for each family iPro serves (SIL Open Font Licence 1.1).
        var licences = Directory.GetFiles(folder, "OFL-*.txt");
        Assert.Equal(served.Count, licences.Length);
        Assert.All(licences, l => Assert.Contains("SIL OPEN FONT LICENSE Version 1.1", File.ReadAllText(l)));

        // A font every device has needs no file, and neither does nothing at all.
        Assert.Equal(string.Empty, SiteFonts.FaceStyle("Arial, Helvetica, sans-serif"));
        Assert.Equal(string.Empty, SiteFonts.FaceStyle("Georgia, 'Times New Roman', serif"));
        Assert.Equal(string.Empty, SiteFonts.FaceStyle(null));
        Assert.Equal(string.Empty, SiteFonts.FaceStyle("'Made Up', sans-serif"));

        // Each layout writes the faces of the site's font and nothing else decides where a font comes from.
        foreach (var layout in new[] { "_ModernProfessional", "_ClassicSidebar", "_EditorialVisual" })
            Assert.Contains("@Html.Raw(IPRO.Entities.SiteFonts.FaceStyle(design.FontFamily))", Read("src", "IPRO.Web", "Views", "PublicWebsite", layout + ".cshtml"));
    }

    [Fact]
    public void Heading_size_moves_the_banner_heading_and_a_chosen_font_reaches_the_headings()
    {
        Assert.Equal("--heading-scale: 1;", WebsiteTemplateDesign.HeadingVars(22, null));
        Assert.Equal("--heading-scale: 1;", WebsiteTemplateDesign.HeadingVars(0, ""));
        Assert.Equal("--heading-scale: 1.182;", WebsiteTemplateDesign.HeadingVars(26, null));
        // 811: held between 0.85 and 1.35 (it was 0.7 to 1.5), so a banner heading is never tiny and never runs off the page.
        Assert.Equal("--heading-scale: 1.35;", WebsiteTemplateDesign.HeadingVars(40, null));
        Assert.Equal("--heading-scale: 0.85;", WebsiteTemplateDesign.HeadingVars(14, null));
        Assert.Equal("--heading-scale: 1; --site-heading-font: 'Open Sans', Arial, Helvetica, sans-serif;",
            WebsiteTemplateDesign.HeadingVars(22, "'Open Sans', Arial, Helvetica, sans-serif"));
        // Nothing but a font list is ever written into the page.
        Assert.DoesNotContain("}", WebsiteTemplateDesign.HeadingVars(22, "x; } body { display:none"));
        Assert.DoesNotContain("<", WebsiteTemplateDesign.HeadingVars(22, "</style><script>"));

        foreach (var layout in new[] { "_ModernProfessional", "_ClassicSidebar", "_EditorialVisual" })
            Assert.Contains("@Html.Raw(IPRO.Entities.WebsiteTemplateDesign.HeadingVars(design.HeadingFontSize, website.FontFamilyOverride))",
                Read("src", "IPRO.Web", "Views", "PublicWebsite", layout + ".cshtml"));
        Assert.Contains("font-size:calc(64px * var(--heading-scale, 1))", Read("src", "IPRO.Web", "Views", "PublicWebsite", "_ModernManagedPage.cshtml"));
        var classic = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_ClassicManagedPage.cshtml");
        // 811: what the headings draw with when the site chose no font is decided per design (Georgia for the three
        // designs iPro began with, the design's own font for the others: WebsiteTemplateDesign.HeadingFallbackFont).
        Assert.Contains(".classic-managed .cp-hero h1 { font-size:calc(52px * var(--heading-scale, 1)); line-height:1.05; font-family:var(--site-heading-font, @(Html.Raw(headingFallback)));", classic);
        // The owner's walk of 2026-12-27: on a phone the banner picture sat as a thumbnail beside the words.
        Assert.Contains(".classic-managed .cp-hero.layout-image-left,.classic-managed .cp-hero.layout-split{grid-template-columns:1fr}", classic);
        var editorial = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_EditorialManagedPage.cshtml");
        Assert.Contains("font-family:var(--site-heading-font, @(Html.Raw(headingFallback)))", editorial);
        Assert.Contains("font-size:calc(76px * var(--heading-scale, 1))", editorial);
        // The builder is told the same, so its canvas draws the same headings.
        Assert.Contains("? WebsiteTemplateDesign.HeadingFallbackFont(site.Template?.TemplateKey, design.FontFamily, string.Empty)",
            Read("src", "IPRO.Business", "SiteImport", "BuilderBeta.cs"));
    }

    // ---------------------------------------------------------------- the screens

    [Fact]
    public void My_Website_has_one_design_card_and_no_look_boxes_of_its_own()
    {
        var index = Read("src", "IPRO.Web", "Views", "Website", "Index.cshtml");
        Assert.Contains("<partial name=\"_DesignCard\"", index);
        Assert.Contains("<input type=\"hidden\" name=\"keepLook\" value=\"true\" />", index);
        foreach (var gone in new[] { "Website Themes", "Color Palettes", "name=\"ThemeColor\"", "name=\"TemplateId\"", "name=\"FontFamilyOverride\"", "name=\"HeadingFontSizeOverride\"",
                     "name=\"BackgroundColorOverride\"", "name=\"ButtonStyleOverride\"", "name=\"SectionSpacingOverride\"", "name=\"HeroStyleOverride\"", "Reset to Template Defaults" })
            Assert.DoesNotContain(gone, index);

        var card = Read("src", "IPRO.Web", "Views", "Website", "_DesignCard.cshtml");
        Assert.Contains("Your website's design", card);
        Assert.Contains("On your website now", card);
        Assert.Contains(">Change design</a>", card);
        Assert.Contains("Colours and fonts", card);
        Assert.Contains("@Url.Action(\"Design\", \"Website\", new { design = \"current\" })", card);
        // The owner, 2026-12-28 ("it brings me back to here"): after Use this design the card itself says it is done.
        Assert.Contains("<strong>Done. @justApplied is on your website now.</strong>", card);
        Assert.Contains(">See my website</a>", card);
        Assert.DoesNotContain("alert-dismissible", card);               // so it does not close by itself
        Assert.Contains("[\"JustApplied\"] = TempData[\"DesignApplied\"] as string", index);
        Assert.DoesNotContain("<select", card);                         // decision 83: no colour or font box before the site is seen
        Assert.DoesNotContain("type=\"color\"", card);

        // The Design page: the gallery first; the controls only in the step that has the live view.
        var page = Read("src", "IPRO.Web", "Views", "Website", "Design.cshtml");
        var gallery = page.IndexOf("id=\"designGallery\"", StringComparison.Ordinal);
        var adjust = page.IndexOf("id=\"designAdjust\"", StringComparison.Ordinal);
        var controls = page.IndexOf("id=\"designControls\"", StringComparison.Ordinal);
        var frame = page.IndexOf("id=\"designFrame\"", StringComparison.Ordinal);
        Assert.True(gallery > 0 && adjust > gallery && controls > adjust && frame > controls);
        Assert.Contains("title=\"Your own website in this design\"", page);
        // A narrow window: the controls wrap above the live view and nothing runs off the side (my walk, 2026-12-27).
        Assert.Contains("@@media (max-width: 1250px) { .design-adjust { grid-template-columns:minmax(0,1fr); }", page);
        Assert.Contains("Reset to this design's look</button>", page);   // the owner's wording, 2026-12-27
        Assert.Contains("Puts the colours, font and shapes back to the design's own.", page);
        Assert.Contains("Use this design", page);
        Assert.Contains("@Html.AntiForgeryToken()", page);
        Assert.Contains("action=\"/portal/Website/DesignApply\"", page);
        foreach (var size in new[] { "computer", "tablet", "phone" }) Assert.Contains($"data-width=\"{size}\"", page);

        var script = Read("src", "IPRO.Web", "wwwroot", "js", "design-page.js");
        Assert.Contains("Recommended for your business", script);
        Assert.Contains("More designs", script);
        Assert.DoesNotContain("innerHTML = item.name", script);         // names go through the escaping helper
        // The drawing of a design is the builder's own drawing code, copied between two marks.
        var picture = Read("src", "IPRO.Web", "wwwroot", "js", "design-picture.js");
        Assert.Contains("window.IproDesignPicture = { picture", picture);
        Assert.Contains("escapeHtml", picture);
    }

    [Fact]
    public void A_side_menus_sub_menus_open_and_close_and_the_one_being_read_starts_open()
    {
        // The owner's walk of 2026-12-27: "the menu with sub menues ... are open and it should be collapsable".
        var styles = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_ManagedPageStyles.cshtml");
        Assert.Contains(".header-sidebar .public-site-nav__item:not(.is-open) > .public-site-nav__children,\n    .header-sidebar .public-site-nav__item--mega:not(.is-open) > .public-site-nav__mega { display: none; }", styles);
        // 808: the Editorial design's menu bar sits under a notice bar, not on top of it.
        Assert.Contains(".header-overlay .public-site-header { position: absolute; top: auto;", styles);

        var nav = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_PublicNavigation.cshtml");
        Assert.Contains("data-branch-current=\"true\"", nav);
        Assert.Contains("matchMedia('(min-width: 901px)')", nav);
        Assert.Contains("header-sidebar", nav);
        Assert.Contains("aria-expanded", nav);
    }

    [Fact]
    public void The_guide_teaches_the_one_path_and_the_old_sections_are_gone()
    {
        var guide = Read("DOCS", "04_WEBSITE_BUILDER.md");
        Assert.Contains("\n## Choose a Design\n", guide);
        Assert.Contains("\n## Make a Design Yours\n", guide);
        foreach (var gone in new[] { "## Change the Template", "## Preview a Template", "## Choose a Complete Theme", "## Change the Theme Color", "## Reset to Template Defaults" })
            Assert.DoesNotContain(gone, guide);
        Assert.Contains("**Reset to this design's look**", guide);
        Assert.Contains("**Use this design**", guide);
        Assert.Contains("Open Sans, Lato, Roboto, Montserrat, Poppins,", guide);
        Assert.Contains("Your website asks no other company for its font.", guide);
    }
}
