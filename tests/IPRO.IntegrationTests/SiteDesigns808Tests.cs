using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 808 (the owner, 2026-12-26; decisions 79 to 82), contract v0.6: the look an adviser chooses in the builder
// reaches their site. One list of designs (iPro's templates); the choice travels in a "0.6" return, is shown on the
// review page and in the look, goes on with the pages, and is put back with them.
public class SiteDesigns808Tests
{
    private static WebsiteTemplate Template(int id, string key, string name, string business = "", string? layout = null, bool active = true) => new()
    {
        Id = id, TemplateKey = key, Name = name, BusinessType = business, IsActive = active,
        LayoutJson = layout ?? "{}"
    };

    private const string TradesLayout = """
        { "renderer": "classic-sidebar", "accentColor": "#b4361a", "backgroundColor": "#f7f4ef", "fontFamily": "Georgia, 'Times New Roman', serif",
          "headingFontSize": 24, "bodyFontSize": 18, "heroStyle": "clean", "sectionSpacing": "comfortable", "buttonStyle": "pill" }
        """;

    [Fact]
    public void The_one_list_is_iPros_templates_recommended_first_and_never_limited_to_them()
    {
        var agent = new AgentUser { BusinessType = "Generic" };
        var catalog = SiteDesigns.Catalog(new[]
        {
            Template(1, "modern-professional", "Professional Adviser", "Insurance / Financial"),
            Template(2, "home-trades-bold", "Home trades, bold", "Generic", TradesLayout),
            Template(3, "retired-one", "Retired", "Generic", active: false),
            Template(4, "Has Spaces", "A key the contract cannot carry"),
            Template(5, "editorial-visual", "Editorial Visual")
        }, agent);

        // The adviser's own kind first, then by name; every active one is there (decision 82: recommended, not restricted).
        Assert.Equal(new[] { "home-trades-bold", "editorial-visual", "modern-professional" }, catalog.Items.Select(i => i.Key).ToArray());
        Assert.Equal(new[] { true, false, false }, catalog.Items.Select(i => i.Recommended).ToArray());
        Assert.Null(catalog.Find("retired-one"));
        Assert.Null(catalog.Find("Has Spaces"));

        // What the builder is told of one: its own values and what draws it, nothing of a site.
        var item = JsonSerializer.SerializeToNode(SiteDesigns.Item(catalog.Find("home-trades-bold")!))!;
        Assert.Equal("home-trades-bold", item["key"]!.GetValue<string>());
        Assert.Equal("Home trades, bold", item["name"]!.GetValue<string>());
        Assert.Equal("classic", item["layout"]!.GetValue<string>());
        Assert.True(item["recommended"]!.GetValue<bool>());
        var look = item["look"]!;
        Assert.Equal("#b4361a", look["accent"]!.GetValue<string>());
        Assert.Equal("#f7f4ef", look["background"]!.GetValue<string>());
        Assert.Equal("pill", look["buttons"]!.GetValue<string>());
        Assert.Equal("comfortable", look["spacing"]!.GetValue<string>());
        Assert.Equal("clean", look["heroStyle"]!.GetValue<string>());
        Assert.Equal("classic-sidebar", look["design"]!.GetValue<string>());
        Assert.Equal("62px", look["vars"]!["--section-space"]!.GetValue<string>());
        Assert.Equal("999px", look["vars"]!["--button-radius"]!.GetValue<string>());
        Assert.Null(look["headerClass"]);

        // The fonts offered are the one list (SiteFonts): the four a device has first, then the ones iPro serves; never
        // more than the builder keeps (its MaxFonts, 40).
        Assert.Equal(new[] { WebsiteFontChoices.CleanSans, WebsiteFontChoices.EditorialSerif, WebsiteFontChoices.ModernUi, WebsiteFontChoices.TimesNewRoman },
            SiteDesigns.Fonts.Take(4).Select(f => f.List).ToArray());
        Assert.Equal(SiteFonts.All.Select(f => f.List).ToArray(), SiteDesigns.Fonts.Select(f => f.List).ToArray());
        Assert.Equal(13, SiteDesigns.Fonts.Count);
        Assert.True(SiteDesigns.Fonts.Count <= 40);
        Assert.Equal(60, SiteDesigns.MaxItems);
    }

    [Fact]
    public void A_choice_is_held_to_what_iPro_offers_and_keeps_only_what_differs_from_the_design()
    {
        var catalog = SiteDesigns.Catalog(new[] { Template(1, "modern-professional", "Professional Adviser"), Template(2, "home-trades-bold", "Home trades, bold", "", TradesLayout) }, null);
        var offer = catalog.Find("home-trades-bold")!;
        var own = SiteDesigns.OwnChoice(offer);
        Assert.Empty(SiteDesigns.Problems(own, catalog));

        // Each rule of section 2.1, one at a time.
        Assert.Contains("no longer offered", SiteDesigns.Problems(own with { Template = "gone" }, catalog).Single());
        Assert.Single(SiteDesigns.Problems(own with { Accent = "red" }, catalog));
        Assert.Single(SiteDesigns.Problems(own with { Background = "#12345" }, catalog));
        Assert.Single(SiteDesigns.Problems(own with { Font = "Comic Sans MS" }, catalog));
        Assert.Single(SiteDesigns.Problems(own with { HeadingSize = 41 }, catalog));
        Assert.Single(SiteDesigns.Problems(own with { BodySize = 11 }, catalog));
        Assert.Single(SiteDesigns.Problems(own with { Buttons = "soft" }, catalog));          // the builder's word is "rounded"
        Assert.Single(SiteDesigns.Problems(own with { Spacing = "tight" }, catalog));
        Assert.Single(SiteDesigns.Problems(own with { HeroStyle = "loud" }, catalog));
        Assert.Single(SiteDesigns.Problems(own with { HeaderStyle = "sticky" }, catalog));
        Assert.Single(SiteDesigns.Problems(own with { LogoPosition = "right" }, catalog));
        Assert.Single(SiteDesigns.Problems(own with { LogoSize = "huge" }, catalog));
        Assert.Empty(SiteDesigns.Problems(own with { Font = WebsiteFontChoices.ModernUi, Buttons = "rounded", HeroStyle = "gradient" }, catalog));
        // A font from before the four lists is taken only as the site's own present font: the builder sends it back
        // unchanged when the adviser moves only a colour (the review of 2026-12-27).
        Assert.Single(SiteDesigns.Problems(own with { Font = "Georgia, serif" }, catalog));
        Assert.Empty(SiteDesigns.Problems(own with { Font = "Georgia, serif" }, catalog, "Georgia, serif"));
        Assert.Single(SiteDesigns.Problems(own with { Font = "Comic Sans MS" }, catalog, "Georgia, serif"));
        Assert.Equal("Georgia, serif", SiteDesigns.PresentFont(new AgentWebsite { FontFamilyOverride = " Georgia, serif " }));

        // The design's own values leave no override; a moved value becomes the site's own.
        var site = new AgentWebsite { ThemeColor = "#003366", FontFamilyOverride = "x", HeadingFontSizeOverride = 30, HeaderSettingsJson = "{\"Style\":\"compact\",\"ButtonText\":\"Call us\"}" };
        SiteDesigns.Apply(site, offer, own with { Accent = "#0A7C3E", BodySize = 16, Buttons = "rounded", LogoPosition = "center" });
        Assert.Equal(2, site.TemplateId);
        Assert.Equal("#0a7c3e", site.ThemeColor);
        Assert.Equal((string.Empty, 0, 16, string.Empty), (site.FontFamilyOverride, site.HeadingFontSizeOverride, site.BodyFontSizeOverride, site.BackgroundColorOverride));
        Assert.Equal(("soft", string.Empty, string.Empty), (site.ButtonStyleOverride, site.SectionSpacingOverride, site.HeroStyleOverride));
        var header = WebsiteHeaderSettings.FromJson(site.HeaderSettingsJson);
        Assert.Equal(("standard", "center", "medium", "Call us"), (header.Style, header.LogoPosition, header.LogoSize, header.ButtonText));

        // The sentences the review pages show.
        var before = new SiteDesignChoice("modern-professional", "#1457d9", "#f4f7fb", WebsiteFontChoices.CleanSans, 22, 17, "rounded", "spacious", "gradient", "standard", "left", "medium");
        var changes = SiteDesigns.Changes(before, own, "Professional Adviser", "Home trades, bold");
        Assert.Contains("Design: from Professional Adviser to Home trades, bold", changes);
        Assert.Contains("Accent colour: from #1457d9 to #b4361a", changes);
        Assert.Contains("Font: from Clean Sans to Editorial Serif", changes);
        Assert.Contains("Buttons: from rounded to pill", changes);
        Assert.Empty(SiteDesigns.Changes(before, before, "a", "a"));
    }

    [Theory]
    [InlineData("{\"template\":\"a\"}")]                                             // keys missing
    [InlineData("[]")]
    [InlineData("")]
    [InlineData("{\"template\":\"a\",\"accent\":\"#111111\",\"background\":\"#ffffff\",\"font\":\"f\",\"headingSize\":\"22\",\"bodySize\":17,\"buttons\":\"pill\",\"spacing\":\"compact\",\"heroStyle\":\"clean\",\"headerStyle\":\"standard\",\"logoPosition\":\"left\",\"logoSize\":\"medium\"}")]
    [InlineData("{\"template\":\"a\",\"accent\":\"#111111\",\"background\":\"#ffffff\",\"font\":\"f\",\"headingSize\":22,\"bodySize\":17,\"buttons\":\"pill\",\"spacing\":\"compact\",\"heroStyle\":\"clean\",\"headerStyle\":\"standard\",\"logoPosition\":\"left\",\"logoSize\":\"medium\",\"extra\":1}")]
    [InlineData("{\"template\":null,\"accent\":\"#111111\",\"background\":\"#ffffff\",\"font\":\"f\",\"headingSize\":22,\"bodySize\":17,\"buttons\":\"pill\",\"spacing\":\"compact\",\"heroStyle\":\"clean\",\"headerStyle\":\"standard\",\"logoPosition\":\"left\",\"logoSize\":\"medium\"}")]
    public void A_design_asked_about_is_exactly_the_twelve_keys_each_of_its_kind(string json) =>
        Assert.Null(SiteDesigns.ReadChoice(json, out _));

    private static JsonObject DesignNode(SiteDesignChoice c) => new()
    {
        ["template"] = c.Template, ["accent"] = c.Accent, ["background"] = c.Background, ["font"] = c.Font, ["headingSize"] = c.HeadingSize, ["bodySize"] = c.BodySize,
        ["buttons"] = c.Buttons, ["spacing"] = c.Spacing, ["heroStyle"] = c.HeroStyle, ["headerStyle"] = c.HeaderStyle, ["logoPosition"] = c.LogoPosition, ["logoSize"] = c.LogoSize
    };

    private static readonly SiteDesignChoice NotChanged = new(string.Empty, string.Empty, string.Empty, string.Empty, 0, 0, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

    // A return of the hand-over that states "0.6" and carries `design`.
    private static byte[] ReturnWith(byte[] handover, JsonObject? design, Action<JsonObject>? more = null) =>
        SiteHandoverReturn572Tests.Return(handover, t =>
        {
            t["contractVersion"] = "0.6";
            if (design != null) t["design"] = design;
            more?.Invoke(t);
        });

    [Fact]
    public async Task A_design_chosen_in_the_builder_is_shown_published_with_the_pages_and_put_back_with_them()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new BuilderImport571Tests.MemoryBlob();
        var email = new RecordingEmail();
        var seeded = await BuilderBeta585Tests.SeedAsync(db, blob);
        db.WebsiteTemplates.Add(new WebsiteTemplate { TemplateKey = "home-trades-bold", Name = "Home trades, bold", BusinessType = "Generic", LayoutJson = TradesLayout, IsActive = true });
        await db.SaveChangesAsync();
        var was = await db.AgentWebsites.AsNoTracking().Include(w => w.Template).SingleAsync(w => w.Id == seeded.Site.Id);
        var wasKey = was.Template!.TemplateKey;
        await BuilderBeta.SetAsync(db, seeded.Site.AgentUserId, enabled: true, adviserPublishes: true, "owner");

        // 1. The session says which designs there are, and where the site stands among them.
        var pass = await BuilderBeta.IssuePassAsync(db, seeded.Site, false, DateTime.UtcNow);
        var opened = BuilderBeta585Tests.Body(await BuilderBeta585Tests.Api(db, blob, email, pass).Open());
        var token = opened["sessionToken"]!.GetValue<string>();
        var keys = opened["designs"]!["items"]!.AsArray().Select(i => i!["key"]!.GetValue<string>()).ToList();
        Assert.Contains("home-trades-bold", keys);
        Assert.Contains(wasKey, keys);
        Assert.Equal(SiteFonts.All.Count, opened["designs"]!["fonts"]!.AsArray().Count);
        Assert.Equal(wasKey, opened["look"]!["template"]!.GetValue<string>());
        Assert.Equal("standard", opened["look"]!["headerStyle"]!.GetValue<string>());
        Assert.NotNull(opened["look"]!["spacing"]);
        var file = Assert.IsType<FileContentResult>(await BuilderBeta585Tests.Api(db, blob, email, token).Handover());

        // 2. "How would this choice look?": iPro works it out; nothing is stored.
        var catalog = await SiteDesigns.CatalogAsync(db, null);
        var choice = SiteDesigns.OwnChoice(catalog.Find("home-trades-bold")!) with { Accent = "#0a7c3e", LogoPosition = "center" };
        var asked = BuilderBeta585Tests.Body(await BuilderBeta585Tests.Api(db, blob, email, token, Encoding.UTF8.GetBytes(DesignNode(choice).ToJsonString())).LookOf());
        Assert.Equal("classic-sidebar", asked["look"]!["design"]!.GetValue<string>());
        Assert.Equal("#0a7c3e", asked["look"]!["accent"]!.GetValue<string>());
        Assert.Equal("home-trades-bold", asked["look"]!["template"]!.GetValue<string>());
        Assert.Contains("logo-center", asked["look"]!["headerClass"]!.GetValue<string>());
        var refusedLook = Assert.IsType<UnprocessableEntityObjectResult>(await BuilderBeta585Tests.Api(db, blob, email, token,
            Encoding.UTF8.GetBytes(DesignNode(choice with { Accent = "green" }).ToJsonString())).LookOf());
        Assert.Contains("accent colour", JsonSerializer.Serialize(refusedLook.Value));
        Assert.Equal(was.ThemeColor, await db.AgentWebsites.Where(w => w.Id == seeded.Site.Id).Select(w => w.ThemeColor).SingleAsync());

        // 3. The return says "0.6" and carries the choice: it waits for the adviser's review, which says what changes.
        var sent = Assert.IsType<ObjectResult>(await BuilderBeta585Tests.Api(db, blob, email, token,
            ReturnWith(file.FileContents, DesignNode(choice), t => SiteHandoverReturn572Tests.Block(t, "about", 0)["heading"] = "About the bakery")).Return());
        Assert.Equal(202, sent.StatusCode);
        var importId = await db.WebsiteBuilderImports.Select(i => i.Id).SingleAsync();
        var review = Assert.IsType<ViewResult>(await BuilderBeta585Tests.Portal(db, blob, seeded.Site.AgentUserId).Review(importId));
        var model = Assert.IsType<WebsiteBuilderReviewViewModel>(review.Model);
        Assert.Contains(model.DesignChanges!, c => c.StartsWith("Design: from ", StringComparison.Ordinal) && c.EndsWith(" to Home trades, bold", StringComparison.Ordinal));
        Assert.Contains(model.DesignChanges!, c => c.EndsWith(" to #0a7c3e", StringComparison.Ordinal));
        var html = await BuilderBeta585Tests.RenderPortalAsync("~/Views/WebsiteBuilder/Review.cshtml", model);
        Assert.Contains("Your website's look changes too", html);
        Assert.Contains("to Home trades, bold", html);

        // The look at it draws the chosen design, and says so.
        db.ChangeTracker.Clear();
        var import = await db.WebsiteBuilderImports.AsNoTracking().SingleAsync(i => i.Id == importId);
        var look = await BuilderImportPreviewBuilder.BuildAsync(db, import, "about", null, null);
        Assert.Equal("home-trades-bold", look!.Website.Template!.TemplateKey);
        Assert.Equal("#0a7c3e", look.Website.ThemeColor);
        Assert.Contains(BuilderImportPreviewBuilder.ChosenDesignNote, look.PreviewNote);
        Assert.DoesNotContain(BuilderImportPreviewBuilder.OwnDesignNote, look.PreviewNote);

        // 4. Published: the site has the design, the accent the adviser moved, and nothing else of its own.
        Assert.IsType<RedirectToActionResult>(await BuilderBeta585Tests.Portal(db, blob, seeded.Site.AgentUserId).Publish(importId, model.Plan.Fingerprint));
        db.ChangeTracker.Clear();
        var now = await db.AgentWebsites.AsNoTracking().Include(w => w.Template).SingleAsync(w => w.Id == seeded.Site.Id);
        Assert.Equal("home-trades-bold", now.Template!.TemplateKey);
        Assert.Equal("#0a7c3e", now.ThemeColor);
        Assert.Equal((string.Empty, 0, 0, string.Empty, string.Empty, string.Empty, string.Empty),
            (now.FontFamilyOverride, now.HeadingFontSizeOverride, now.BodyFontSizeOverride, now.BackgroundColorOverride, now.ButtonStyleOverride, now.SectionSpacingOverride, now.HeroStyleOverride));
        Assert.Equal("center", WebsiteHeaderSettings.FromJson(now.HeaderSettingsJson).LogoPosition);
        Assert.Equal("About the bakery", await db.WebsiteContentBlocks.Where(b => b.WebsitePage.Slug == "about" && b.SortOrder == 0).Select(b => b.Heading).SingleAsync());
        var kept = SiteSnapshot.FromJson(await db.WebsiteBuilderImports.Where(i => i.Id == importId).Select(i => i.SnapshotJson).SingleAsync())!;
        Assert.Equal(was.ThemeColor, kept.Look!.ThemeColor);
        Assert.Equal("left", kept.Look.LogoPosition);

        // 5. Put back: the look the site had comes back with its pages.
        Assert.IsType<RedirectToActionResult>(await BuilderBeta585Tests.Portal(db, blob, seeded.Site.AgentUserId).PutBack());
        db.ChangeTracker.Clear();
        var back = await db.AgentWebsites.AsNoTracking().Include(w => w.Template).SingleAsync(w => w.Id == seeded.Site.Id);
        Assert.Equal(wasKey, back.Template!.TemplateKey);
        Assert.Equal(was.ThemeColor, back.ThemeColor);
        Assert.Equal("left", WebsiteHeaderSettings.FromJson(back.HeaderSettingsJson).LogoPosition);
    }

    [Fact]
    public async Task A_return_that_says_not_changed_leaves_the_look_alone_and_a_broken_design_is_refused()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new BuilderImport571Tests.MemoryBlob();
        var email = new RecordingEmail();
        var seeded = await BuilderBeta585Tests.SeedAsync(db, blob);
        db.WebsiteTemplates.Add(new WebsiteTemplate { TemplateKey = "home-trades-bold", Name = "Home trades, bold", LayoutJson = TradesLayout, IsActive = true });
        await db.SaveChangesAsync();
        await BuilderBeta.SetAsync(db, seeded.Site.AgentUserId, enabled: true, adviserPublishes: true, "owner");
        var token = await BuilderBeta585Tests.SessionAsync(db, seeded.Site);
        var file = Assert.IsType<FileContentResult>(await BuilderBeta585Tests.Api(db, blob, email, token).Handover());
        var catalog = await SiteDesigns.CatalogAsync(db, null);
        var choice = SiteDesigns.OwnChoice(catalog.Find("home-trades-bold")!);

        // What the reader says of a package, as the builder's door reads it (the door itself takes five sends in ten minutes).
        var siteRow = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == seeded.Site.Id);
        var handoverId = await db.WebsiteBuilderHandovers.AsNoTracking().Select(h => h.HandoverId).SingleAsync();
        async Task<string> Problems(byte[] zip)
        {
            var read = BuilderPackageReader.Read(zip, await BuilderImportService.ContextAsync(db, siteRow, 0, handoverId));
            Assert.False(read.IsValid);
            return string.Join(" | ", read.Problems.Select(x => x.Message));
        }

        // A "0.6" package always has `design`; a "0.4" or "0.5" one never does.
        Assert.Contains("is missing \"design\"", await Problems(ReturnWith(file.FileContents, null)));
        Assert.Contains("a key the contract does not have: \"design\"", await Problems(SiteHandoverReturn572Tests.Return(file.FileContents, t => t["design"] = DesignNode(choice))));
        // "Not changed" is every value empty; a value iPro does not offer is said in a sentence.
        Assert.Contains("the look was not changed", await Problems(ReturnWith(file.FileContents, DesignNode(NotChanged with { Accent = "#111111" }))));
        Assert.Contains("button shape", await Problems(ReturnWith(file.FileContents, DesignNode(choice with { Buttons = "soft" }))));
        var eleven = DesignNode(choice);
        eleven.Remove("logoSize");
        Assert.Contains("design is missing \"logoSize\"", await Problems(ReturnWith(file.FileContents, eleven)));
        var wrongKind = DesignNode(choice);
        wrongKind["headingSize"] = "24";
        Assert.Contains("\"headingSize\" must be a whole number", await Problems(ReturnWith(file.FileContents, wrongKind)));
        // Switched off (Builder:DesignsOff): a session opened before the switch still shows designs, so its choice is
        // refused with what to do; a package that left the look alone still passes.
        var switchedOff = (await BuilderImportService.ContextAsync(db, siteRow, 0, handoverId)) with { DesignsOff = true };
        var offRead = BuilderPackageReader.Read(ReturnWith(file.FileContents, DesignNode(choice)), switchedOff);
        Assert.Contains("switched off for now", string.Join(" | ", offRead.Problems.Select(x => x.Message)));
        Assert.True(BuilderPackageReader.Read(ReturnWith(file.FileContents, DesignNode(NotChanged)), switchedOff).IsValid);
        // A site built from scratch chooses no design: only a return of a site opened from iPro can.
        Assert.False(BuilderPackageReader.Read(ReturnWith(file.FileContents, DesignNode(choice)), BuilderImportContext.DesignerTemplate()).IsValid);
        // And at the door: a design retired since the adviser chose it is refused with a sentence for them.
        var refused = Assert.IsType<UnprocessableEntityObjectResult>(await BuilderBeta585Tests.Api(db, blob, email, token,
            ReturnWith(file.FileContents, DesignNode(choice with { Template = "retired-design" }))).Return());
        Assert.Contains("no longer offered", JsonSerializer.Serialize(refused.Value));
        Assert.Empty(await db.WebsiteBuilderImports.ToListAsync());

        // Not changed: the adviser recolours the site in My Website while the draft is open, then publishes the draft.
        var sent = Assert.IsType<ObjectResult>(await BuilderBeta585Tests.Api(db, blob, email, token,
            ReturnWith(file.FileContents, DesignNode(NotChanged), t => SiteHandoverReturn572Tests.Block(t, "about", 0)["heading"] = "About the bakery")).Return());
        Assert.Equal(202, sent.StatusCode);
        await db.AgentWebsites.Where(w => w.Id == seeded.Site.Id).ExecuteUpdateAsync(s => s.SetProperty(w => w.ThemeColor, "#7a1f3d").SetProperty(w => w.ButtonStyleOverride, "pill"));
        var templateBefore = await db.AgentWebsites.Where(w => w.Id == seeded.Site.Id).Select(w => w.TemplateId).SingleAsync();
        var importId = await db.WebsiteBuilderImports.Select(i => i.Id).SingleAsync();
        db.ChangeTracker.Clear();
        var review = Assert.IsType<ViewResult>(await BuilderBeta585Tests.Portal(db, blob, seeded.Site.AgentUserId).Review(importId));
        var model = Assert.IsType<WebsiteBuilderReviewViewModel>(review.Model);
        Assert.Empty(model.DesignChanges!);
        Assert.DoesNotContain("look changes too", await BuilderBeta585Tests.RenderPortalAsync("~/Views/WebsiteBuilder/Review.cshtml", model));
        Assert.IsType<RedirectToActionResult>(await BuilderBeta585Tests.Portal(db, blob, seeded.Site.AgentUserId).Publish(importId, model.Plan.Fingerprint));
        db.ChangeTracker.Clear();
        var now = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == seeded.Site.Id);
        Assert.Equal(("#7a1f3d", "pill", templateBefore), (now.ThemeColor, now.ButtonStyleOverride, now.TemplateId));
        // Its copy of the site keeps no look, so putting it back would not undo the adviser's recolouring either.
        Assert.Null(SiteSnapshot.FromJson(await db.WebsiteBuilderImports.Where(i => i.Id == importId).Select(i => i.SnapshotJson).SingleAsync())!.Look);
        Assert.IsType<RedirectToActionResult>(await BuilderBeta585Tests.Portal(db, blob, seeded.Site.AgentUserId).PutBack());
        db.ChangeTracker.Clear();
        Assert.Equal("#7a1f3d", await db.AgentWebsites.Where(w => w.Id == seeded.Site.Id).Select(w => w.ThemeColor).SingleAsync());
    }

    // The review of 2026-12-27: a control moved and moved back makes the builder send a FILLED design that is the look
    // the site already has. It changes nothing and the review says nothing, so it must be as "not changed": no look kept
    // for putting back, or a later recolouring in My Website would be undone by Put my previous site back.
    [Fact]
    public async Task A_design_that_is_the_look_the_site_already_has_is_as_not_changed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new BuilderImport571Tests.MemoryBlob();
        var email = new RecordingEmail();
        var seeded = await BuilderBeta585Tests.SeedAsync(db, blob);
        await BuilderBeta.SetAsync(db, seeded.Site.AgentUserId, enabled: true, adviserPublishes: true, "owner");
        var token = await BuilderBeta585Tests.SessionAsync(db, seeded.Site);
        var file = Assert.IsType<FileContentResult>(await BuilderBeta585Tests.Api(db, blob, email, token).Handover());
        var catalog = await SiteDesigns.CatalogAsync(db, null);
        var present = SiteDesigns.Current(await db.AgentWebsites.AsNoTracking().Include(w => w.Template).SingleAsync(w => w.Id == seeded.Site.Id), catalog);
        Assert.NotEqual(string.Empty, present.Template);

        var sent = Assert.IsType<ObjectResult>(await BuilderBeta585Tests.Api(db, blob, email, token,
            ReturnWith(file.FileContents, DesignNode(present), t => SiteHandoverReturn572Tests.Block(t, "about", 0)["heading"] = "About the bakery")).Return());
        Assert.Equal(202, sent.StatusCode);
        var importId = await db.WebsiteBuilderImports.Select(i => i.Id).SingleAsync();
        db.ChangeTracker.Clear();
        var model = Assert.IsType<WebsiteBuilderReviewViewModel>(Assert.IsType<ViewResult>(await BuilderBeta585Tests.Portal(db, blob, seeded.Site.AgentUserId).Review(importId)).Model);
        Assert.Empty(model.DesignChanges!);
        Assert.IsType<RedirectToActionResult>(await BuilderBeta585Tests.Portal(db, blob, seeded.Site.AgentUserId).Publish(importId, model.Plan.Fingerprint));
        db.ChangeTracker.Clear();
        Assert.Null(SiteSnapshot.FromJson(await db.WebsiteBuilderImports.Where(i => i.Id == importId).Select(i => i.SnapshotJson).SingleAsync())!.Look);

        // The adviser recolours in My Website afterwards; putting the pages back leaves that alone.
        await db.AgentWebsites.Where(w => w.Id == seeded.Site.Id).ExecuteUpdateAsync(s => s.SetProperty(w => w.ThemeColor, "#7a1f3d"));
        Assert.IsType<RedirectToActionResult>(await BuilderBeta585Tests.Portal(db, blob, seeded.Site.AgentUserId).PutBack());
        db.ChangeTracker.Clear();
        Assert.Equal("#7a1f3d", await db.AgentWebsites.Where(w => w.Id == seeded.Site.Id).Select(w => w.ThemeColor).SingleAsync());
    }

    [Fact]
    public void The_two_sides_can_be_released_or_taken_back_apart()
    {
        // The session sends `designs` unless it is switched off, and a hand-over never states "0.6".
        var api = Lock583.Read(@"src\IPRO.Web\Controllers\BuilderApiController.cs");
        Assert.Contains("var designs = _configuration.GetValue<bool>(\"Builder:DesignsOff\") ? null : await SiteDesigns.CatalogAsync(_db, agent, SiteDesigns.MaxItems);", api);
        Assert.Contains("designs = designs == null ? null : SiteDesigns.Designs(designs),", api);
        Assert.Contains("[HttpPost(\"look\")]", api);
        Assert.Contains("if (_configuration.GetValue<bool>(\"Builder:DesignsOff\")) context = context with { DesignsOff = true };", api);
        Assert.DoesNotContain("VersionWithDesign", Lock583.Read(@"src\IPRO.Business\SiteImport\SiteHandoverBuilder.cs"));
        Assert.Equal(new[] { "0.4", "0.5", "0.6" }, BuilderContract.Versions);

        // The contract says the same.
        var contract = Lock583.Read(@"DOCS\TEMPLATE_BUILDER_CONTRACT.md");
        Assert.Contains("- **v0.6 is v0.5 plus the top-level `design`**", contract);
        Assert.Contains("Exactly these twelve keys, always all of them.", contract);
        Assert.Contains("`POST <ipro>/builder-api/look`", contract);
        foreach (var key in SiteDesigns.ChoiceKeys) Assert.Contains($"\"{key}\":", contract);
    }
}
