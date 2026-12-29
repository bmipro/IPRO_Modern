using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 811, the defects a read of the Design page and the three layouts found after the owner's first staging test
// (2026-12-29): D1 the choice posted by Use this design, D2 a website whose design was withdrawn, D3 and D7 the bright
// and light banner styles, D4 what the live view leaves out, D5 the live view's links, D6 the side column and three
// header settings, D8 a design withdrawn while the page is open, D9 the headings' font, D10 the banner heading's
// size; and My Website's line of links into the guided set-up.
public class DesignFixes811Tests
{
    private const string OnCallLayout = """
        { "renderer": "classic-sidebar", "accentColor": "#b42318", "backgroundColor": "#faf7f5", "fontFamily": "Arial, Helvetica, sans-serif",
          "headingFontSize": 22, "bodyFontSize": 17, "heroStyle": "classic", "sectionSpacing": "compact", "buttonStyle": "square",
          "families": [ "home-trades" ] }
        """;

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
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

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    // ---------------------------------------------------------------- D1: what Use this design posts

    [Fact]
    public void D1_Use_this_design_posts_the_choice_as_it_is_at_that_moment()
    {
        var script = Read("src", "IPRO.Web", "wwwroot", "js", "design-page.js");
        // One place writes the hidden field, from the choice as it stands.
        Assert.Contains("function keepChoice() {\n    choiceField.value = choice ? JSON.stringify(choice) : \"\";\n  }", script);
        Assert.Equal(1, Count(script, "choiceField.value ="));
        // A change writes it at once, before the wait that draws the view.
        Assert.Contains("function later() {\n    keepChoice();\n    window.clearTimeout(timer);\n    timer = window.setTimeout(showPreview, 300);\n  }", script);
        // And the form writes it again when it is sent.
        Assert.Contains("choiceField.form.addEventListener(\"submit\", (event) => {\n    if (!choice) { event.preventDefault(); return; }\n    keepChoice();\n  });", script);
        // Opening a design, drawing the view, a change and the send: four places at least.
        Assert.True(Count(script, "keepChoice();") >= 4);

        var page = Read("src", "IPRO.Web", "Views", "Website", "Design.cshtml");
        Assert.Contains("<input type=\"hidden\" name=\"choice\" id=\"designChoice\" value=\"\" />", page);
    }

    // ---------------------------------------------------------------- D2: a design iPro withdrew

    [Fact]
    public async Task D2_A_website_whose_design_was_withdrawn_is_told_so_on_its_card_and_on_the_Design_page()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        db.Add(new WebsiteTemplate { TemplateKey = "on-call", Name = "On Call", BusinessType = "All", LayoutJson = OnCallLayout, IsActive = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // A design that is offered: the card has its drawing, and the Design page has nothing to say.
        var before = Batch21WebsiteTests.Website(db, agentId);
        Assert.IsType<ViewResult>(await before.Index());
        var card = Assert.IsType<WebsiteDesignCardViewModel>(before.ViewData["DesignCard"]);
        Assert.False(card.Withdrawn);
        Assert.NotEqual("null", card.PictureJson);
        db.ChangeTracker.Clear();
        var offered = Assert.IsType<WebsiteDesignViewModel>(Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).Design("current")).Model);
        Assert.False(offered.DesignWithdrawn);

        // iPro withdraws the design the website has.
        db.ChangeTracker.Clear();
        var templateId = (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId)).TemplateId;
        var own = await db.WebsiteTemplates.SingleAsync(t => t.Id == templateId);
        own.IsActive = false;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var after = Batch21WebsiteTests.Website(db, agentId);
        Assert.IsType<ViewResult>(await after.Index());
        var withdrawn = Assert.IsType<WebsiteDesignCardViewModel>(after.ViewData["DesignCard"]);
        Assert.True(withdrawn.Withdrawn);
        Assert.Equal("Modern", withdrawn.Name);          // the design's name is still said
        Assert.Equal("null", withdrawn.PictureJson);     // there is no drawing of it
        Assert.Equal(1, withdrawn.Count);                // the designs that are offered

        db.ChangeTracker.Clear();
        var page = Assert.IsType<WebsiteDesignViewModel>(Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).Design("current")).Model);
        Assert.True(page.DesignWithdrawn);
        using (var current = JsonDocument.Parse(page.CurrentJson))
            Assert.Equal(string.Empty, current.RootElement.GetProperty("template").GetString());
        // Nothing of the website moved.
        db.ChangeTracker.Clear();
        Assert.Equal(templateId, (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId)).TemplateId);

        var view = Read("src", "IPRO.Web", "Views", "Website", "Design.cshtml");
        Assert.Contains("@if (Model.DesignWithdrawn)", view);
        Assert.Contains("The design your website has is no longer offered. Your website keeps it as it is. To change colours or fonts, choose one of these designs.", view);
        // The notice is the first thing in the gallery, above the designs.
        var gallery = view.IndexOf("id=\"designGallery\"", StringComparison.Ordinal);
        var notice = view.IndexOf("@if (Model.DesignWithdrawn)", StringComparison.Ordinal);
        var grid = view.IndexOf("id=\"designGrid\"", StringComparison.Ordinal);
        Assert.True(gallery > 0 && notice > gallery && grid > notice);

        var cardView = Read("src", "IPRO.Web", "Views", "Website", "_DesignCard.cshtml");
        Assert.Contains("This design is no longer offered. Your website keeps it as it is. To change colours or fonts, choose another design.", cardView);
        // No empty picture and no Colours and fonts button for a design that is not offered.
        Assert.Contains("@if (!Model.Withdrawn)\n      {\n        <div class=\"design-now__picture\" data-design-picture=\"@Model.PictureJson\" aria-hidden=\"true\"></div>\n      }", cardView);
        Assert.Contains("@if (!Model.Withdrawn)\n          {\n            <a href=\"@Url.Action(\"Design\", \"Website\", new { design = \"current\" })\"", cardView);
    }

    // ---------------------------------------------------------------- D3 and D7: the banner styles of the Modern layout

    [Fact]
    public void D3_The_bright_and_light_banner_styles_leave_a_full_picture_banner_as_it_was()
    {
        var modern = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_ModernManagedPage.cshtml");
        var rules = modern.Split('\n').Select(l => l.TrimStart())
            .Where(l => l.StartsWith("body.hero-style-bright ", StringComparison.Ordinal) || l.StartsWith("body.hero-style-light ", StringComparison.Ordinal)).ToList();
        Assert.Equal(13, rules.Count);
        Assert.All(rules, rule => Assert.Contains(".modern-page .mp-hero:not(.layout-full-image)", rule));
        Assert.Contains("body.hero-style-light .modern-page .mp-hero:not(.layout-full-image) h1 { color:#0c1933; }", modern);
        Assert.Contains("body.hero-style-bright .modern-page .mp-hero:not(.layout-full-image) h1,\n  body.hero-style-bright .modern-page .mp-hero:not(.layout-full-image) .mp-lead { color:var(--site-theme-on); }", modern);
        // The full-picture banner's own rules, and the dark banner with white words it falls back to, are as they were.
        Assert.Contains(".modern-page .mp-hero.layout-full-image .mp-hero-media { position:absolute; inset:0; z-index:-1; min-height:0; border:0; border-radius:0; opacity:var(--hero-image-opacity,.5); }", modern);
        Assert.Contains(".modern-page .mp-hero { min-height:630px; display:flex; align-items:center; color:#fff; border:0; background:linear-gradient(115deg,#07142f 0%,#07142f 48%,var(--site-theme-band) 100%); }", modern);
        Assert.Contains(".modern-page .mp-hero h1 { color:#fff;", modern);
    }

    [Fact]
    public void D7_The_bright_banners_small_label_is_fully_opaque_and_its_white_button_has_an_outline()
    {
        var modern = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_ModernManagedPage.cshtml");
        Assert.Contains("body.hero-style-bright .modern-page .mp-hero:not(.layout-full-image) .mp-kicker { color:var(--site-theme-on) !important; opacity:1; }", modern);
        Assert.DoesNotContain(".mp-kicker { color:var(--site-theme-on) !important; opacity:.85; }", modern);
        Assert.Contains("body.hero-style-bright .modern-page .mp-hero:not(.layout-full-image) .mp-button { background:#fff; color:#0c1933; border:1px solid var(--site-theme-on); border-color:color-mix(in srgb, var(--site-theme-on) 55%, transparent); }", modern);
        // The other banner styles' buttons have no outline of their own.
        Assert.Contains(".modern-page .mp-hero .mp-button { background:#fff; color:#07142f; }", modern);
        Assert.Contains("body.hero-style-light .modern-page .mp-hero:not(.layout-full-image) .mp-button { background:var(--site-theme); color:var(--site-theme-on); }", modern);
    }

    // ---------------------------------------------------------------- D4: what the live view draws

    [Fact]
    public async Task D4_The_live_view_reads_the_pages_sections_from_the_account_and_says_when_no_page_is_published()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        var (otherAgent, _) = await Batch21WebsiteTests.AdviserAsync(db);

        // No page at all: the view is a sample page, and both the page and the view's own banner say so.
        var none = Assert.IsType<WebsiteDesignViewModel>(Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).Design()).Model);
        Assert.True(none.NoPublishedPages);
        db.ChangeTracker.Clear();
        var sample = Batch21WebsiteTests.Website(db, agentId);
        var sampleView = Assert.IsType<ViewResult>(await sample.DesignPreview(none.CurrentJson));
        Assert.Empty(Assert.IsType<PublicWebsiteViewModel>(sampleView.Model).Pages);
        Assert.Equal(WebsiteController.NoPublishedPagesBanner, sample.ViewData["PreviewBanner"] as string);

        // A page that is not published is not drawn either (the case the review found: pages, none published).
        db.ChangeTracker.Clear();
        var reviews = new WebsiteContentBlock { BlockType = WebsiteBlockTypes.TestimonialForm, Heading = "What clients say", SortOrder = 1 };
        var home = new WebsitePage
        {
            AgentWebsiteId = websiteId, Title = "Home", Slug = "home", NavigationLabel = "Home", IsHomePage = true, IsPublished = false, SortOrder = 0,
            Blocks = { new WebsiteContentBlock { BlockType = WebsiteBlockTypes.Hero, Heading = "Good work starts with a conversation.", SortOrder = 0 }, reviews }
        };
        db.WebsitePages.Add(home);
        db.TestimonialSubmissions.Add(new TestimonialSubmission { AgentUserId = agentId, FirstName = "Dana", Body = "Careful and on time.", Status = TestimonialStatus.Approved, ReviewedAt = DateTime.UtcNow });
        db.TestimonialSubmissions.Add(new TestimonialSubmission { AgentUserId = agentId, FirstName = "Lee", Body = "Not looked at yet.", Status = TestimonialStatus.Pending });
        db.TestimonialSubmissions.Add(new TestimonialSubmission { AgentUserId = otherAgent, FirstName = "Sam", Body = "Another firm's client.", Status = TestimonialStatus.Approved, ReviewedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.True(Assert.IsType<WebsiteDesignViewModel>(Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).Design()).Model).NoPublishedPages);

        // Published: the view is the adviser's own page, with the section that is read from the account filled in
        // (it was left empty), from this account only.
        db.ChangeTracker.Clear();
        var stored = await db.WebsitePages.SingleAsync(p => p.Id == home.Id);
        stored.IsPublished = true;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var page = Assert.IsType<WebsiteDesignViewModel>(Assert.IsType<ViewResult>(await Batch21WebsiteTests.Website(db, agentId).Design()).Model);
        Assert.False(page.NoPublishedPages);
        db.ChangeTracker.Clear();
        var look = Batch21WebsiteTests.Website(db, agentId);
        var shown = Assert.IsType<PublicWebsiteViewModel>(Assert.IsType<ViewResult>(await look.DesignPreview(page.CurrentJson)).Model);
        Assert.Equal(home.Id, shown.CurrentPage!.Id);
        Assert.Equal("Your own pages in this design. Nothing on your website has changed.", look.ViewData["PreviewBanner"] as string);
        Assert.Equal("Dana", Assert.Single(shown.ApprovedTestimonials).FirstName);

        var builder = Read("src", "IPRO.Web", "Infrastructure", "TemplatePreviewBuilder.cs");
        foreach (var filled in new[]
                 {
                     "model.PollResultsByBlockId = await PollResultsBuilder.BuildAsync(db, agentUserId, page, isOwnerPreview: true);",
                     "model.PollVoteByBlockId = await PollVoteBuilder.BuildAsync(db, agentUserId, page, new HashSet<int>(), isOwnerPreview: true);",
                     "model.FormsByBlockId = await PublicFormBuilder.BuildAsync(db, agentUserId, page);",
                     "model.DidYouKnowByBlockId = await DidYouKnowBuilder.BuildAsync(db, agentUserId, page);",
                     "model.ArticleContentByBlockId = await ArticleContentBuilder.BuildAsync(db, agentUserId, page);",
                     "model.BlogByBlockId = await BlogBuilder.BuildAsync(db, agentUserId, page, 0);",
                     "model.Booking = await BookingBlockBuilder.BuildAsync(db, entitlements, agentUserId, page);",
                     "model.PictureDescriptions = await PictureDescriptions.ForPageAsync(db, model.Website.Id, page);"
                 })
            Assert.Contains(filled, builder);
        // Filled once the page to show is known (the view's menu can ask for another page).
        var controller = Read("src", "IPRO.Web", "Controllers", "WebsiteController.cs");
        var chosen = controller.IndexOf("if (page > 0) model.CurrentPage = model.Pages.FirstOrDefault(p => p.Id == page) ?? model.CurrentPage;", StringComparison.Ordinal);
        var fill = controller.IndexOf("await TemplatePreviewBuilder.FillSectionsAsync(_db, _entitlements, AgentId, model);", StringComparison.Ordinal);
        Assert.True(chosen > 0 && fill > chosen);

        var view = Read("src", "IPRO.Web", "Views", "Website", "Design.cshtml");
        Assert.Contains("data-no-pages=\"@(Model.NoPublishedPages ? \"1\" : \"0\")\"", view);
        Assert.Contains("Your website has no published pages yet, so the view below is a sample page in this design, not your own pages.", view);
        Assert.Contains("@if (Model.Setup && !Model.NoPublishedPages)", view);
        var script = Read("src", "IPRO.Web", "wwwroot", "js", "design-page.js");
        Assert.Contains("else if (root.dataset.noPages === \"1\") say(\"Your website has no published pages yet. This is a sample page in this design. Nothing has changed yet.\", false);", script);
    }

    // ---------------------------------------------------------------- D5: the live view and its links

    [Fact]
    public void D5_The_live_view_stays_on_the_page_it_was_moved_to_and_its_other_links_do_no_harm()
    {
        var script = Read("src", "IPRO.Web", "wwwroot", "js", "design-page.js");
        Assert.Contains("return root.dataset.preview + \"?choice=\" + encodeURIComponent(JSON.stringify(choice)) + draftPart + (shownPage > 0 ? \"&page=\" + shownPage : \"\");", script);
        Assert.Contains("const at = new URL(frame.contentWindow.location.href);", script);
        Assert.Contains("if (!mark && at.pathname.toLowerCase() === previewPath) shownPage = Math.max(0, parseInt(at.searchParams.get(\"page\") || \"0\", 10) || 0);", script);
        // Another design starts at Home again.
        Assert.Contains("choice = start || startOf(item);\n    shownPage = 0;", script);

        var links = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_PreviewLinks.cshtml");
        // The script is there in every preview, also one whose site has no page with an address.
        Assert.Contains("@if (previewed != null && (inDesign || inPage))\n{\n  <script nonce=\"@Context.GetCspNonce()\">", links);
        Assert.DoesNotContain("@if (links.Count > 0)", links);
        // Another website: a new tab that knows nothing of this one.
        Assert.Contains("if (/^(https?:)?\\/\\//i.test(href)) {\n          if (!newTab) { a.setAttribute(\"target\", \"_blank\"); a.setAttribute(\"rel\", \"noopener\"); }\n          return;\n        }", links);
        // A link from the site's root that is not one of its pages goes nowhere.
        Assert.Contains("if (!id) {", links);
        Assert.Contains("if (inDesign && !newTab) e.preventDefault();\n          return;\n        }", links);
        // Email, phone and #anchor links are not touched, and the site's own pages open as before.
        Assert.Contains("if (href.charAt(0) !== \"/\") return;", links);
        Assert.Contains("here.searchParams.set(\"page\", id);", links);
        Assert.Contains("window.location.pathname.replace(/\\/[^\\/]*$/, \"/\" + id)", links);
    }

    // ---------------------------------------------------------------- D6: the side column

    [Fact]
    public void D6_The_side_column_keeps_its_shape_whatever_the_headers_settings()
    {
        var styles = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_ManagedPageStyles.cshtml");
        var rail = styles.IndexOf("@@media (min-width: 901px) {", StringComparison.Ordinal);
        var phone = styles.IndexOf("@@media (max-width: 800px) {", StringComparison.Ordinal);
        Assert.True(rail > 0 && phone > rail);
        foreach (var rule in new[]
                 {
                     // (a) transparent and sticky: the rule above it has three classes, so this one has four.
                     ".header-sidebar .public-site-header.style-transparent.is-sticky { position: fixed; }",
                     // (c) a centred logo: one column, the logo where it was.
                     ".header-sidebar .public-site-header.logo-center .public-site-header__inner { display: flex; }",
                     ".header-sidebar .public-site-header.logo-center .public-site-brand { margin: 0 0 24px; }",
                     ".header-sidebar .public-site-header.logo-center .public-site-nav { justify-content: flex-start; }",
                     // (b) phone, email and button: one under the other, wrapping inside the column.
                     ".header-sidebar .public-site-header .public-site-actions { flex-direction: column; align-items: flex-start; min-width: 0; white-space: normal; }",
                     ".header-sidebar .public-site-header .public-site-action, .header-sidebar .public-site-header .public-site-cta { max-width: 100%; overflow-wrap: anywhere; }"
                 })
        {
            var at = styles.IndexOf(rule, StringComparison.Ordinal);
            Assert.True(at > rail && at < phone, "not inside the side column's own media query: " + rule);
            Assert.Equal(1, Count(styles, rule));
        }
        // Nothing outside the side column changed.
        Assert.Contains("  .public-site-header.style-transparent.is-sticky { position: sticky; }\n", styles);
        Assert.Contains("  .public-site-header.logo-center .public-site-header__inner { display: grid; grid-template-columns: 1fr auto 1fr; }\n", styles);
        Assert.Contains("  .public-site-actions { display: flex; align-items: center; gap: 10px; white-space: nowrap; }\n", styles);
        Assert.Contains("    .header-sidebar .public-site-header { position: fixed; inset: 0 auto 0 0; width: 240px; overflow-y: auto; border-right: 1px solid #dce4ef; border-bottom: 0; }\n", styles);
    }

    // ---------------------------------------------------------------- D8: a design withdrawn while the page is open

    [Fact]
    public async Task D8_A_design_withdrawn_while_the_Design_page_is_open_is_said_in_the_portals_own_words()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        db.AddRange(
            new WebsiteTemplate { TemplateKey = "on-call", Name = "On Call", BusinessType = "All", LayoutJson = OnCallLayout, IsActive = true },
            new WebsiteTemplate { TemplateKey = "retired-one", Name = "Retired", BusinessType = "All", LayoutJson = OnCallLayout, IsActive = false });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var was = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId);
        var catalog = await SiteDesigns.CatalogAsync(db, null);
        var gone = ChoiceJson(SiteDesigns.OwnChoice(catalog.Find("on-call")!) with { Template = "retired-one" });
        Assert.Equal("This design is no longer offered. Choose another design.", WebsiteController.DesignNotOffered);

        // The live view: a bad request whose one sentence carries the mark the Design page's script reads.
        db.ChangeTracker.Clear();
        var answer = Assert.IsType<ContentResult>(await Batch21WebsiteTests.Website(db, agentId).DesignPreview(gone));
        Assert.Equal(400, answer.StatusCode);
        Assert.StartsWith("text/html", answer.ContentType);
        Assert.Contains("<p id=\"designPreviewProblem\">This design is no longer offered. Choose another design.</p>", answer.Content);
        Assert.DoesNotContain("builder", answer.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("designPreviewProblem", WebsiteController.PreviewProblemMark);

        // Another refusal keeps its own sentence, held as text.
        db.ChangeTracker.Clear();
        var other = Assert.IsType<ContentResult>(await Batch21WebsiteTests.Website(db, agentId).DesignPreview(ChoiceJson(SiteDesigns.OwnChoice(catalog.Find("on-call")!) with { Accent = "<b>green" })));
        Assert.Equal(400, other.StatusCode);
        Assert.Contains("id=\"designPreviewProblem\"", other.Content);
        Assert.DoesNotContain("no longer offered", other.Content);
        Assert.DoesNotContain("<b>", other.Content);

        // Use this design: back to the Design page with the same sentence, and nothing stored.
        db.ChangeTracker.Clear();
        var refused = Batch21WebsiteTests.Website(db, agentId);
        Assert.Equal("Design", Assert.IsType<RedirectToActionResult>(await refused.DesignApply(gone)).ActionName);
        Assert.Equal(WebsiteController.DesignNotOffered, refused.TempData["Error"] as string);
        db.ChangeTracker.Clear();
        Assert.Equal(was.TemplateId, (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId)).TemplateId);

        var script = Read("src", "IPRO.Web", "wwwroot", "js", "design-page.js");
        Assert.Contains("const mark = inside ? inside.getElementById(\"designPreviewProblem\") : null;", script);
        Assert.Contains("if (problem) say(problem, true);", script);
        Assert.Contains("else say(\"This is your own website in this design. Nothing has changed yet.\", false);", script);
        Assert.Contains("status.className = problem ? \"small text-danger fw-semibold\" : \"small text-muted\";", script);
        // The old line said it whatever the frame held.
        Assert.DoesNotContain("if (frame.src !== \"about:blank\") status.textContent = \"This is your own website in this design. Nothing has changed yet.\";", script);
    }

    // ---------------------------------------------------------------- D9: the headings' font

    [Fact]
    public void D9_Headings_follow_a_designs_own_font_except_on_the_three_designs_iPro_began_with()
    {
        const string Sans = "Arial, Helvetica, sans-serif";
        // The three first designs keep the layout's own heading font, whatever their own font is.
        Assert.Equal(new[] { "modern-professional", "classic-sidebar", "editorial-visual" }, WebsiteTemplateDesign.OriginalDesignKeys);
        foreach (var key in WebsiteTemplateDesign.OriginalDesignKeys)
            Assert.Equal("Georgia, serif", WebsiteTemplateDesign.HeadingFallbackFont(key, Sans, "Georgia, serif"));
        Assert.Equal("Georgia, serif", WebsiteTemplateDesign.HeadingFallbackFont(" Classic-Sidebar ", Sans, "Georgia, serif"));
        // So does a design read from no template.
        Assert.Equal("Georgia, serif", WebsiteTemplateDesign.HeadingFallbackFont(null, Sans, "Georgia, serif"));
        Assert.Equal("Georgia, serif", WebsiteTemplateDesign.HeadingFallbackFont("", Sans, "Georgia, serif"));
        // Every other design: its own font, the newer ones and any made later.
        Assert.Equal(Sans, WebsiteTemplateDesign.HeadingFallbackFont("on-call", Sans, "Georgia, serif"));
        // The second read of the batch: only the designs on the list (the eighteen shipped with 808). A design made in
        // SuperAdmin, earlier or later, keeps the layout's own heading font, as every such design always has.
        Assert.Equal("Georgia, serif", WebsiteTemplateDesign.HeadingFallbackFont("made-next-year", Sans, "Georgia, serif"));
        Assert.Equal("Georgia, 'Times New Roman', serif", WebsiteTemplateDesign.HeadingFallbackFont("private-brief", "Georgia, 'Times New Roman', serif", "Georgia, serif"));
        // Nothing but a font list is ever written into the page.
        Assert.Equal(CssFontList.Fallback, WebsiteTemplateDesign.HeadingFallbackFont("on-call", "x; } body { display:none", "Georgia, serif"));
        Assert.Equal(CssFontList.Fallback, WebsiteTemplateDesign.HeadingFallbackFont("on-call", "</style><script>", "Georgia, serif"));

        // FromTemplate carries the design's key, and it is not part of the design's own data.
        var onCall = WebsiteTemplateDesign.FromTemplate(new WebsiteTemplate { TemplateKey = "on-call", Name = "On Call", LayoutJson = OnCallLayout });
        Assert.Equal("on-call", onCall.TemplateKey);
        Assert.Equal("classic-sidebar", onCall.Renderer);
        Assert.Equal(Sans, onCall.HeadingFallback("Georgia, serif"));
        Assert.DoesNotContain("templateKey", onCall.ToLayoutJson(), StringComparison.OrdinalIgnoreCase);
        var classic = WebsiteTemplateDesign.FromTemplate(new WebsiteTemplate { TemplateKey = "classic-sidebar", Name = "Classic Sidebar", LayoutJson = OnCallLayout });
        Assert.Equal("classic-sidebar", classic.TemplateKey);
        Assert.Equal("Georgia, serif", classic.HeadingFallback("Georgia, serif"));
        Assert.Equal(string.Empty, WebsiteTemplateDesign.FromTemplate(null).TemplateKey);
        Assert.Equal("Georgia, serif", WebsiteTemplateDesign.FromTemplate(null).HeadingFallback("Georgia, serif"));
        // A site's own font still reaches the headings the way it did (--site-heading-font), before any fallback.
        Assert.Equal("--heading-scale: 1; --site-heading-font: 'Open Sans', Arial, Helvetica, sans-serif;",
            WebsiteTemplateDesign.HeadingVars(22, "'Open Sans', Arial, Helvetica, sans-serif"));

        // The two layouts that had Georgia written into their headings ask the design. The live site and the Design
        // page's live view draw through the same two files (the view is PublicWebsite/Index with the design applied).
        foreach (var layout in new[] { "_ClassicManagedPage.cshtml", "_EditorialManagedPage.cshtml" })
        {
            var view = Read("src", "IPRO.Web", "Views", "PublicWebsite", layout);
            Assert.Contains("var headingFallback = IPRO.Entities.WebsiteTemplateDesign.FromTemplate(Model.Website.Template).HeadingFallback(\"Georgia, serif\");", view);
            Assert.Contains("font-family:var(--site-heading-font, @(Html.Raw(headingFallback)));", view);
            Assert.DoesNotContain("var(--site-heading-font, Georgia, serif)", view);
        }
        Assert.Contains("return View(\"~/Views/PublicWebsite/Index.cshtml\", model);", Read("src", "IPRO.Web", "Controllers", "WebsiteController.cs"));
    }

    [Fact]
    public async Task D9_The_sans_serif_designs_iPro_ships_draw_sans_serif_headings()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        var all = await db.WebsiteTemplates.AsNoTracking().ToListAsync();
        Assert.Equal(21, all.Count);

        foreach (var template in all)
        {
            var design = WebsiteTemplateDesign.FromTemplate(template);
            var headings = design.HeadingFallback("Georgia, serif");
            if (WebsiteTemplateDesign.OriginalDesignKeys.Contains(template.TemplateKey))
                Assert.Equal("Georgia, serif", headings);                          // exactly as it has always been
            else
                Assert.Equal(CssFontList.Safe(design.FontFamily), headings);       // the font the rest of the page draws with
        }
        // The three the review named: sans-serif designs on the two layouts that used to draw Georgia headings.
        foreach (var key in new[] { "clear-sky", "on-call", "local-counsel" })
        {
            var design = WebsiteTemplateDesign.FromTemplate(all.Single(t => t.TemplateKey == key));
            Assert.Contains(design.Renderer, new[] { "classic-sidebar", "editorial-visual" });
            var headings = design.HeadingFallback("Georgia, serif");
            Assert.EndsWith("sans-serif", headings);
            Assert.DoesNotContain("Georgia", headings);
        }
    }

    // ---------------------------------------------------------------- D10: the banner heading's size

    [Fact]
    public void D10_The_banner_heading_follows_Heading_size_within_limits_and_the_section_headings_follow_it_all_the_way()
    {
        Assert.Equal(0.85, WebsiteTemplateDesign.BannerScaleMin);
        Assert.Equal(1.35, WebsiteTemplateDesign.BannerScaleMax);
        Assert.Equal(1.0, WebsiteTemplateDesign.BannerScale(22));
        Assert.Equal(1.0, WebsiteTemplateDesign.BannerScale(0));                   // no size stored: the design's usual
        Assert.Equal(26 / 22.0, WebsiteTemplateDesign.BannerScale(26), 6);
        Assert.Equal(19 / 22.0, WebsiteTemplateDesign.BannerScale(19), 6);         // 0.864: inside the limits, so as it was
        Assert.Equal(1.35, WebsiteTemplateDesign.BannerScale(30));                 // 1.364 before
        Assert.Equal(1.35, WebsiteTemplateDesign.BannerScale(40));                 // 1.5 before: 96 pixels on Modern
        Assert.Equal(0.85, WebsiteTemplateDesign.BannerScale(18));                 // 0.818 before
        Assert.Equal(0.85, WebsiteTemplateDesign.BannerScale(14));                 // 0.7 before
        for (var size = 14; size <= 40; size++)
            Assert.InRange(WebsiteTemplateDesign.BannerScale(size), 0.85, 1.35);
        Assert.Equal("--heading-scale: 1.35;", WebsiteTemplateDesign.HeadingVars(40, null));
        Assert.Equal("--heading-scale: 0.85;", WebsiteTemplateDesign.HeadingVars(14, null));
        Assert.Equal("--heading-scale: 1;", WebsiteTemplateDesign.HeadingVars(22, null));

        // The scale is the banner heading's alone, in each layout; the largest on Modern is now 64 x 1.35 = 86 pixels.
        var modern = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_ModernManagedPage.cshtml");
        var classic = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_ClassicManagedPage.cshtml");
        var editorial = Read("src", "IPRO.Web", "Views", "PublicWebsite", "_EditorialManagedPage.cshtml");
        Assert.Contains(".modern-page .mp-hero h1 { color:#fff; font-size:calc(64px * var(--heading-scale, 1));", modern);
        Assert.Contains(".classic-managed .cp-hero h1 { font-size:calc(52px * var(--heading-scale, 1));", classic);
        Assert.Contains(".editorial-page .ep-hero h1 { font-size:calc(76px * var(--heading-scale, 1));", editorial);
        foreach (var layout in new[] { modern, classic, editorial })
            Assert.Equal(1, Count(layout, "var(--heading-scale"));
        // The section headings take the stored size itself, as they did.
        Assert.Contains(".modern-page h2.display-6 { font-size:var(--heading-font-size, 22px); }", modern);
        Assert.Contains(".classic-managed h2.fw-bold { font-size:var(--heading-font-size, 22px); }", classic);
        Assert.Contains(".editorial-page .ep-heading h2 { font-size:var(--heading-font-size, 22px);", editorial);
        foreach (var shell in new[] { "_ModernProfessional", "_ClassicSidebar", "_EditorialVisual" })
            Assert.Contains("--heading-font-size: @(design.HeadingFontSize)px;", Read("src", "IPRO.Web", "Views", "PublicWebsite", shell + ".cshtml"));
    }

    // ---------------------------------------------------------------- My Website: the way into the set-up

    private static async Task SetupStandsAtAsync(IPRODbContext db, int agentId, string setup)
    {
        db.ChangeTracker.Clear();
        var draft = await db.FirstPagesDrafts.FirstOrDefaultAsync(d => d.AgentUserId == agentId);
        if (draft == null) db.FirstPagesDrafts.Add(draft = new FirstPagesDraft { AgentUserId = agentId });
        draft.Status = FirstPagesStatus.Ready;
        draft.Set(new FirstPagesAnswers { Profession = "Plumber", Setup = setup });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task<(int[]? Finish, int Resume)> MyWebsiteAsync(IPRODbContext db, int agentId)
    {
        db.ChangeTracker.Clear();
        var controller = Batch21WebsiteTests.Website(db, agentId);
        Assert.IsType<ViewResult>(await controller.Index());
        return (controller.ViewData["SetupFinish"] as int[], Assert.IsType<int>(controller.ViewData["SetupResume"]));
    }

    [Fact]
    public async Task My_Website_leads_into_the_set_up_or_to_its_finish_list()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);

        // A new account that has not begun: the set-up is offered.
        var fresh = await MyWebsiteAsync(db, agentId);
        Assert.Null(fresh.Finish);
        Assert.Equal(await SetupController.ResumeStepAsync(db, agentId, DateTime.UtcNow), fresh.Resume);
        Assert.Equal(1, fresh.Resume);

        // Left midway: carried on at the look, or at the pages.
        await SetupStandsAtAsync(db, agentId, SetupSteps.Look);
        var look = await MyWebsiteAsync(db, agentId);
        Assert.Null(look.Finish);
        Assert.Equal(2, look.Resume);
        await SetupStandsAtAsync(db, agentId, SetupSteps.Pages);
        Assert.Equal(3, (await MyWebsiteAsync(db, agentId)).Resume);

        // Finished, with a logo still to add: the finish list, counted from the website as the set-up counts it.
        await SetupStandsAtAsync(db, agentId, SetupSteps.Done);
        var done = await MyWebsiteAsync(db, agentId);
        var todos = await SetupController.TodosAsync(db, agentId);
        Assert.NotNull(done.Finish);
        Assert.Equal(new[] { todos.Count(t => t.Done), todos.Count }, done.Finish);
        Assert.True(done.Finish![0] < done.Finish[1]);                              // the site has no logo yet
        Assert.Equal(0, done.Resume);

        // Hidden on the Dashboard: the list is still reached from My Website.
        await SetupStandsAtAsync(db, agentId, SetupSteps.Closed);
        Assert.NotNull((await MyWebsiteAsync(db, agentId)).Finish);

        // "Not now" (no step kept): the set-up is offered again here, quietly; there is no finish list.
        await SetupStandsAtAsync(db, agentId, string.Empty);
        var later = await MyWebsiteAsync(db, agentId);
        Assert.Null(later.Finish);
        Assert.Equal(0, later.Resume);

        // Looking stored nothing.
        db.ChangeTracker.Clear();
        Assert.Equal(string.Empty, (await db.FirstPagesDrafts.AsNoTracking().SingleAsync(d => d.AgentUserId == agentId)).Answers().Setup);
        Assert.True(await db.AgentWebsites.AsNoTracking().AnyAsync(w => w.Id == websiteId));

        var index = Read("src", "IPRO.Web", "Views", "Website", "Index.cshtml");
        var card = index.IndexOf("<partial name=\"_DesignCard\"", StringComparison.Ordinal);
        var links = index.IndexOf("var setupFinish = ViewBag.SetupFinish as int[];", StringComparison.Ordinal);
        var builderCard = index.IndexOf("<partial name=\"_BuilderBetaCard\"", StringComparison.Ordinal);
        Assert.True(card > 0 && links > card && builderCard > links);               // directly under the design card
        Assert.Contains("if (setupFinish[0] < setupFinish[1])", index);             // nothing when all of it is done
        Assert.Contains("<a href=\"/portal/Setup/Done\"><i class=\"fas fa-list-check me-1\" aria-hidden=\"true\"></i>Your website's finish list (@setupFinish[0] of @setupFinish[1] done)</a>", index);
        Assert.Contains("<a href=\"/portal/Setup\"><i class=\"fas fa-wand-magic-sparkles me-1\" aria-hidden=\"true\"></i>@(setupResume == 2 || setupResume == 3 ? \"Continue setting up my website\" : \"Set up my website step by step\")</a>", index);
        // An account that keeps its own website is shown another page, before any of this is read.
        var controllerSource = Read("src", "IPRO.Web", "Controllers", "WebsiteController.cs");
        var ownSite = controllerSource.IndexOf("return View(\"OwnWebsite\", page);", StringComparison.Ordinal);
        var resume = controllerSource.IndexOf("ViewBag.SetupResume = await SetupController.ResumeStepAsync(_db, AgentId, DateTime.UtcNow);", StringComparison.Ordinal);
        Assert.True(ownSite > 0 && resume > ownSite);
    }
}
