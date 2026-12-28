using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: batch 21, group C (website leads, public websites, website management).
//   W07-16  a longer address under a page is "not found", not that page again
//   W07-19  the unused _ManagedPage view is gone
//   W08-10  Editorial Serif is shown (and saved again) as Editorial Serif, not Times New Roman
//   W08-11  over-long page, menu and section text is shortened to fit, not an error page
//   W08-14  the pop-up's own picture is among the choices even past the newest 60
//   W08-15  "Open full preview" keeps /portal and the adviser's own colours after a design is picked
//   W08-20  a domain still being set up does not take the place of one that works
//   W08-22  "saved to this block" only for the save's own 204
//   D34     (W07-29, decision 34) "Copy phone and name to this client" on a website lead
public class Batch21WebsiteTests
{
    private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";

    // ---------------------------------------------------------------- W07-16

    [Fact]
    public async Task A_longer_address_under_a_page_is_not_found_and_the_page_itself_still_shows()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedPublicSiteAsync(db);
        var platform = new Platform();

        var page = Public(db, platform, site.Host);
        var shown = Assert.IsType<PublicWebsiteViewModel>(Assert.IsType<ViewResult>(await page.Page("about")).Model);
        Assert.Equal("about", shown.CurrentPage?.Slug);
        Assert.NotEqual(StatusCodes.Status404NotFound, page.Response.StatusCode);

        var slash = Public(db, platform, site.Host);
        Assert.Equal("about", Assert.IsType<PublicWebsiteViewModel>(Assert.IsType<ViewResult>(await slash.Page("about/")).Model).CurrentPage?.Slug);

        foreach (var junk in new[] { "about/team", "about/x/y" })
        {
            var deeper = Public(db, platform, site.Host);
            var model = Assert.IsType<PublicWebsiteViewModel>(Assert.IsType<ViewResult>(await deeper.Page(junk)).Model);
            Assert.True(model.PageNotFound, junk);                                   // before: the About page again
            Assert.Null(model.CurrentPage);
            Assert.Equal(StatusCodes.Status404NotFound, deeper.Response.StatusCode);
        }
    }

    // ---------------------------------------------------------------- W07-19

    [Fact]
    public void The_unused_managed_page_view_is_gone()
    {
        Assert.False(File.Exists(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Views", "PublicWebsite", "_ManagedPage.cshtml")));
        // The three designs draw their pages with their own views.
        foreach (var design in new[] { "_ModernManagedPage", "_ClassicManagedPage", "_EditorialManagedPage" })
            Assert.True(File.Exists(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Views", "PublicWebsite", design + ".cshtml")), design);
    }

    // ---------------------------------------------------------------- W08-10

    [Fact]
    public void Each_saved_font_marks_one_choice_and_Editorial_Serif_stays_Editorial_Serif()
    {
        Assert.Equal(WebsiteFontChoices.EditorialSerif, WebsiteFontChoices.Selected("Georgia, 'Times New Roman', serif"));   // before: Times New Roman
        Assert.Equal(WebsiteFontChoices.TimesNewRoman, WebsiteFontChoices.Selected("'Times New Roman', Times, serif"));
        Assert.Equal(WebsiteFontChoices.ModernUi, WebsiteFontChoices.Selected("'Segoe UI', Arial, Helvetica, sans-serif"));
        Assert.Equal(WebsiteFontChoices.CleanSans, WebsiteFontChoices.Selected("Arial, Helvetica, sans-serif"));
        Assert.Equal(WebsiteFontChoices.EditorialSerif, WebsiteFontChoices.Selected(" Georgia "));   // a value saved some other way
        Assert.Equal(string.Empty, WebsiteFontChoices.Selected(""));
        Assert.Equal(string.Empty, WebsiteFontChoices.Selected(null));

        // 808 (decision 83): the font is chosen on the Design page, from the one list of fonts; My Website has no font
        // list of its own any more, and its form keeps the look as it is.
        var view = Read(@"src\IPRO.Web\Views\Website\Index.cshtml");
        Assert.DoesNotContain("fontFamilyOverride", view);
        Assert.DoesNotContain("name=\"FontFamilyOverride\"", view);
        Assert.Contains("<input type=\"hidden\" name=\"keepLook\" value=\"true\" />", view);
        // A font iPro serves marks itself too, by its whole list.
        Assert.Equal("'Open Sans', Arial, Helvetica, sans-serif", WebsiteFontChoices.Selected("'Open Sans', Arial, Helvetica, sans-serif"));
        foreach (var font in new[] { WebsiteFontChoices.CleanSans, WebsiteFontChoices.EditorialSerif, WebsiteFontChoices.ModernUi, WebsiteFontChoices.TimesNewRoman })
            Assert.Contains(IPRO.Business.SiteImport.SiteDesigns.Fonts, f => f.List == font);
    }

    // ---------------------------------------------------------------- W08-11

    [Fact]
    public async Task An_over_long_page_title_and_menu_label_are_shortened_to_fit_not_an_error_page()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await StrictAsync(db);
        var (agentId, _) = await AdviserAsync(db);
        var longTitle = new string('T', 150);   // fits the title (160), not the menu label (100) it is copied into

        var save = Pages(db, agentId);
        var created = Assert.IsType<RedirectToActionResult>(await save.SavePage(0, longTitle, "", "", new string('m', 200), new string('d', 400),
            null, true, true, false));
        var pageId = Convert.ToInt32(created.RouteValues!["id"], CultureInfo.InvariantCulture);
        db.ChangeTracker.Clear();
        var page = await db.WebsitePages.AsNoTracking().SingleAsync(p => p.Id == pageId);
        Assert.Equal(longTitle, page.Title);
        Assert.Equal(new string('T', 100), page.NavigationLabel);
        Assert.Equal(WebsiteTextLimits.PageAddress, page.Slug.Length);
        Assert.Equal(180, page.MetaTitle.Length);
        Assert.Equal(320, page.MetaDescription.Length);
        Assert.Contains("Shortened to fit:", save.TempData["Warning"] as string);
        Assert.Contains("the navigation label (100 characters)", save.TempData["Warning"] as string);

        // The menu's own label box, and a copy of the page (" Copy" past the title's 160 and the label's 100).
        var menu = Pages(db, agentId);
        await menu.SaveNavigationItem(pageId, new string('L', 130), null, true);
        db.ChangeTracker.Clear();
        Assert.Equal(new string('L', 100), (await db.WebsitePages.AsNoTracking().SingleAsync(p => p.Id == pageId)).NavigationLabel);
        Assert.Contains("shortened to 100 characters", menu.TempData["Warning"] as string);

        var fullTitle = await db.WebsitePages.SingleAsync(p => p.Id == pageId);
        fullTitle.Title = new string('F', 160);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var copied = Assert.IsType<RedirectToActionResult>(await Pages(db, agentId).Duplicate(pageId));
        var copyId = Convert.ToInt32(copied.RouteValues!["id"], CultureInfo.InvariantCulture);
        db.ChangeTracker.Clear();
        var copy = await db.WebsitePages.AsNoTracking().SingleAsync(p => p.Id == copyId);
        Assert.True(copy.Title.Length <= WebsiteTextLimits.PageTitle && copy.Title.EndsWith(" Copy", StringComparison.Ordinal), copy.Title);
        Assert.True(copy.NavigationLabel.Length <= WebsiteTextLimits.MenuLabel, copy.NavigationLabel);
        Assert.True(copy.Slug.Length <= WebsiteTextLimits.PageAddress, copy.Slug);
    }

    [Fact]
    public async Task An_over_long_supporting_line_is_shortened_to_fit_and_the_block_is_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await StrictAsync(db);
        var (agentId, websiteId) = await AdviserAsync(db);
        var page = new WebsitePage { AgentWebsiteId = websiteId, Title = "Services", Slug = "services", NavigationLabel = "Services" };
        db.Add(page);
        await db.SaveChangesAsync();
        var block = new WebsiteContentBlock { WebsitePageId = page.Id, BlockType = WebsiteBlockTypes.Text, SortOrder = 0 };
        db.Add(block);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var editor = Pages(db, agentId);
        await editor.UpdateBlock(block.Id, new string('H', 300), new string('S', 600), "Body", "", new string('B', 150), "", true);
        db.ChangeTracker.Clear();
        var saved = await db.WebsiteContentBlocks.AsNoTracking().SingleAsync(b => b.Id == block.Id);
        Assert.Equal(new string('H', 220), saved.Heading);
        Assert.Equal(new string('S', 500), saved.Subheading);    // before: an error page, and the edit was lost
        Assert.Equal(new string('B', 100), saved.ButtonText);
        Assert.Equal("Body", saved.Body);
        Assert.StartsWith("Content block saved. Shortened to fit:", editor.TempData["Warning"] as string);

        // The inputs say the same limits.
        var view = Read(@"src\IPRO.Web\Views\WebsitePages\Edit.cshtml");
        Assert.Contains("name=\"subheading\" value=\"@block.Subheading\" maxlength=\"@IPRO.Web.Infrastructure.WebsiteTextLimits.SectionSubheading\"", view);
        Assert.Contains("name=\"title\" value=\"@sitePage.Title\" maxlength=\"@IPRO.Web.Infrastructure.WebsiteTextLimits.PageTitle\"", view);
        Assert.Contains("name=\"navigationLabel\" value=\"@menuPage.NavigationLabel\" maxlength=\"@IPRO.Web.Infrastructure.WebsiteTextLimits.MenuLabel\"",
            Read(@"src\IPRO.Web\Views\WebsitePages\Navigation.cshtml"));
    }

    // ---------------------------------------------------------------- W08-14

    [Fact]
    public async Task The_pop_ups_own_picture_is_a_choice_even_when_it_is_older_than_the_newest_sixty()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await AdviserAsync(db);
        var assets = Enumerable.Range(1, 61).Select(i => new WebsiteMediaAsset
        {
            AgentWebsiteId = websiteId, OriginalFileName = $"picture-{i}.jpg", BlobUrl = $"https://blob.example.test/p{i}.jpg", ContentType = "image/jpeg"
        }).ToList();
        db.AddRange(assets);
        await db.SaveChangesAsync();
        var oldest = assets.Min(a => a.Id);
        var website = await db.AgentWebsites.SingleAsync(w => w.Id == websiteId);
        website.HeaderSettingsJson = new WebsiteHeaderSettings { Popup = new WebsitePopup { Enabled = true, Headline = "Join us", ImageAssetId = oldest } }.ToJson();
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var view = Assert.IsType<ViewResult>(await Pages(db, agentId).Navigation());
        var model = Assert.IsType<WebsiteNavigationViewModel>(view.Model);
        Assert.Contains(model.Pictures, p => p.Id == oldest);    // before: only the newest 60, so its choice was never ticked
    }

    // ---------------------------------------------------------------- W08-15

    [Fact]
    public void Open_full_preview_keeps_the_portal_address_and_the_advisers_colours_after_a_design_is_picked()
    {
        // 808 (decision 83): the quick preview and its link left My Website with the Template list. The Design page's
        // live view asks the address the server made (under /portal on every host), never one put together in script,
        // and sends the whole choice, so the adviser's own colours are in what they see.
        var view = Read(@"src\IPRO.Web\Views\Website\Index.cshtml");
        Assert.DoesNotContain("PreviewTemplate", view);
        Assert.DoesNotContain("updateTemplatePreviewLink", view);
        Assert.DoesNotContain("PreviewTemplate(int templateId", Read(@"src\IPRO.Web\Controllers\WebsiteController.cs"));
        var design = Read(@"src\IPRO.Web\Views\Website\Design.cshtml");
        Assert.Contains("data-preview=\"@Url.Action(\"DesignPreview\", \"Website\")\"", design);
        var script = Read(@"src\IPRO.Web\wwwroot\js\design-page.js");
        Assert.Contains("\"?choice=\" + encodeURIComponent(", script);
        Assert.DoesNotContain("/Website/DesignPreview", script);
        Assert.DoesNotContain("useDefaults", script);
    }

    // ---------------------------------------------------------------- W08-20

    [Fact]
    public async Task A_domain_still_being_set_up_cannot_become_primary_while_one_works()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await AdviserAsync(db);
        var tag = Guid.NewGuid().ToString("N")[..10];
        var live = Domain(agentId, websiteId, $"live{tag}.test", serving: true);
        live.IsPrimary = true;
        var pending = Domain(agentId, websiteId, $"pending{tag}.test", serving: false);
        db.AddRange(live, pending);
        await db.SaveChangesAsync();
        var website = await db.AgentWebsites.SingleAsync(w => w.Id == websiteId);
        website.CustomDomain = live.DomainName;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var refused = Website(db, agentId);
        Assert.Equal("Domains", Assert.IsType<RedirectToActionResult>(await refused.SetPrimaryDomain(pending.Id)).ActionName);
        Assert.Contains("is not set up yet, so it cannot be your primary domain", refused.TempData["Error"] as string);
        db.ChangeTracker.Clear();
        Assert.True((await db.AgentDomains.AsNoTracking().SingleAsync(d => d.Id == live.Id)).IsPrimary);   // before: the pending one
        Assert.False((await db.AgentDomains.AsNoTracking().SingleAsync(d => d.Id == pending.Id)).IsPrimary);
        Assert.Equal(live.DomainName, (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId)).CustomDomain);

        // With no working domain to lose, the choice is the adviser's, as before.
        var demoted = await db.AgentDomains.SingleAsync(d => d.Id == live.Id);
        demoted.SslStatus = AgentDomainStatus.BindingPending;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var allowed = Website(db, agentId);
        await allowed.SetPrimaryDomain(pending.Id);
        Assert.Null(allowed.TempData["Error"]);
        db.ChangeTracker.Clear();
        Assert.True((await db.AgentDomains.AsNoTracking().SingleAsync(d => d.Id == pending.Id)).IsPrimary);
    }

    [Fact]
    public async Task Removing_the_primary_domain_makes_a_working_one_primary_before_one_being_set_up()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await AdviserAsync(db);
        var tag = Guid.NewGuid().ToString("N")[..10];
        var primary = Domain(agentId, websiteId, $"m{tag}.test", serving: true);
        primary.IsPrimary = true;
        var first = Domain(agentId, websiteId, $"a{tag}.test", serving: false);     // first by name, still being set up
        var working = Domain(agentId, websiteId, $"z{tag}.test", serving: true);
        db.AddRange(primary, first, working);
        await db.SaveChangesAsync();
        var website = await db.AgentWebsites.SingleAsync(w => w.Id == websiteId);
        website.CustomDomain = primary.DomainName;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Website(db, agentId).RemoveDomain(primary.Id, primary.DomainName);
        db.ChangeTracker.Clear();
        Assert.True((await db.AgentDomains.AsNoTracking().SingleAsync(d => d.Id == working.Id)).IsPrimary);   // before: the first by name
        Assert.False((await db.AgentDomains.AsNoTracking().SingleAsync(d => d.Id == first.Id)).IsPrimary);
        Assert.Equal(working.DomainName, (await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId)).CustomDomain);
    }

    // ---------------------------------------------------------------- W08-22

    [Fact]
    public void Saved_to_this_block_is_said_only_for_the_saves_own_204()
    {
        var view = Read(@"src\IPRO.Web\Views\WebsitePages\Edit.cshtml");
        var start = view.IndexOf("async function submitBlockImage(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var body = view[start..view.IndexOf("\n}", start, StringComparison.Ordinal)];
        Assert.Contains("if (response.status === 204 && !response.redirected) {", body);
        Assert.DoesNotContain("response.ok", body);
        // The action answers 204 No Content.
        Assert.Contains("block.ImageUrl = NormalizeUrl(imageUrl);\n        block.UpdatedAt = DateTime.UtcNow;\n        await _db.SaveChangesAsync();\n\n        return NoContent();",
            Read(@"src\IPRO.Web\Controllers\WebsitePagesController.cs"));
    }

    // ---------------------------------------------------------------- D34 (W07-29, decision 34)

    [Fact]
    public async Task Copy_puts_the_leads_phone_and_name_on_its_client_and_notes_it_in_the_history()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedPublicSiteAsync(db);
        var clientId = await ContactAsync(db, site.AgentId, "copy-b21@example.com", first: "Dee", last: "Rivers", phone: "");
        var leadId = await LeadAsync(db, site, "copy-b21@example.com", clientId, first: "Dana", last: "", phone: "416-555-0142");

        var leads = Leads(db, site.AgentId);
        Assert.IsType<LocalRedirectResult>(await leads.CopyToClient(leadId, "/WebsiteLeads"));
        db.ChangeTracker.Clear();
        var client = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
        Assert.Equal("Dana", client.FirstName);
        Assert.Equal("Rivers", client.LastName);          // a blank on the lead never blanks the record
        Assert.Equal("416-555-0142", client.Phone);
        var history = await db.ClientComments.AsNoTracking().Where(c => c.ClientId == clientId).Select(c => c.Comment).ToListAsync();
        Assert.Contains(history, h => h.StartsWith("Copied from the website lead", StringComparison.Ordinal)
            && h.Contains("first name Dee becomes Dana", StringComparison.Ordinal)
            && h.Contains("phone (blank) becomes 416-555-0142", StringComparison.Ordinal));
        Assert.Contains("phone (blank) becomes 416-555-0142", leads.TempData["Success"] as string);

        // Nothing left to copy: nothing changes and no second history line.
        var again = Leads(db, site.AgentId);
        await again.CopyToClient(leadId, null);
        Assert.StartsWith("Nothing to copy", again.TempData["Success"] as string);
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.ClientComments.CountAsync(c => c.ClientId == clientId && c.Comment.StartsWith("Copied from")));
    }

    [Fact]
    public async Task Copy_is_this_advisers_alone_and_a_lead_only_reaches_a_client_with_its_email()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var mine = await SeedPublicSiteAsync(db);
        var theirs = await SeedPublicSiteAsync(db);
        var linkedId = await ContactAsync(db, mine.AgentId, "linked-b21@example.com", first: "", last: "", phone: "");
        var linkedLead = await LeadAsync(db, mine, "linked-b21@example.com", linkedId, first: "Ana", last: "Lopez", phone: "604-555-0110");

        // Another adviser cannot copy this adviser's lead.
        Assert.IsType<NotFoundResult>(await Leads(db, theirs.AgentId).CopyToClient(linkedLead, null));
        db.ChangeTracker.Clear();
        Assert.Equal(string.Empty, (await db.Clients.AsNoTracking().SingleAsync(c => c.Id == linkedId)).Phone);

        // A lead saved as a lead only (no client then): this adviser's client with its email, never another adviser's.
        var theirClient = await ContactAsync(db, theirs.AgentId, "later-b21@example.com", first: "", last: "", phone: "");
        var myLater = await ContactAsync(db, mine.AgentId, "later-b21@example.com", first: "", last: "", phone: "");
        var unlinkedLead = await LeadAsync(db, mine, "later-b21@example.com", null, first: "Sam", last: "Okafor", phone: "250-555-0175");

        var index = Assert.IsType<ViewResult>(await Leads(db, mine.AgentId).Index());
        var offered = Assert.IsAssignableFrom<IDictionary<int, Client>>(index.ViewData["CopyClients"]);
        Assert.Equal(myLater, offered[unlinkedLead].Id);
        Assert.False(offered.ContainsKey(linkedLead));     // a linked lead shows its own client

        await Leads(db, mine.AgentId).CopyToClient(unlinkedLead, null);
        db.ChangeTracker.Clear();
        Assert.Equal("250-555-0175", (await db.Clients.AsNoTracking().SingleAsync(c => c.Id == myLater)).Phone);
        Assert.Equal(string.Empty, (await db.Clients.AsNoTracking().SingleAsync(c => c.Id == theirClient)).Phone);
        Assert.Null((await db.WebsiteLeads.AsNoTracking().SingleAsync(l => l.Id == unlinkedLead)).ClientId);   // only the copy, no link
    }

    [Fact]
    public async Task An_older_lead_does_not_offer_to_undo_a_later_change_to_the_client()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedPublicSiteAsync(db);
        var clientId = await ContactAsync(db, site.AgentId, "older-b21@example.com", first: "Dana", last: "Rivers", phone: "416-555-0100");
        var leadId = await LeadAsync(db, site, "older-b21@example.com", clientId, first: "Dana", last: "Rivers", phone: "416-555-0100");
        // A year later the adviser corrects the phone on the client's page.
        await db.WebsiteLeads.Where(l => l.Id == leadId).ExecuteUpdateAsync(s => s.SetProperty(l => l.CreatedAt, DateTime.UtcNow.AddYears(-1)));
        await db.Clients.Where(c => c.Id == clientId).ExecuteUpdateAsync(s => s.SetProperty(c => c.Phone, "647-555-0199").SetProperty(c => c.UpdatedAt, DateTime.UtcNow));
        db.ChangeTracker.Clear();

        var lead = await db.WebsiteLeads.AsNoTracking().SingleAsync(l => l.Id == leadId);
        var client = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
        Assert.Empty(WebsiteLeadCopy.Changes(lead, client));            // no button
        Assert.NotEmpty(WebsiteLeadCopy.Differences(lead, client));

        var leads = Leads(db, site.AgentId);
        await leads.CopyToClient(leadId, null);                          // an old open page posting anyway
        Assert.StartsWith("Nothing was copied: the client's record was changed after this lead arrived", leads.TempData["Error"] as string);
        db.ChangeTracker.Clear();
        Assert.Equal("647-555-0199", (await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId)).Phone);
    }

    [Fact]
    public void The_copy_button_shows_only_when_the_lead_differs_from_the_client()
    {
        var lead = new WebsiteLead { FirstName = "Dana", LastName = "Rivers", Phone = "416-555-0142" };
        Assert.Empty(WebsiteLeadCopy.Changes(lead, new Client { FirstName = "Dana", LastName = "Rivers", Phone = " 416-555-0142 " }));
        Assert.Empty(WebsiteLeadCopy.Changes(new WebsiteLead { FirstName = "", LastName = "", Phone = "" }, new Client { FirstName = "Dee" }));
        var changes = WebsiteLeadCopy.Changes(lead, new Client { FirstName = "Dana", LastName = "", Phone = "905-555-0100" });
        Assert.Equal(new[] { "last name", "phone" }, changes.Select(c => c.Field));
        Assert.Equal("last name (blank) becomes Rivers; phone 905-555-0100 becomes 416-555-0142", WebsiteLeadCopy.Describe(changes));

        // The lead card and the lead's page draw the button only for those changes, as a POST form with its token.
        foreach (var file in new[] { @"src\IPRO.Web\Views\WebsiteLeads\Index.cshtml", @"src\IPRO.Web\Views\WebsiteLeads\Details.cshtml" })
        {
            var view = Read(file);
            Assert.Contains("@if (copyChanges.Count > 0)", view);
            Assert.Contains("<form asp-action=\"CopyToClient\" method=\"post\"", view);
            Assert.Contains("@IPRO.Web.Infrastructure.WebsiteLeadCopy.ButtonText</button>", view);
        }
        Assert.Equal("Copy phone and name to this client", WebsiteLeadCopy.ButtonText);
        Assert.Contains("[HttpPost, ValidateAntiForgeryToken]\n    public async Task<IActionResult> CopyToClient(int id, string? returnUrl = null)",
            Read(@"src\IPRO.Web\Controllers\WebsiteLeadsController.cs"));
        Assert.Contains("**Copy phone and name to this client**", Read(@"DOCS\05_DOMAINS_AND_LEADS.md"));
    }

    // ---------------------------------------------------------------- harness

    private sealed class Platform
    {
        public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());
        public IDataProtectionProvider Keys { get; } = new EphemeralDataProtectionProvider();
        public TestEmailRecorder Email { get; } = new();
    }

    private sealed record SeededSite(int AgentId, int WebsiteId, string Host);

    // A published website on its own proven domain (as Batch20PublicSiteTests seeds one), with a home and an About page.
    private static async Task<SeededSite> SeedPublicSiteAsync(IPRODbContext db)
    {
        var tag = Guid.NewGuid().ToString("N");
        var host = $"b21-{tag}"[..14] + ".example.com";
        var agent = new AgentUser
        {
            UserName = $"b21-{tag}"[..20], Email = $"b21-{tag}"[..14] + "@example.com",
            FirstName = "Robin", LastName = "Example", CompanyName = "Example Financial",
            DomainName = $"b21-{tag}"[..24], Country = "Canada", Province = "Ontario"
        };
        var template = new WebsiteTemplate { TemplateKey = $"tk-{tag}"[..16], Name = "Test", BusinessType = "All" };
        db.AddRange(agent, template);
        await db.SaveChangesAsync();
        var website = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, IsPublished = true, CustomDomain = host };
        db.Add(website);
        await db.SaveChangesAsync();
        db.Add(new AgentDomain { AgentUserId = agent.Id, AgentWebsiteId = website.Id, DomainName = host, WwwDomain = host, RootDomain = host, IsPrimary = true, OwnershipVerifiedAt = DateTime.UtcNow });
        db.AddRange(
            new WebsitePage { AgentWebsiteId = website.Id, Title = "Home", Slug = "home", NavigationLabel = "Home", IsHomePage = true, IsPublished = true, SortOrder = 0 },
            new WebsitePage { AgentWebsiteId = website.Id, Title = "About", Slug = "about", NavigationLabel = "About", IsPublished = true, SortOrder = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new SeededSite(agent.Id, website.Id, host);
    }

    private static async Task<int> ContactAsync(IPRODbContext db, int agentId, string email, string first, string last, string phone)
    {
        var client = new Client { AgentUserId = agentId, FirstName = first, LastName = last, Email = email, Phone = phone,
            CreatedAt = DateTime.UtcNow.AddDays(-1), UpdatedAt = DateTime.UtcNow.AddDays(-1) };   // a client on file before the lead came in
        db.Add(client);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return client.Id;
    }

    private static async Task<int> LeadAsync(IPRODbContext db, SeededSite site, string email, int? clientId, string first, string last, string phone)
    {
        var lead = new WebsiteLead
        {
            AgentUserId = site.AgentId, AgentWebsiteId = site.WebsiteId, ClientId = clientId, SubmissionType = WebsiteLeadTypes.Contact,
            FirstName = first, LastName = last, Email = email, Phone = phone, Message = "Please call me.", SourceDomain = site.Host, SourcePage = "/contact",
            CreatedAt = DateTime.UtcNow.AddHours(-1), UpdatedAt = DateTime.UtcNow.AddHours(-1)
        };
        db.Add(lead);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return lead.Id;
    }

    private static PublicWebsiteController Public(IPRODbContext db, Platform platform, string host)
    {
        db.ChangeTracker.Clear();   // another request
        var consent = new EmailConsentService(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var controller = new PublicWebsiteController(db, new Lock583.GrantAll(), platform.Email, NullLogger<PublicWebsiteController>.Instance,
            new ConfigurationBuilder().Build(), platform.Keys, new NullBlob(), platform.Cache, consent);
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        http.Request.Headers.UserAgent = Browser;
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.41");
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NullTempData());
        return controller;
    }

    // A paying adviser with a website and no pages (as Batch19WebsiteTests seeds one).
    internal static async Task<(int AgentId, int WebsiteId)> AdviserAsync(IPRODbContext db)
    {
        var rule = new BillingRule { PackageName = ($"B21-{Guid.NewGuid():N}")[..20], MonthlyPrice = 60m, AnnualPrice = 600m };
        var template = new WebsiteTemplate { Name = "Modern", TemplateKey = ($"b21-{Guid.NewGuid():N}")[..16], BusinessType = "All", IsActive = true };
        db.AddRange(rule, template);
        await db.SaveChangesAsync();
        db.Add(new PackageFeature { BillingRuleId = rule.Id, FeatureCode = PackageFeatureCodes.InstantWebsite, FeatureName = "Website", IsIncluded = true });
        db.Add(new PackageFeature { BillingRuleId = rule.Id, FeatureCode = PackageFeatureCodes.MultiDomainSupport, FeatureName = "Domains", IsIncluded = true, LimitValue = -1 });
        db.Add(new PackageFeature { BillingRuleId = rule.Id, FeatureCode = PackageFeatureCodes.PromotionalPopup, FeatureName = "Pop-up", IsIncluded = true });
        var agent = new AgentUser
        {
            UserName = ($"b21-{Guid.NewGuid():N}")[..20], Email = ($"b21-{Guid.NewGuid():N}")[..14] + "@example.com",
            FirstName = "Riley", LastName = "Example", CompanyName = "Example Planning",
            DomainName = ($"b21-{Guid.NewGuid():N}")[..24] + ".247advisers.com", Country = "Canada", Province = "Ontario",
            PackageId = rule.Id, TrialEndsAt = null, TimeZone = "(GMT-05:00) Eastern Time (US & Canada)",
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.Add(new IPRO.Entities.Billing
        {
            AgentUserId = agent.Id, BillingRuleId = rule.Id, Amount = 60m, Status = BillingStatus.Active,
            Period = BillingPeriod.Monthly, StartDate = DateTime.UtcNow.AddDays(-40), NextBillingDate = DateTime.UtcNow.AddDays(20),
        });
        var website = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, SiteTitle = "Example Planning", IsPublished = true };
        db.Add(website);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (agent.Id, website.Id);
    }

    private static AgentDomain Domain(int agentId, int websiteId, string root, bool serving) => new()
    {
        AgentUserId = agentId, AgentWebsiteId = websiteId, DomainName = "www." + root, WwwDomain = "www." + root, RootDomain = root,
        DnsTarget = "ipro-prod-web.azurewebsites.net", IsPrimary = false, VerificationToken = "ipro-0123456789abcdef0123456789abcdef",
        OwnershipVerifiedAt = serving ? DateTime.UtcNow.AddDays(-1) : null,
        DnsStatus = serving ? AgentDomainStatus.Bound : AgentDomainStatus.PendingDns,
        AzureBindingStatus = serving ? AgentDomainStatus.Bound : AgentDomainStatus.BindingPending,
        SslStatus = serving ? AgentDomainStatus.Bound : AgentDomainStatus.BindingPending,
        CreatedAt = DateTime.UtcNow.AddMinutes(-5), UpdatedAt = DateTime.UtcNow.AddMinutes(-5),
    };

    // The context keeps this one connection open, so every statement uses a session that refuses an over-long value
    // ("Data too long"), as production's server does, whatever the local server's default (Batch17EmailTests' way).
    private static async Task StrictAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("SET SESSION sql_mode = CONCAT_WS(',', NULLIF(@@SESSION.sql_mode, ''), 'STRICT_TRANS_TABLES')");
    }

    internal static WebsiteController Website(IPRODbContext db, int agentId)
    {
        var controller = new WebsiteController(
            new WebsiteService(new UnitOfWork(db)), new NullBlob(), new PackageEntitlementService(new UnitOfWork(db), db),
            new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:WebsiteDnsTarget"] = "ipro-prod-web.azurewebsites.net",
            }).Build(), db, new NoDomainCheck(), new NoAzure(), NullLogger<WebsiteController>.Instance, new MemoryCache(new MemoryCacheOptions()));
        Sign(controller, agentId);
        return controller;
    }

    private static WebsitePagesController Pages(IPRODbContext db, int agentId)
    {
        var controller = new WebsitePagesController(db, new PackageEntitlementService(new UnitOfWork(db), db), new NullBlob());
        Sign(controller, agentId);
        return controller;
    }

    private static WebsiteLeadsController Leads(IPRODbContext db, int agentId)
    {
        db.ChangeTracker.Clear();   // another request
        var controller = new WebsiteLeadsController(db);
        Sign(controller, agentId);
        return controller;
    }

    private static void Sign(Controller controller, int agentId)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString(CultureInfo.InvariantCulture)) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new TempDataDictionary(context, new NullTempData());
    }

    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(RepoRoot(), relative.Replace('\\', Path.DirectorySeparatorChar))).Replace("\r\n", "\n");

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    private sealed class NoDomainCheck : IDomainCheckService
    {
        public Task<bool> CheckAsync(AgentDomain domain, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class NoAzure : IAzureDomainAutomationService
    {
        public bool IsConfigured => false;
        public Task<AzureDomainAutomationResult> EnsureDomainAsync(string hostName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AzureDomainAutomationResult { Success = false, Message = "not in tests" });
        public Task<AzureDomainAutomationResult> EnsureRootDomainAsync(string hostName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AzureDomainAutomationResult { Success = false, Message = "not in tests" });
        public Task<AzureDomainAutomationResult> RemoveDomainAsync(string hostName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AzureDomainAutomationResult { Success = false, Message = "not in tests" });
    }

    private sealed class NullBlob : IBlobStorageService
    {
        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) => Task.FromResult("https://blob.example.test/x");
        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(true);
        public Task<Stream?> DownloadAsync(string blobUrl) => Task.FromResult<Stream?>(null);
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://blob.example.test/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    private sealed class NullTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
