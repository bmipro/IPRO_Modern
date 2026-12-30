using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Admin.Models;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 12, group C: the owner's decision 18 of 2026-12-01.
//   A03-02, D02-03  a starter article, starter form or website template iPro ships was put back at every start of
//                   either app whenever it was missing by its title or key: a deletion in SuperAdmin was undone at
//                   the next release, and a retitled item got its original back beside it. Each is now put in ONCE
//                   and recorded (SeededItems, SeedLedger); the corrections that said "once" run once.
//   A03-06          the form a new site's Request Meeting page gets was found by the title "Request a Meeting";
//                   it is found by a key now, so SuperAdmin can rename, edit or delete it.
public class TwelfthBatch683CDataTests
{
    private const string Mortgage = "Mortgage";
    private const string All = "All";

    // ---------------------------------------------------------------- A03-02, D02-03: put in once

    [Fact]
    public async Task A_starter_article_deleted_retitled_or_moved_in_SuperAdmin_stays_so_at_the_next_start()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteStarterArticleSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        const string deleted = "Which Calculator Do You Actually Need?";
        const string retitled = "How to Get the Most Out of Your First Meeting";
        const string moved = "Questions Worth Asking Before You Choose an Advisor";
        var shipped = await db.WebsiteStarterArticles.CountAsync();

        // SuperAdmin deletes one on the screen, gives one a better title, and files one under another business type.
        var deletedId = await db.WebsiteStarterArticles.Where(a => a.BusinessType == "Accountants" && a.Title == deleted).Select(a => a.Id).SingleAsync();
        var articles = ArticlesController(db);
        Assert.IsType<RedirectToActionResult>(await articles.Delete(deletedId));
        Assert.Contains("was deleted", Assert.IsType<string>(articles.TempData["Success"]));
        await db.WebsiteStarterArticles.Where(a => a.BusinessType == All && a.Title == retitled)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Title, "Getting Ready for Your First Meeting"));
        await db.WebsiteStarterArticles.Where(a => a.BusinessType == All && a.Title == moved)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.BusinessType, Mortgage));
        db.ChangeTracker.Clear();

        await WebsiteStarterArticleSeeder.SeedAsync(db);   // the next start-up (the next release)
        db.ChangeTracker.Clear();

        Assert.Equal(0, await db.WebsiteStarterArticles.CountAsync(a => a.Title == deleted));
        // No original beside the corrected one.
        Assert.Equal(0, await db.WebsiteStarterArticles.CountAsync(a => a.Title == retitled));
        Assert.Equal(1, await db.WebsiteStarterArticles.CountAsync(a => a.Title == "Getting Ready for Your First Meeting"));
        Assert.Equal(Mortgage, await db.WebsiteStarterArticles.Where(a => a.Title == moved).Select(a => a.BusinessType).SingleAsync());
        Assert.Equal(shipped - 1, await db.WebsiteStarterArticles.CountAsync());
    }

    [Fact]
    public async Task A_starter_form_deleted_or_retitled_in_SuperAdmin_stays_so_at_the_next_start()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteStarterFormSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        var shipped = await db.WebsiteStarterForms.CountAsync();

        var deletedId = await db.WebsiteStarterForms.Where(f => f.BusinessType == All && f.Title == "General Inquiry").Select(f => f.Id).SingleAsync();
        Assert.IsType<RedirectToActionResult>(await FormsController(db).Delete(deletedId));
        await db.WebsiteStarterForms.Where(f => f.BusinessType == All && f.Title == "Refer a Friend")
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.Title, "Send a Friend Our Way"));
        db.ChangeTracker.Clear();

        await WebsiteStarterFormSeeder.SeedAsync(db);   // the next start-up
        db.ChangeTracker.Clear();

        Assert.Equal(0, await db.WebsiteStarterForms.CountAsync(f => f.Title == "General Inquiry"));
        Assert.Equal(0, await db.WebsiteStarterForms.CountAsync(f => f.Title == "Refer a Friend"));
        Assert.Equal(1, await db.WebsiteStarterForms.CountAsync(f => f.Title == "Send a Friend Our Way"));
        Assert.Equal(shipped - 1, await db.WebsiteStarterForms.CountAsync());
        // The deleted form's fields went with it and none came back.
        Assert.Equal(0, await db.WebsiteStarterFormFields.CountAsync(f => f.WebsiteStarterFormId == deletedId));
    }

    // 808: the first three designs and the eighteen put in with the design gallery (decisions 81 to 83).
    private static readonly int ShippedDesigns = 3 + WebsiteTemplateSeeder.ShippedDesigns808.Count;

    [Fact]
    public async Task A_website_template_deleted_or_given_another_key_stays_so_at_the_next_start()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        Assert.Equal(ShippedDesigns, await db.WebsiteTemplates.CountAsync());

        await db.WebsiteTemplates.Where(t => t.TemplateKey == WebsiteTemplateSeeder.ClassicSidebarTemplateKey)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.TemplateKey, "classic-sidebar-green"));
        await db.WebsiteTemplates.Where(t => t.TemplateKey == WebsiteTemplateSeeder.EditorialVisualTemplateKey).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();

        await WebsiteTemplateSeeder.SeedAsync(db);   // the next start-up
        db.ChangeTracker.Clear();

        var all = await db.WebsiteTemplates.AsNoTracking().Select(t => t.TemplateKey).ToListAsync();
        Assert.Equal(ShippedDesigns - 1, all.Count);
        var keys = all.Where(k => !WebsiteTemplateSeeder.ShippedDesigns808.Any(d => d.Key == k)).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "classic-sidebar-green", WebsiteTemplateSeeder.DefaultTemplateKey }, keys);
    }

    [Fact]
    public async Task At_the_first_start_after_the_release_what_is_there_is_recorded_untouched_and_what_is_missing_comes_back_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteStarterArticleSeeder.SeedAsync(db);
        await WebsiteStarterFormSeeder.SeedAsync(db);
        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        const string missing = "Which Calculator Do You Actually Need?";
        const string edited = "How to Get the Most Out of Your First Meeting";
        var articleCount = await db.WebsiteStarterArticles.CountAsync();
        var formCount = await db.WebsiteStarterForms.CountAsync();
        var recordedArticles = await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.Articles);
        var recordedForms = await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.Forms);
        Assert.Equal(articleCount, recordedArticles);
        Assert.Equal(formCount, recordedForms);
        Assert.Equal(ShippedDesigns, await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.Templates));

        // The database as the release finds it: nothing was ever recorded; one shipped article was deleted since
        // the last start, and one carries the owner's own words.
        await db.SeededItems.ExecuteDeleteAsync();
        await db.WebsiteStarterArticles.Where(a => a.Title == missing).ExecuteDeleteAsync();
        await db.WebsiteStarterArticles.Where(a => a.Title == edited).ExecuteUpdateAsync(u => u.SetProperty(a => a.Summary, "The owner's own words."));
        db.ChangeTracker.Clear();

        await WebsiteStarterArticleSeeder.SeedAsync(db);
        await WebsiteStarterFormSeeder.SeedAsync(db);
        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();

        // The missing one came back, this one last time; the edited one was recorded as it stands.
        Assert.Equal(1, await db.WebsiteStarterArticles.CountAsync(a => a.Title == missing));
        Assert.Equal("The owner's own words.", await db.WebsiteStarterArticles.Where(a => a.Title == edited).Select(a => a.Summary).SingleAsync());
        Assert.Equal(articleCount, await db.WebsiteStarterArticles.CountAsync());
        Assert.Equal(formCount, await db.WebsiteStarterForms.CountAsync());
        Assert.Equal(ShippedDesigns, await db.WebsiteTemplates.CountAsync());
        Assert.Equal(recordedArticles, await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.Articles));
        Assert.Equal(recordedForms, await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.Forms));
        Assert.Equal(ShippedDesigns, await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.Templates));

        // From then on a deletion stays.
        await db.WebsiteStarterArticles.Where(a => a.Title == missing).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        await WebsiteStarterArticleSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        Assert.Equal(0, await db.WebsiteStarterArticles.CountAsync(a => a.Title == missing));
    }

    [Fact]
    public async Task An_item_that_was_never_recorded_still_arrives_by_itself()
    {
        // What a later release that ships one more article looks like to the database: no row, and no record.
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteStarterArticleSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        const string title = "Questions Worth Asking Before You Choose an Advisor";
        var key = SeedLedger.Key(All, title);
        var articleCount = await db.WebsiteStarterArticles.CountAsync();
        Assert.Equal(1, await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.Articles && s.SeedKey == key));
        await db.WebsiteStarterArticles.Where(a => a.BusinessType == All && a.Title == title).ExecuteDeleteAsync();
        await db.SeededItems.Where(s => s.Kind == SeedLedger.Articles && s.SeedKey == key).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();

        await WebsiteStarterArticleSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();

        Assert.Equal(1, await db.WebsiteStarterArticles.CountAsync(a => a.BusinessType == All && a.Title == title));
        Assert.Equal(1, await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.Articles && s.SeedKey == key));
        Assert.Equal(articleCount, await db.WebsiteStarterArticles.CountAsync());
    }

    [Fact]
    public async Task The_two_corrections_that_say_once_run_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteStarterArticleSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.FixUps));

        // SuperAdmin files a Mortgage article under "Buying a Home" on purpose, and types a line back into an
        // Accountants article. Both are exactly what the two corrections look for.
        const string mortgageTitle = "How Much Home Can You Comfortably Afford?";
        const string accountantsTitle = "Which Calculator Do You Actually Need?";
        const string typedBack = "<ul><li>Transit pass credit</li><li>Rental income</li></ul>";
        await db.WebsiteStarterArticles.Where(a => a.BusinessType == Mortgage && a.Title == mortgageTitle)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Category, "Buying a Home"));
        await db.WebsiteStarterArticles.Where(a => a.BusinessType == "Accountants" && a.Title == accountantsTitle)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Content, typedBack));
        db.ChangeTracker.Clear();

        await WebsiteStarterArticleSeeder.SeedAsync(db);   // the next start-up
        db.ChangeTracker.Clear();

        Assert.Equal("Buying a Home", await db.WebsiteStarterArticles.Where(a => a.BusinessType == Mortgage && a.Title == mortgageTitle).Select(a => a.Category).SingleAsync());
        Assert.Equal(typedBack, await db.WebsiteStarterArticles.Where(a => a.BusinessType == "Accountants" && a.Title == accountantsTitle).Select(a => a.Content).SingleAsync());
    }

    [Fact]
    public async Task Both_apps_starting_at_the_same_moment_put_each_item_in_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var web = testDb.CreateContext();
        await using var admin = testDb.CreateContext();

        await Task.WhenAll(WebsiteTemplateSeeder.SeedAsync(web), WebsiteTemplateSeeder.SeedAsync(admin));
        await Task.WhenAll(WebsiteStarterFormSeeder.SeedAsync(web), WebsiteStarterFormSeeder.SeedAsync(admin));
        await Task.WhenAll(WebsiteStarterArticleSeeder.SeedAsync(web), WebsiteStarterArticleSeeder.SeedAsync(admin));

        await using var db = testDb.CreateContext();
        var articles = await db.WebsiteStarterArticles.AsNoTracking().Select(a => new { a.BusinessType, a.Title }).ToListAsync();
        Assert.NotEmpty(articles);
        Assert.Equal(articles.Count, articles.Distinct().Count());
        Assert.Equal(articles.Count, await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.Articles));

        var forms = await db.WebsiteStarterForms.AsNoTracking().Select(f => new { f.BusinessType, f.Title }).ToListAsync();
        Assert.Equal(19, forms.Count);   // 816: fourteen, and the request form of each of the five starter packs
        Assert.Equal(forms.Count, forms.Distinct().Count());
        Assert.Equal(forms.Count, await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.Forms));

        Assert.Equal(ShippedDesigns, await db.WebsiteTemplates.CountAsync());
        Assert.Equal(ShippedDesigns, await db.SeededItems.CountAsync(s => s.Kind == SeedLedger.Templates));
        Assert.Equal(1, await db.WebsiteTemplates.CountAsync(t => t.IsDefault));

        // Every record is there once (the table's unique key would have refused a second).
        var records = await db.SeededItems.AsNoTracking().Select(s => new { s.Kind, s.SeedKey }).ToListAsync();
        Assert.Equal(records.Count, records.Distinct().Count());
    }

    // ---------------------------------------------------------------- A03-06: the meeting form by its key

    [Fact]
    public async Task A_renamed_meeting_form_still_reaches_a_new_site_and_the_preview()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterContentAsync(db);
        var starter = await db.WebsiteStarterForms.AsNoTracking().SingleAsync(f => f.BusinessType == Mortgage && f.SystemKey == WebsiteStarterForm.MeetingKey);
        Assert.Equal(WebsiteStarterFormSeeder.MeetingFormTitle, starter.Title);

        // SuperAdmin renames it on the Starter Forms screen (the form as the page shows it, posted back).
        var model = Assert.IsType<StarterFormBuilderViewModel>(Assert.IsType<ViewResult>(await FormsController(db).Edit(starter.Id)).Model);
        model.Title = "Book a Mortgage Chat";
        Assert.IsType<RedirectToActionResult>(await FormsController(db).Edit(model));
        db.ChangeTracker.Clear();
        var renamed = await db.WebsiteStarterForms.AsNoTracking().SingleAsync(f => f.Id == starter.Id);
        Assert.Equal("Book a Mortgage Chat", renamed.Title);
        Assert.Equal(WebsiteStarterForm.MeetingKey, renamed.SystemKey);   // the screen never touches the key

        // A new Mortgage adviser's site: the Request Meeting page carries their own copy of THAT form.
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, Mortgage);
        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        var (form, hasContactBlock) = await MeetingPageAsync(db, website.Id);
        Assert.NotNull(form);
        Assert.Equal("Book a Mortgage Chat", form!.Title);
        Assert.Equal(agentId, form.AgentUserId);
        Assert.False(hasContactBlock);

        // The thirty-second preview shows the same form.
        var preview = await ProspectWebsitePreviewBuilder.BuildAsync(db, new ProspectPreviewInput
        {
            FirstName = "Nora", LastName = "Field", CompanyName = "Field Mortgages", BusinessType = Mortgage
        });
        Assert.NotNull(preview);
        Assert.Contains(preview!.FormsByBlockId.Values, f => f.Title == "Book a Mortgage Chat");

        // And the next start does not put a "Request a Meeting" form for Mortgage back beside it.
        db.ChangeTracker.Clear();
        await WebsiteStarterFormSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.WebsiteStarterForms.CountAsync(f => f.BusinessType == Mortgage && f.SystemKey == WebsiteStarterForm.MeetingKey));
        Assert.Equal(0, await db.WebsiteStarterForms.CountAsync(f => f.BusinessType == Mortgage && f.Title == WebsiteStarterFormSeeder.MeetingFormTitle));
    }

    [Fact]
    public async Task Deleting_the_meeting_form_says_what_new_sites_get_and_they_get_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterContentAsync(db);
        var mortgageForm = await db.WebsiteStarterForms.AsNoTracking().SingleAsync(f => f.BusinessType == Mortgage && f.SystemKey == WebsiteStarterForm.MeetingKey);
        var sharedForm = await db.WebsiteStarterForms.AsNoTracking().SingleAsync(f => f.BusinessType == All && f.SystemKey == WebsiteStarterForm.MeetingKey);

        // The business type's own meeting form goes: new Mortgage sites get the shared one.
        var first = FormsController(db);
        Assert.IsType<RedirectToActionResult>(await first.Delete(mortgageForm.Id));
        var said = Assert.IsType<string>(first.TempData["Success"]);
        Assert.Contains("It was the meeting form for Mortgage", said);
        Assert.Contains("the shared (All) meeting form", said);
        db.ChangeTracker.Clear();
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, Mortgage);
        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        var (form, _) = await MeetingPageAsync(db, website.Id);
        Assert.NotNull(form);
        Assert.Equal(sharedForm.Description, form!.Description);

        // The shared one goes too: a new site gets the plain contact form, as the screen said.
        db.ChangeTracker.Clear();
        var second = FormsController(db);
        Assert.IsType<RedirectToActionResult>(await second.Delete(sharedForm.Id));
        Assert.Contains("It was the shared meeting form", Assert.IsType<string>(second.TempData["Success"]));
        Assert.Contains("a plain contact form", Assert.IsType<string>(second.TempData["Success"]));
        db.ChangeTracker.Clear();
        var (laterAgentId, laterWebsite) = await SeedAgentWithWebsiteAsync(db, Mortgage);
        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, laterWebsite, laterAgentId);
        var (laterForm, laterHasContactBlock) = await MeetingPageAsync(db, laterWebsite.Id);
        Assert.Null(laterForm);
        Assert.True(laterHasContactBlock);

        // Neither comes back at the next start.
        db.ChangeTracker.Clear();
        await WebsiteStarterFormSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        Assert.Equal(0, await db.WebsiteStarterForms.CountAsync(f => f.SystemKey == WebsiteStarterForm.MeetingKey && (f.BusinessType == Mortgage || f.BusinessType == All)));

        // An ordinary form's delete says nothing about meetings.
        var ordinaryId = await db.WebsiteStarterForms.Where(f => f.BusinessType == All && f.Title == "General Inquiry").Select(f => f.Id).SingleAsync();
        var third = FormsController(db);
        await third.Delete(ordinaryId);
        Assert.DoesNotContain("meeting form", Assert.IsType<string>(third.TempData["Success"]));
    }

    [Fact]
    public async Task The_meeting_forms_already_in_the_library_get_their_key_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteStarterFormSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();

        // The library as the release finds it: no form has a key, the step was never recorded, and SuperAdmin had
        // made a "Request a Meeting" form for a business type of its own (found by that title until now).
        await db.WebsiteStarterForms.ExecuteUpdateAsync(u => u.SetProperty(f => f.SystemKey, ""));
        await db.SeededItems.Where(s => s.Kind == SeedLedger.FixUps).ExecuteDeleteAsync();
        db.WebsiteStarterForms.Add(new WebsiteStarterForm { BusinessType = "Dentists", Title = WebsiteStarterFormSeeder.MeetingFormTitle, IsActive = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Null(await WebsiteStarterPagesHelper.MeetingFormAsync(db, Mortgage));

        await WebsiteStarterFormSeeder.SeedAsync(db);   // the first start after the release
        db.ChangeTracker.Clear();

        var keyed = await db.WebsiteStarterForms.AsNoTracking().Where(f => f.SystemKey == WebsiteStarterForm.MeetingKey).ToListAsync();
        Assert.Equal(new[] { "Accountants", All, "Dentists", "Insurance / Financial", Mortgage }, keyed.Select(f => f.BusinessType).OrderBy(t => t, StringComparer.Ordinal).ToArray());
        Assert.All(keyed, f => Assert.Equal(WebsiteStarterFormSeeder.MeetingFormTitle, f.Title));
        Assert.Equal(Mortgage, (await WebsiteStarterPagesHelper.MeetingFormAsync(db, Mortgage))!.BusinessType);
        // A business type with no form of its own gets the shared one.
        Assert.Equal(All, (await WebsiteStarterPagesHelper.MeetingFormAsync(db, "Generic"))!.BusinessType);

        // Once: a form given that title later is an ordinary form.
        db.WebsiteStarterForms.Add(new WebsiteStarterForm { BusinessType = "Vets", Title = WebsiteStarterFormSeeder.MeetingFormTitle, IsActive = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await WebsiteStarterFormSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        Assert.Equal(string.Empty, await db.WebsiteStarterForms.Where(f => f.BusinessType == "Vets").Select(f => f.SystemKey).SingleAsync());
    }

    [Fact]
    public async Task Rebuild_request_meeting_uses_the_renamed_starter_form()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterContentAsync(db);
        await db.WebsiteStarterForms.Where(f => f.BusinessType == Mortgage && f.SystemKey == WebsiteStarterForm.MeetingKey)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.Title, "Book a Mortgage Chat"));
        // An adviser whose site has no Request Meeting page yet (a site with no pages at all).
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, Mortgage);
        db.ChangeTracker.Clear();

        var controller = Agents(db);
        Assert.IsType<RedirectToActionResult>(await controller.RebuildRequestMeeting(agentId));

        Assert.Null(controller.TempData["Error"]);
        var (form, _) = await MeetingPageAsync(db, website.Id);
        Assert.NotNull(form);
        // The Mortgage form under its new title, not the shared "Request a Meeting" one.
        Assert.Equal("Book a Mortgage Chat", form!.Title);
        Assert.Equal(agentId, form.AgentUserId);
        Assert.Contains("Book a Mortgage Chat", Assert.IsType<string>(controller.TempData["Success"]));
    }

    // TODO 708 (decision 13): a photo gallery on the page goes with the page's other sections, and its photos with it.
    [Fact]
    public async Task Rebuild_request_meeting_deletes_the_photos_of_a_gallery_on_that_page_unless_still_used()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterContentAsync(db);
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, Mortgage);
        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        var blob = new BuilderImport571Tests.MemoryBlob();
        var onlyThere = await GalleryPhotos708Tests.PhotoAsync(blob, "only-there.jpg");
        var alsoElsewhere = await GalleryPhotos708Tests.PhotoAsync(blob, "also-elsewhere.jpg");
        var meeting = await db.WebsitePages.AsNoTracking().FirstAsync(p => p.AgentWebsiteId == website.Id && p.Slug == "request-meeting");
        var other = await db.WebsitePages.AsNoTracking().FirstAsync(p => p.AgentWebsiteId == website.Id && p.Slug != "request-meeting");
        db.WebsiteContentBlocks.Add(new WebsiteContentBlock { WebsitePageId = meeting.Id, BlockType = WebsiteBlockTypes.Gallery, SortOrder = 50, IsVisible = true,
            SettingsJson = GalleryPhotos708Tests.Gallery((onlyThere, ""), (alsoElsewhere, "")) });
        db.WebsiteContentBlocks.Add(new WebsiteContentBlock { WebsitePageId = other.Id, BlockType = WebsiteBlockTypes.Gallery, SortOrder = 50, IsVisible = true,
            SettingsJson = GalleryPhotos708Tests.Gallery((alsoElsewhere, "")) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = Agents(db, blob);
        Assert.IsType<RedirectToActionResult>(await controller.RebuildRequestMeeting(agentId));

        Assert.Null(controller.TempData["Error"]);
        Assert.Equal(new[] { onlyThere }, blob.Deleted);
        Assert.True(blob.Files.ContainsKey(alsoElsewhere));
        Assert.Contains("The page had a photo gallery: 1 of its 2 photo file(s) deleted from storage, 1 kept (still used elsewhere).", Assert.IsType<string>(controller.TempData["Success"]));

        // A page with no gallery says nothing about photos.
        var again = Agents(db, blob);
        Assert.IsType<RedirectToActionResult>(await again.RebuildRequestMeeting(agentId));
        Assert.DoesNotContain("photo", Assert.IsType<string>(again.TempData["Success"]));
        Assert.Single(blob.Deleted);
    }

    [Fact]
    public async Task Rebuild_request_meeting_reuses_the_copy_an_adviser_got_before_the_form_was_renamed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterContentAsync(db);
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, Mortgage);
        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        var (before, _) = await MeetingPageAsync(db, website.Id);
        Assert.NotNull(before);
        Assert.Equal(WebsiteStarterFormSeeder.MeetingFormTitle, before!.Title);

        // The starter form is renamed afterwards; the adviser's own copy keeps the title it was made with.
        await db.WebsiteStarterForms.Where(f => f.BusinessType == Mortgage && f.SystemKey == WebsiteStarterForm.MeetingKey)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.Title, "Book a Mortgage Chat"));
        db.ChangeTracker.Clear();

        var controller = Agents(db);
        Assert.IsType<RedirectToActionResult>(await controller.RebuildRequestMeeting(agentId));

        Assert.Null(controller.TempData["Error"]);
        var (after, _) = await MeetingPageAsync(db, website.Id);
        Assert.NotNull(after);
        Assert.Equal(before.Id, after!.Id);   // their own form, with their edits, not a second copy
        Assert.Equal(1, await db.WebsiteForms.CountAsync(f => f.AgentUserId == agentId));
    }

    [Fact]
    public async Task Start_again_still_announces_the_meeting_form_after_it_is_renamed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedStarterContentAsync(db);
        var (agentId, website) = await SeedAgentWithWebsiteAsync(db, Mortgage);
        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, website, agentId);
        // Both the business type's own form and the shared one carry other titles now.
        await db.WebsiteStarterForms.Where(f => f.SystemKey == WebsiteStarterForm.MeetingKey && f.BusinessType == Mortgage)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.Title, "Book a Mortgage Chat"));
        await db.WebsiteStarterForms.Where(f => f.SystemKey == WebsiteStarterForm.MeetingKey && f.BusinessType == All)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.Title, "Book a Meeting"));
        db.ChangeTracker.Clear();

        var plan = await SiteStartAgainService.PlanAsync(db, agentId);

        Assert.NotNull(plan);
        Assert.True(plan!.MeetingFormComing);
    }

    // ---------------------------------------------------------------- helpers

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

    // An adviser of this business type with a website that has no pages yet (MortgageCategories500Tests' set-up).
    private static async Task<(int AgentId, AgentWebsite Website)> SeedAgentWithWebsiteAsync(IPRODbContext db, string businessType)
    {
        var rule = new BillingRule { PackageName = ($"T12D-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t12d-{Guid.NewGuid():N}")[..20],
            Email = $"{Guid.NewGuid():N}@example.test",
            FirstName = "Nora", LastName = "Field", CompanyName = "Field Mortgages",
            DomainName = ($"t12d-{Guid.NewGuid():N}")[..24],
            Country = "Canada", Province = "Ontario",
            PackageId = rule.Id, BusinessType = businessType
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var template = await db.WebsiteTemplates.FirstAsync(t => t.TemplateKey == WebsiteTemplateSeeder.DefaultTemplateKey);
        var website = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, SiteTitle = "Field Mortgages" };
        db.AgentWebsites.Add(website);
        await db.SaveChangesAsync();
        return (agent.Id, website);
    }

    // The site's Request Meeting page: the adviser's form its Form section shows (null when it has none), and
    // whether the page still holds the plain contact block.
    private static async Task<(WebsiteForm? Form, bool HasContactBlock)> MeetingPageAsync(IPRODbContext db, int websiteId)
    {
        db.ChangeTracker.Clear();
        var page = await db.WebsitePages.AsNoTracking().Include(p => p.Blocks).SingleAsync(p => p.AgentWebsiteId == websiteId && p.Slug == "request-meeting");
        var formBlock = page.Blocks.SingleOrDefault(b => b.BlockType == WebsiteBlockTypes.Form);
        WebsiteForm? form = null;
        if (formBlock != null)
        {
            var formId = WebsiteFormSettings.FromJson(formBlock.SettingsJson).WebsiteFormId;
            form = await db.WebsiteForms.AsNoTracking().SingleOrDefaultAsync(f => f.Id == formId);
        }
        return (form, page.Blocks.Any(b => b.BlockType == WebsiteBlockTypes.ContactForm));
    }

    private static WebsiteStarterFormsController FormsController(IPRODbContext db) => Signed(new WebsiteStarterFormsController(db, new NoAudit()));

    private static WebsiteStarterArticlesController ArticlesController(IPRODbContext db) => Signed(new WebsiteStarterArticlesController(db, new NoAudit()));

    // SuperAdmin's Agents screen, built as StartAgain584Tests builds it.
    private static AgentsController Agents(IPRODbContext db, IPRO.Utility.IBlobStorageService? storage = null)
    {
        var uow = new UnitOfWork(db);
        var collection = new ServiceCollection();
        if (storage != null) collection.AddSingleton(storage);
        var services = collection.BuildServiceProvider();
        return Signed(new AgentsController(new AgentService(uow, new PasswordHasher<AgentUser>()), new WebsiteService(uow), uow, null!,
            new PasswordHasher<AgentUser>(), NullLogger<AgentsController>.Instance, new NoAudit(), db, services));
    }

    private static T Signed<T>(T controller) where T : Controller
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "owner"), new Claim("Role", AdminRoles.SuperAdmin)
            }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(context, new NullTempData());
        return controller;
    }

    private sealed class NoAudit : IAdminAuditLogService
    {
        public Task LogAsync(int adminUserId, string adminUsername, string action, string details) => Task.CompletedTask;
    }

    private sealed class NullTempData : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
