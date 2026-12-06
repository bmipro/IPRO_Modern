using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: an eleventh batch, the email, public-site and send half (the billing,
// data and platform half is in EleventhBatch683DataTests). Each finding was second-checked against the code first.
// What needs a class's own set-up lives in that class:
//   EML-4 (a)  AuditBatch1678Tests (a complaint or a bounce gets no confirmation; nobody opted out gets Did You Know's)
//   DAT-2      AuditBatch1678Tests (a deleted contact's name leaves the newsletter sent to them alone)
//   TODO 696   UnsubscribeWayBack543Tests (the unsubscribe writes its own values; no placeholder address; a series)
// What stands alone is here:
//   EML-4 (b)  another spelling of a Gmail address lands on the contact that mailbox already has
//   EML-4 (c)  three confirmations a day for one mailbox, from all the advisers' websites together
//   W07-05     the structured data gives a phone, an email and a street address only where the site shows them
//   W05-09     a scheduled e-card or e-letter can be cancelled
//   TODO 695   a download or a Did You Know sign-up repeated inside five minutes still gets what it asked for
//   TODO 700   deleting an adviser lists their files in the log at Warning
public class EleventhBatch683Tests
{
    // ---------------------------------------------------------------- EML-4 (b)

    // 683 (EML-4 b): the website form looked for the contact by the address exactly as typed, so a.b@gmail.com,
    // ab@gmail.com and ab+1@gmail.com were three contacts, each with its own confirmation a day and none of the
    // first one's opt-out. Another spelling of a Gmail mailbox is the contact that mailbox already has.
    [Fact]
    public async Task Another_spelling_of_a_Gmail_address_lands_on_the_contact_that_mailbox_already_has()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var gmail = new Client
        {
            AgentUserId = site.AgentId, FirstName = "Avery", LastName = "Bell", Email = "ab683@gmail.com",
            EmailOptOutAt = DateTime.UtcNow.AddDays(-10), EmailOptOutSource = "link"   // they unsubscribed
        };
        var company = new Client { AgentUserId = site.AgentId, FirstName = "Avery", LastName = "Bell", Email = "ab683@example.test" };
        db.AddRange(gmail, company);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Task<int> ContactsAsync() => db.Clients.CountAsync(c => c.AgentUserId == site.AgentId);

        // The newsletter form, with dots, a tag and capitals.
        await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "A.B683+News@Gmail.com");
        Assert.Equal(2, await ContactsAsync());                                   // no third contact
        var lead = await db.WebsiteLeads.AsNoTracking().SingleAsync(l => l.AgentUserId == site.AgentId);
        Assert.Equal(gmail.Id, lead.ClientId);
        Assert.Equal("a.b683+news@gmail.com", lead.Email);                        // the lead keeps the address as typed
        var contact = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == gmail.Id);
        Assert.Equal("ab683@gmail.com", contact.Email);                           // the contact keeps its own
        Assert.NotNull(contact.EmailOptOutAt);                                    // and its opt-out stands
        Assert.False(contact.IsNewsletterSubscribed);
        // Their way back goes to the address the contact has, the same mailbox.
        Assert.Equal(new[] { "ab683@gmail.com" }, platform.ConfirmationsTo().ToArray());

        // The contact form, as googlemail.com.
        await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Contact, "ab.683@googlemail.com", message: "Please call me.");
        Assert.Equal(2, await ContactsAsync());

        // The newsletter form again the same day under a third spelling: the same contact, so its one confirmation
        // a day holds. (Each spelling used to be a contact of its own, with a confirmation of its own.)
        await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "ab683+again@gmail.com");
        Assert.Equal(2, await ContactsAsync());
        Assert.Equal(3, await db.WebsiteLeads.CountAsync(l => l.ClientId == gmail.Id));
        Assert.Single(platform.ConfirmationsTo());

        // Only Gmail reads addresses that way. At any other domain a dot makes another person...
        await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Contact, "a.b683@example.test", message: "Hello.");
        Assert.Equal(3, await ContactsAsync());
        var other = await db.WebsiteLeads.AsNoTracking().SingleAsync(l => l.Email == "a.b683@example.test");
        Assert.NotNull(other.ClientId);
        Assert.NotEqual(company.Id, other.ClientId);
        // ...and a Gmail mailbox no contact has is a new contact, as before.
        await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Contact, "someone.else683@gmail.com", message: "Hello.");
        Assert.Equal(4, await ContactsAsync());
    }

    // ---------------------------------------------------------------- EML-4 (c)

    // 683 (EML-4 c): the limits were per contact and per adviser, so one address typed into many advisers' forms
    // got two confirmations a day from each of them. A mailbox gets three a day from the whole platform (the
    // owner's number), counted when one is actually issued and across the spellings Gmail reads as one mailbox.
    [Fact]
    public async Task One_mailbox_gets_three_confirmations_a_day_from_all_the_advisers_websites_together()
    {
        Assert.Equal(3, PublicWebsiteController.ConfirmationsPerAddressADay);
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var platform = new Platform();

        // An adviser whose mail this person reported as spam: that sign-up gets nothing (EML-4 a), and uses up
        // none of the day's allowance.
        var reported = await SeedSiteAsync(db);
        db.Add(new Client
        {
            AgentUserId = reported.AgentId, FirstName = "Morgan", LastName = "Any", Email = "many683@gmail.com",
            EmailOptOutAt = DateTime.UtcNow.AddDays(-3), EmailOptOutSource = "azure:spamreport:newsletter"
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await SubmitAsync(db, platform, reported.Host, WebsiteLeadTypes.Newsletter, "many683@gmail.com");
        Assert.Empty(platform.ConfirmationsTo());

        // One more adviser than the allowance, each with the address typed another way.
        var typed = new List<string>();
        var sites = new List<SeededSite>();
        for (var n = 0; n <= PublicWebsiteController.ConfirmationsPerAddressADay; n++)
        {
            var site = await SeedSiteAsync(db);
            var spelling = n % 2 == 0 ? $"many683+site{n}@gmail.com" : $"m.any683+site{n}@googlemail.com";
            await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, spelling);
            sites.Add(site);
            typed.Add(spelling);
        }

        // The first three were sent; the fourth adviser's was not.
        Assert.Equal(typed.Take(PublicWebsiteController.ConfirmationsPerAddressADay).ToArray(), platform.ConfirmationsTo().ToArray());
        Assert.Equal(PublicWebsiteController.ConfirmationsPerAddressADay, await db.EmailSignupConfirmations.CountAsync());   // none recorded for the one held back

        // Every sign-up is still a lead and a contact for its adviser: only the email is held back.
        Assert.Equal(sites.Count + 1, await db.WebsiteLeads.CountAsync());
        Assert.Equal(sites.Count, await db.Clients.CountAsync(c => c.AgentUserId != reported.AgentId));

        // The limit is the mailbox's, not the website's: another person signing up on the last website is asked.
        await SubmitAsync(db, platform, sites[^1].Host, WebsiteLeadTypes.Newsletter, "someone-else683@example.test");
        var sent = platform.ConfirmationsTo();
        Assert.Equal(PublicWebsiteController.ConfirmationsPerAddressADay + 1, sent.Count);
        Assert.Equal("someone-else683@example.test", sent[^1]);
    }

    // ---------------------------------------------------------------- TODO 695

    // TODO 695: a download asked for twice inside five minutes (the first link was closed, or it is another file of
    // the same site) is a repeat, which makes nothing. It also gave no link, while the page said to try again, and
    // trying again was a repeat again. A repeat still makes no second lead; the link is issued again.
    [Fact]
    public async Task A_download_asked_for_again_inside_five_minutes_gets_its_link_again_and_makes_no_second_lead()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var page = new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "Guide", Slug = "guide", NavigationLabel = "Guide" };
        var checklist = new AgentDocument { AgentUserId = site.AgentId, FileName = "checklist.pdf", BlobUrl = "https://files.example.test/agent-documents/checklist.pdf", ContentType = "application/pdf", FileSizeBytes = 1024 };
        var planner = new AgentDocument { AgentUserId = site.AgentId, FileName = "planner.pdf", BlobUrl = "https://files.example.test/agent-documents/planner.pdf", ContentType = "application/pdf", FileSizeBytes = 2048 };
        db.AddRange(page, checklist, planner);
        await db.SaveChangesAsync();
        WebsiteContentBlock DownloadOf(AgentDocument file) => new()
        {
            WebsitePageId = page.Id, BlockType = WebsiteBlockTypes.LeadMagnet, Heading = file.FileName, IsVisible = true,
            SettingsJson = new WebsiteLeadMagnetSettings { AgentDocumentId = file.Id }.ToJson()
        };
        var checklistBlock = DownloadOf(checklist);
        var plannerBlock = DownloadOf(planner);
        db.AddRange(checklistBlock, plannerBlock);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        const string sent = "/guide?submitted=leadmagnet";
        // What the link in an answer opens: "<document>|<adviser>|<expiry>", sealed by the controller.
        string LinkIn(string answer)
        {
            Assert.StartsWith(sent + "&dl=", answer);
            var token = Uri.UnescapeDataString(answer[(sent.Length + "&dl=".Length)..]);
            return platform.Keys.CreateProtector("IPRO.Web.PublicWebsite.LeadMagnetDownload.v1").Unprotect(token);
        }
        Task<string> AskAsync(int? block) =>
            SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.LeadMagnet, "reader695@example.test", page: "/guide", leadMagnetBlockId: block);

        Assert.StartsWith($"{checklist.Id}|{site.AgentId}|", LinkIn(await AskAsync(checklistBlock.Id)));
        // The same file again: before, the answer was the bare "/guide?submitted=leadmagnet", with nothing to download.
        Assert.StartsWith($"{checklist.Id}|{site.AgentId}|", LinkIn(await AskAsync(checklistBlock.Id)));
        // Another file of the same site.
        Assert.StartsWith($"{planner.Id}|{site.AgentId}|", LinkIn(await AskAsync(plannerBlock.Id)));
        // A repeat that names no file has no link to give, and is answered as a repeat always was.
        Assert.Equal(sent, await AskAsync(null));

        // One lead and one contact for all four, and the adviser was told once.
        Assert.Equal(1, await db.WebsiteLeads.CountAsync(l => l.AgentUserId == site.AgentId));
        Assert.Equal(1, await db.Clients.CountAsync(c => c.AgentUserId == site.AgentId));
        Assert.Single(platform.Email.Sent);
    }

    // TODO 695: the same for Did You Know. A sign-up for a second block of articles inside five minutes was a
    // repeat and queued nothing, while the page said the articles were on their way.
    [Fact]
    public async Task A_Did_You_Know_sign_up_for_another_block_inside_five_minutes_is_queued_without_a_second_lead()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var page = new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "Tips", Slug = "tips", NavigationLabel = "Tips" };
        var articles = Enumerable.Range(1, 3)
            .Select(i => new Article { AgentUserId = site.AgentId, Title = $"Tip {i}", Content = "<p>A tip.</p>", IsPublished = true })
            .ToList();
        db.Add(page);
        db.AddRange(articles);
        await db.SaveChangesAsync();
        WebsiteContentBlock TipsOf(params Article[] chosen) => new()
        {
            WebsitePageId = page.Id, BlockType = WebsiteBlockTypes.DidYouKnow, Heading = "Did you know?", IsVisible = true,
            SettingsJson = new WebsiteDidYouKnowSettings { ArticleIds = chosen.Select(a => a.Id).ToList() }.ToJson()
        };
        var saving = TipsOf(articles[0], articles[1]);
        var insurance = TipsOf(articles[2]);
        db.AddRange(saving, insurance);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Task<string> AskAsync(int block) =>
            SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.DidYouKnow, "curious695@example.test", page: "/tips", didYouKnowBlockId: block);
        Task<List<int>> HeldAsync() => db.DidYouKnowEmailQueueItems.AsNoTracking()
            .Where(q => q.Status == DidYouKnowQueueStatuses.AwaitingConfirmation).OrderBy(q => q.ArticleId).Select(q => q.ArticleId).ToListAsync();

        // The first block: two articles, held for the person's click.
        // Decision 43 (2026-12-06, EML-10): "q" says only whether the block has articles to give (1), never a count.
        Assert.Equal("/tips?submitted=didyouknow&q=1", await AskAsync(saving.Id));
        Assert.Equal(new[] { articles[0].Id, articles[1].Id }.OrderBy(id => id).ToArray(), (await HeldAsync()).ToArray());

        // The second block a moment later: its article is held too. (Before: "/tips?submitted=didyouknow", and nothing queued.)
        Assert.Equal("/tips?submitted=didyouknow&q=1", await AskAsync(insurance.Id));
        Assert.Equal(articles.Select(a => a.Id).OrderBy(id => id).ToArray(), (await HeldAsync()).ToArray());

        // The same block once more: nothing is queued twice.
        Assert.Equal("/tips?submitted=didyouknow&q=1", await AskAsync(insurance.Id));
        Assert.Equal(3, await db.DidYouKnowEmailQueueItems.CountAsync());

        // One lead, one contact, and one confirmation email for the three requests.
        Assert.Equal(1, await db.WebsiteLeads.CountAsync(l => l.AgentUserId == site.AgentId));
        Assert.Equal(1, await db.Clients.CountAsync(c => c.AgentUserId == site.AgentId));
        Assert.Equal(new[] { "curious695@example.test" }, platform.ConfirmationsTo().ToArray());
    }

    // ---------------------------------------------------------------- W07-05

    // 683 (W07-05): the structured data in a public page's head gave the adviser's sign-in email, phone, street
    // address and postal code on every page, whatever the site's switches said. The rule follows the page.
    [Fact]
    public void A_phone_an_email_and_a_street_address_are_given_only_where_the_site_shows_them()
    {
        var agent = new AgentUser
        {
            Email = "signin@example.test", Phone = "416-555-0100", CompanyAddress = "12 Home Lane",
            City = "Toronto", Province = "ON", PostalCode = "M5V 1A1", Country = "Canada"
        };
        static AgentWebsite SiteWith(WebsiteHeaderSettings? header = null, WebsiteFooterSettings? footer = null) => new()
        {
            HeaderSettingsJson = (header ?? new WebsiteHeaderSettings()).ToJson(),
            FooterSettingsJson = (footer ?? new WebsiteFooterSettings()).ToJson()
        };
        static WebsitePage PageWith(params WebsiteContentBlock[] blocks) => new() { Slug = "contact", Blocks = blocks.ToList() };
        static WebsiteContentBlock Card(bool address = false, bool phone = false, bool email = false, bool visible = true) => new()
        {
            BlockType = WebsiteBlockTypes.AgentInfo, IsVisible = visible,
            SettingsJson = new WebsiteAgentInfoSettings { ShowAddress = address, ShowPhone = phone, ShowEmail = email }.ToJson()
        };
        PublicContactDetails Shown(AgentWebsite website, WebsitePage? page, bool builtInPage = false) =>
            PublicContactDetails.Shown(website, agent, page, builtInPage);
        var nothing = new PublicContactDetails(null, null, null, null);

        // The adviser who works from home: the header's switches off (as they start), no Agent Info card, nothing
        // typed in the footer. The page shows none of it, and the structured data gives none of it.
        Assert.Equal(nothing, Shown(SiteWith(), PageWith()));
        // A card with every switch off, a hidden card with every switch on, a section of another kind, and an
        // address that is no page of a site that has pages (a 404): still nothing.
        Assert.Equal(nothing, Shown(SiteWith(), PageWith(Card())));
        Assert.Equal(nothing, Shown(SiteWith(), PageWith(Card(address: true, phone: true, email: true, visible: false))));
        Assert.Equal(nothing, Shown(SiteWith(), PageWith(new WebsiteContentBlock { BlockType = WebsiteBlockTypes.Text, IsVisible = true, SettingsJson = "{}" })));
        Assert.Equal(nothing, Shown(SiteWith(), null));

        // The header's two switches, each on its own.
        Assert.Equal(nothing with { Phone = "416-555-0100" }, Shown(SiteWith(new WebsiteHeaderSettings { ShowPhone = true }), PageWith()));
        Assert.Equal(nothing with { Email = "signin@example.test" }, Shown(SiteWith(new WebsiteHeaderSettings { ShowEmail = true }), PageWith()));

        // An Agent Info card on the page being shown, each switch on its own. "Full Address" brings the street
        // and the postal code together.
        Assert.Equal(nothing with { Phone = "416-555-0100" }, Shown(SiteWith(), PageWith(Card(phone: true))));
        Assert.Equal(nothing with { Email = "signin@example.test" }, Shown(SiteWith(), PageWith(Card(email: true))));
        Assert.Equal(nothing with { Street = "12 Home Lane", PostalCode = "M5V 1A1" }, Shown(SiteWith(), PageWith(Card(address: true))));
        // One card of several is enough.
        Assert.Equal(nothing with { Phone = "416-555-0100" }, Shown(SiteWith(), PageWith(Card(), Card(phone: true))));

        // A Contact section prints the profile's phone beside its form in every design, and the email too in the
        // classic one. Hidden, it prints nothing.
        static WebsiteContentBlock Section(string type, string settings = "{}", bool visible = true) => new() { BlockType = type, IsVisible = visible, SettingsJson = settings };
        Assert.Equal(nothing with { Phone = "416-555-0100" }, Shown(SiteWith(), PageWith(Section(WebsiteBlockTypes.ContactForm))));
        Assert.Equal(nothing, Shown(SiteWith(), PageWith(Section(WebsiteBlockTypes.ContactForm, visible: false))));
        var classic = SiteWith();
        classic.Template = WebsiteTemplateSeeder.CreateClassicSidebarTemplate();
        Assert.Equal(nothing with { Phone = "416-555-0100", Email = "signin@example.test" }, Shown(classic, PageWith(Section(WebsiteBlockTypes.ContactForm))));
        Assert.Equal(nothing, Shown(classic, PageWith()));
        var editorial = SiteWith();
        editorial.Template = WebsiteTemplateSeeder.CreateEditorialVisualTemplate();
        Assert.Equal(nothing with { Phone = "416-555-0100" }, Shown(editorial, PageWith(Section(WebsiteBlockTypes.ContactForm))));

        // A Map section with no address of its own draws the profile's address (it is in the map's own link), when
        // the platform has a map key; with an address of its own, or with no key (no map is drawn), it shows none
        // of the profile's.
        var profileMap = Section(WebsiteBlockTypes.Maps, new WebsiteMapSettings().ToJson());
        var ownMap = Section(WebsiteBlockTypes.Maps, new WebsiteMapSettings { Address = "1 King St W, Toronto" }.ToJson());
        Assert.Equal(nothing with { Street = "12 Home Lane", PostalCode = "M5V 1A1" }, PublicContactDetails.Shown(SiteWith(), agent, PageWith(profileMap), builtInPage: false, mapsDrawn: true));
        Assert.Equal(nothing, PublicContactDetails.Shown(SiteWith(), agent, PageWith(profileMap), builtInPage: false, mapsDrawn: false));
        Assert.Equal(nothing, PublicContactDetails.Shown(SiteWith(), agent, PageWith(ownMap), builtInPage: false, mapsDrawn: true));
        Assert.Equal(nothing, PublicContactDetails.Shown(SiteWith(), agent, PageWith(Section(WebsiteBlockTypes.Maps, new WebsiteMapSettings().ToJson(), visible: false)), builtInPage: false, mapsDrawn: true));

        // What the adviser typed in the footer is on every page: its phone and email are given, its address is
        // the street line, and it has no postal code of its own.
        var footer = new WebsiteFooterSettings { Phone = "1-800-555-0199", Email = "office@example.test", Address = "Suite 4, 1 King St W" };
        Assert.Equal(new PublicContactDetails("1-800-555-0199", "office@example.test", "Suite 4, 1 King St W", null), Shown(SiteWith(footer: footer), PageWith()));
        // The footer's phone and email come before the profile's; a card with "Full Address" on gives the profile's
        // street and postal code in place of the footer's line.
        Assert.Equal(new PublicContactDetails("1-800-555-0199", "office@example.test", "12 Home Lane", "M5V 1A1"),
            Shown(SiteWith(new WebsiteHeaderSettings { ShowPhone = true, ShowEmail = true }, footer), PageWith(Card(address: true, phone: true, email: true))));

        // A site with no pages of its own shows the built-in page, which prints the profile: everything is given.
        Assert.Equal(new PublicContactDetails("416-555-0100", "signin@example.test", "12 Home Lane", "M5V 1A1"), Shown(SiteWith(), null, builtInPage: true));

        // A blank in the profile is no value at all, never an empty one.
        var blank = new AgentUser { Email = "", Phone = "  ", CompanyAddress = " ", PostalCode = "" };
        Assert.Equal(nothing, PublicContactDetails.Shown(SiteWith(), blank, null, builtInPage: true));

        // The head asks the rule, and says which page is the built-in one.
        var head = Read(@"src\IPRO.Web\Views\PublicWebsite\_PublicSeoHead.cshtml");
        Assert.Contains("PublicContactDetails.Shown(website, agent, page, builtInPage: Model.Pages.Count == 0,", head);
        Assert.Contains("mapsDrawn: !string.IsNullOrWhiteSpace(Configuration[\"GoogleMaps:EmbedApiKey\"]));", head);
    }

    // 683 (W07-05): the block as a page prints it. This site's header switches are off and its footer is empty. Its
    // Contact page has a Contact section, which prints the phone beside the form; its home page has an Agent Info
    // card with every switch on; its Guides page has neither.
    [Fact]
    public async Task A_page_that_shows_no_phone_email_or_address_prints_none_in_its_structured_data()
    {
        var site = HomeWorkerSite(PublicSitePages.Modern);

        var guides = StructuredData(await PublicSitePages.RenderAsync(site.Model("guides")));
        Assert.False(guides.TryGetProperty("telephone", out _), "the phone is printed on a page that does not show it");
        Assert.False(guides.TryGetProperty("email", out _), "the sign-in email is printed on a page that does not show it");
        var address = guides.GetProperty("address");
        Assert.False(address.TryGetProperty("streetAddress", out _), "the street address is printed on a page that does not show it");
        Assert.False(address.TryGetProperty("postalCode", out _), "the postal code is printed on a page that does not show it");
        // The city, province and country are always given: they are what a local search uses.
        Assert.Equal("Toronto", address.GetProperty("addressLocality").GetString());
        Assert.Equal("ON", address.GetProperty("addressRegion").GetString());
        Assert.Equal("Canada", address.GetProperty("addressCountry").GetString());

        // The Contact page shows the phone, so the data gives it; it shows no email and no address in this design.
        var contact = StructuredData(await PublicSitePages.RenderAsync(site.Model("contact")));
        Assert.Equal("416-555-0100", contact.GetProperty("telephone").GetString());
        Assert.False(contact.TryGetProperty("email", out _), "the sign-in email is printed on a page that does not show it");
        Assert.False(contact.GetProperty("address").TryGetProperty("streetAddress", out _), "the street address is printed on a page that does not show it");

        var home = StructuredData(await PublicSitePages.RenderAsync(site.Model("home")));
        Assert.Equal("416-555-0100", home.GetProperty("telephone").GetString());
        Assert.Equal("dana@example.test", home.GetProperty("email").GetString());
        Assert.Equal("12 Home Lane", home.GetProperty("address").GetProperty("streetAddress").GetString());
        Assert.Equal("M5V 1A1", home.GetProperty("address").GetProperty("postalCode").GetString());
    }

    // 683 (W07-05): the rule is a list of the sections that print a detail, kept beside the pages and not in them.
    // The first release candidate missed the Contact section: its page showed the phone and the data left it out
    // (seen on the local site before release). So every page of the test site, in each of the three designs, is
    // compared with its own data: a phone, an email or a street that the page prints is in the data, and one the
    // page does not print is not. A section that starts printing one of them fails here until the rule knows it.
    [Theory]
    [InlineData(PublicSitePages.Modern)]
    [InlineData(PublicSitePages.Classic)]
    [InlineData(PublicSitePages.Editorial)]
    public async Task Every_page_of_every_design_gives_in_its_structured_data_what_it_prints_and_nothing_else(string design)
    {
        var site = HomeWorkerSite(design);
        var printedSomewhere = new HashSet<string>();
        foreach (var page in site.Pages)
        {
            var html = await PublicSitePages.RenderAsync(site.Model(page.Slug));
            var data = StructuredData(html);
            // The page as a visitor sees it: everything after the head (the data itself sits in the head).
            var bodyAt = html.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
            Assert.True(bodyAt > 0, "the rendered page has no body");
            var body = html[bodyAt..];
            var printsPhone = body.Contains("416-555-0100");
            var printsEmail = body.Contains("dana@example.test") || body.Contains("dana&#x40;example.test");
            var printsStreet = body.Contains("12 Home Lane");
            Assert.True(printsPhone == data.TryGetProperty("telephone", out _), $"{design}/{page.Slug}: the page prints the phone: {printsPhone}; the data gives it: {!printsPhone}");
            Assert.True(printsEmail == data.TryGetProperty("email", out _), $"{design}/{page.Slug}: the page prints the email: {printsEmail}; the data gives it: {!printsEmail}");
            Assert.True(printsStreet == data.GetProperty("address").TryGetProperty("streetAddress", out _), $"{design}/{page.Slug}: the page prints the street: {printsStreet}; the data gives it: {!printsStreet}");
            if (printsPhone) printedSomewhere.Add("phone on " + page.Slug);
            if (printsEmail) printedSomewhere.Add("email on " + page.Slug);
            if (printsStreet) printedSomewhere.Add("street on " + page.Slug);
        }
        // The comparison is not empty on either side: the Contact page prints the phone in every design (and the
        // email in the classic one only), the home page's card prints all three, and the other pages none.
        Assert.Contains("phone on contact", printedSomewhere);
        Assert.Contains("phone on home", printedSomewhere);
        Assert.Contains("street on home", printedSomewhere);
        Assert.Equal(design == PublicSitePages.Classic, printedSomewhere.Contains("email on contact"));
        Assert.DoesNotContain(printedSomewhere, what => what.EndsWith(" on guides") || what.EndsWith(" on resources") || what.EndsWith(" on forms"));
    }

    // The adviser who works from home: the header's phone and email off (as they start), nothing typed in the footer,
    // a street address in the profile.
    private static PublicSitePages.Site HomeWorkerSite(string design) => PublicSitePages.Build(design, tweak: website =>
    {
        website.HeaderSettingsJson = new WebsiteHeaderSettings().ToJson();
        website.FooterSettingsJson = new WebsiteFooterSettings().ToJson();
        website.AgentUser.CompanyAddress = "12 Home Lane";
        website.AgentUser.PostalCode = "M5V 1A1";
    });

    // ---------------------------------------------------------------- W05-09

    private const string CardTooLate = "That card is being sent or has been sent, so it can no longer be cancelled.";
    private const string LetterTooLate = "That letter is being sent or has been sent, so it can no longer be cancelled.";
    private const string CancelledReason = "Cancelled before it was sent.";

    // 683 (W05-09): a card scheduled for Friday with a wrong date in it went on Friday: nothing in the portal could
    // stop it. A card that has not started can be cancelled, by its own adviser, and no dispatch run takes it after.
    [Fact]
    public async Task A_scheduled_card_can_be_cancelled_and_no_dispatch_run_takes_it_afterwards()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0509cards", "w0509cards@example.test");
        var otherId = await Lock583.SeedAgentAsync(testDb, "w0509cardsb", "w0509cardsb@example.test");
        await using var db = testDb.CreateContext();
        var clients = await TwoClientsAsync(db, agentId);
        var tomorrow = DateTime.UtcNow.AddDays(1);
        ECard NewCard(string status, bool firstAlreadySent = false) => new()
        {
            AgentUserId = agentId, Occasion = "Birthday", Subject = "Happy birthday", Message = "Many happy returns.",
            Status = status, ScheduledAt = tomorrow, TotalRecipients = clients.Count, TotalSent = firstAlreadySent ? 1 : 0,
            Recipients = clients.Select((c, n) => new ECardRecipient
            {
                ClientId = c.Id, Email = c.Email, RecipientName = $"{c.FirstName} {c.LastName}",
                Status = firstAlreadySent && n == 0 ? ECardRecipientStatuses.Sent : ECardRecipientStatuses.Queued
            }).ToList()
        };
        var card = NewCard(ECardStatuses.Scheduled);
        var kept = NewCard(ECardStatuses.Scheduled);
        var sending = NewCard(ECardStatuses.Sending);
        sending.ClaimedAt = DateTime.UtcNow;
        var paused = NewCard(ECardStatuses.Scheduled, firstAlreadySent: true);   // the provider paused it part-way; it waits as Scheduled
        db.AddRange(card, kept, sending, paused);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Task<ECard> RowAsync(ECard of) => db.ECards.AsNoTracking().Include(x => x.Recipients).SingleAsync(x => x.Id == of.Id);

        // Another adviser cannot stop it.
        var stranger = Cards(db, otherId);
        Assert.IsType<RedirectToActionResult>(await stranger.Cancel(card.Id));
        Assert.Equal(CardTooLate, stranger.TempData["Error"]);
        Assert.Equal(ECardStatuses.Scheduled, (await RowAsync(card)).Status);

        // Its own adviser can, and is told who will not get it.
        var cancel = Cards(db, agentId);
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await cancel.Cancel(card.Id)).ActionName);
        Assert.Equal("Card cancelled. It will not be sent to the 2 client(s) it was scheduled for.", cancel.TempData["Success"]);
        var cancelled = await RowAsync(card);
        Assert.Equal(ECardStatuses.Cancelled, cancelled.Status);
        Assert.Equal(2, cancelled.Recipients.Count);
        Assert.All(cancelled.Recipients, r =>
        {
            Assert.Equal(ECardRecipientStatuses.Cancelled, r.Status);   // not Failed: a cancelled send needs nobody's attention
            Assert.Equal(CancelledReason, r.FailureReason);
        });

        // The day it was due: the job does not select it and a run cannot claim it; a card left alone is still due.
        var dueDay = tomorrow.AddDays(1);
        var due = await SendClaims.DueECards(db, dueDay).Select(c => c.Id).ToListAsync();
        Assert.DoesNotContain(card.Id, due);
        Assert.Contains(kept.Id, due);
        Assert.Null(await SendClaims.TryClaimECardAsync(db, card.Id, dueDay));
        Assert.Equal(ECardStatuses.Cancelled, (await RowAsync(card)).Status);

        // Pressed again (a second tab): it says so and changes nothing.
        var again = Cards(db, agentId);
        await again.Cancel(card.Id);
        Assert.Equal(CardTooLate, again.TempData["Error"]);
        Assert.Null(again.TempData["Success"]);

        // A card that is being sent is past stopping.
        var late = Cards(db, agentId);
        await late.Cancel(sending.Id);
        Assert.Equal(CardTooLate, late.TempData["Error"]);
        var stillSending = await RowAsync(sending);
        Assert.Equal(ECardStatuses.Sending, stillSending.Status);
        Assert.All(stillSending.Recipients, r => Assert.Equal(ECardRecipientStatuses.Queued, r.Status));

        // A paused send can be stopped between passes: what went stays sent, and the message says how many.
        var stop = Cards(db, agentId);
        await stop.Cancel(paused.Id);
        Assert.Equal("Card cancelled. 1 had already been sent; the other 1 will not be.", stop.TempData["Success"]);
        var stopped = await RowAsync(paused);
        Assert.Equal(ECardStatuses.Cancelled, stopped.Status);
        Assert.Equal(ECardRecipientStatuses.Sent, stopped.Recipients.Single(r => r.ClientId == clients[0].Id).Status);
        Assert.Equal(ECardRecipientStatuses.Cancelled, stopped.Recipients.Single(r => r.ClientId == clients[1].Id).Status);

        Assert.Equal(ECardStatuses.Scheduled, (await RowAsync(kept)).Status);   // nobody touched the other one
    }

    // 683 (W05-09): the same for an e-letter, which shares the rule but not the code.
    [Fact]
    public async Task A_scheduled_letter_can_be_cancelled_and_no_dispatch_run_takes_it_afterwards()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0509letters", "w0509letters@example.test");
        var otherId = await Lock583.SeedAgentAsync(testDb, "w0509lettersb", "w0509lettersb@example.test");
        await using var db = testDb.CreateContext();
        var clients = await TwoClientsAsync(db, agentId);
        var tomorrow = DateTime.UtcNow.AddDays(1);
        ELetter NewLetter(string status, bool firstAlreadySent = false) => new()
        {
            AgentUserId = agentId, TemplateKey = "welcome", Subject = "Welcome aboard", Body = "Dear {{FirstName}}, thank you.",
            Status = status, ScheduledAt = tomorrow, TotalRecipients = clients.Count, TotalSent = firstAlreadySent ? 1 : 0,
            Recipients = clients.Select((c, n) => new ELetterRecipient
            {
                ClientId = c.Id, Email = c.Email, RecipientName = $"{c.FirstName} {c.LastName}",
                Status = firstAlreadySent && n == 0 ? ELetterRecipientStatuses.Sent : ELetterRecipientStatuses.Queued
            }).ToList()
        };
        var letter = NewLetter(ELetterStatuses.Scheduled);
        var kept = NewLetter(ELetterStatuses.Scheduled);
        var sending = NewLetter(ELetterStatuses.Sending);
        sending.ClaimedAt = DateTime.UtcNow;
        var paused = NewLetter(ELetterStatuses.Scheduled, firstAlreadySent: true);
        db.AddRange(letter, kept, sending, paused);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Task<ELetter> RowAsync(ELetter of) => db.ELetters.AsNoTracking().Include(x => x.Recipients).SingleAsync(x => x.Id == of.Id);

        // Another adviser cannot stop it.
        var stranger = Letters(db, otherId);
        Assert.IsType<RedirectToActionResult>(await stranger.Cancel(letter.Id));
        Assert.Equal(LetterTooLate, stranger.TempData["Error"]);
        Assert.Equal(ELetterStatuses.Scheduled, (await RowAsync(letter)).Status);

        // Its own adviser can.
        var cancel = Letters(db, agentId);
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await cancel.Cancel(letter.Id)).ActionName);
        Assert.Equal("Letter cancelled. It will not be sent to the 2 client(s) it was scheduled for.", cancel.TempData["Success"]);
        var cancelled = await RowAsync(letter);
        Assert.Equal(ELetterStatuses.Cancelled, cancelled.Status);
        Assert.Equal(2, cancelled.Recipients.Count);
        Assert.All(cancelled.Recipients, r =>
        {
            Assert.Equal(ELetterRecipientStatuses.Cancelled, r.Status);
            Assert.Equal(CancelledReason, r.FailureReason);
        });

        // The day it was due: not selected, not claimable; a letter left alone is still due.
        var dueDay = tomorrow.AddDays(1);
        var due = await SendClaims.DueELetters(db, dueDay).Select(l => l.Id).ToListAsync();
        Assert.DoesNotContain(letter.Id, due);
        Assert.Contains(kept.Id, due);
        Assert.Null(await SendClaims.TryClaimELetterAsync(db, letter.Id, dueDay));
        Assert.Equal(ELetterStatuses.Cancelled, (await RowAsync(letter)).Status);

        // Pressed again, and a letter that is being sent: both are told it is too late, and nothing changes.
        var again = Letters(db, agentId);
        await again.Cancel(letter.Id);
        Assert.Equal(LetterTooLate, again.TempData["Error"]);
        Assert.Null(again.TempData["Success"]);
        var late = Letters(db, agentId);
        await late.Cancel(sending.Id);
        Assert.Equal(LetterTooLate, late.TempData["Error"]);
        var stillSending = await RowAsync(sending);
        Assert.Equal(ELetterStatuses.Sending, stillSending.Status);
        Assert.All(stillSending.Recipients, r => Assert.Equal(ELetterRecipientStatuses.Queued, r.Status));

        // A paused send stopped between passes.
        var stop = Letters(db, agentId);
        await stop.Cancel(paused.Id);
        Assert.Equal("Letter cancelled. 1 had already been sent; the other 1 will not be.", stop.TempData["Success"]);
        var stopped = await RowAsync(paused);
        Assert.Equal(ELetterStatuses.Cancelled, stopped.Status);
        Assert.Equal(ELetterRecipientStatuses.Sent, stopped.Recipients.Single(r => r.ClientId == clients[0].Id).Status);
        Assert.Equal(ELetterRecipientStatuses.Cancelled, stopped.Recipients.Single(r => r.ClientId == clients[1].Id).Status);

        Assert.Equal(ELetterStatuses.Scheduled, (await RowAsync(kept)).Status);
    }

    // 683 (W05-09): the two lists offer the button on a send that has not started, with a name a screen reader
    // says, and the press is a POST with the form's token.
    [Fact]
    public void Both_lists_offer_Cancel_only_on_a_scheduled_send_and_the_press_is_a_post_with_its_token()
    {
        foreach (var (view, shownWhen, name) in new[]
        {
            (@"src\IPRO.Web\Views\ECards\Index.cshtml", "@if (card.Status == IPRO.Entities.ECardStatuses.Scheduled)", "aria-label=\"Cancel this scheduled card\""),
            (@"src\IPRO.Web\Views\ELetters\Index.cshtml", "@if (letter.Status == IPRO.Entities.ELetterStatuses.Scheduled)", "aria-label=\"Cancel this scheduled letter\"")
        })
        {
            var source = Read(view);
            Assert.Contains(shownWhen, source);
            Assert.Contains("<form asp-action=\"Cancel\" asp-route-id=\"@", source);
            Assert.Contains(name, source);
        }
        foreach (var controller in new[] { typeof(ECardsController), typeof(ELettersController) })
        {
            var action = controller.GetMethod("Cancel");
            Assert.NotNull(action);
            Assert.NotEmpty(action!.GetCustomAttributes(typeof(HttpPostAttribute), inherit: false));
            Assert.NotEmpty(action.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), inherit: false));
        }
        Assert.Equal("Cancelled", ECardStatuses.Cancelled);
        Assert.Equal("Cancelled", ELetterStatuses.Cancelled);
        Assert.Equal("Cancelled", ECardRecipientStatuses.Cancelled);
        Assert.Equal("Cancelled", ELetterRecipientStatuses.Cancelled);
    }

    // ---------------------------------------------------------------- TODO 700

    // TODO 700 (7): the line that lists an adviser's files before they are deleted is the only record of them if
    // the erasure stops half-way, and production's log keeps no Information lines. It is written at Warning.
    [Fact]
    public void Deleting_an_adviser_lists_their_files_in_the_log_at_Warning()
    {
        var source = Read(@"src\IPRO.Admin\Controllers\AgentsController.cs");
        Assert.Contains("_logger.LogWarning(\"Deleting agent {AgentId} ({UserName}); candidate files: {BlobUrls}\",", source);
        Assert.DoesNotContain("_logger.LogInformation(\"Deleting agent {AgentId}", source);
    }

    // ---------------------------------------------------------------- harness

    // One platform: the websites of several advisers are answered by the same app, so they share its memory, its
    // keys and its email service, as they do in production.
    private sealed class Platform
    {
        public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());
        public IDataProtectionProvider Keys { get; } = new EphemeralDataProtectionProvider();
        public TestEmailRecorder Email { get; } = new();

        // Who was sent a sign-up confirmation, in order (the adviser's own "new lead" notices are left out).
        public List<string> ConfirmationsTo() => Email.Sent
            .Where(m => m.Tags != null && m.Tags.TryGetValue("ipro_entity", out var entity) && entity == "signup_confirmation")
            .Select(m => m.To)
            .ToList();
    }

    private sealed record SeededSite(int AgentId, int WebsiteId, string Host);

    // A published website on its own proven domain (592). The package grants everything (Lock583.GrantAll), so a
    // new address becomes a contact, as it does for a subscriber.
    private static async Task<SeededSite> SeedSiteAsync(IPRODbContext db)
    {
        var tag = Guid.NewGuid().ToString("N");
        var host = $"e683-{tag}"[..14] + ".example.test";
        var agent = new AgentUser
        {
            UserName = $"e683-{tag}"[..20], Email = $"e683-{tag}"[..14] + "@example.test",
            FirstName = "Dana", LastName = "Rivers", CompanyName = "Rivers Financial",
            DomainName = $"e683-{tag}"[..24], Country = "Canada", Province = "Ontario"
        };
        var template = new WebsiteTemplate { TemplateKey = $"tk-{tag}"[..16], Name = "Test", BusinessType = "All" };
        db.AddRange(agent, template);
        await db.SaveChangesAsync();
        var website = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, IsPublished = true, CustomDomain = host };
        db.Add(website);
        await db.SaveChangesAsync();
        db.Add(new AgentDomain { AgentUserId = agent.Id, AgentWebsiteId = website.Id, DomainName = host, WwwDomain = host, RootDomain = host, IsPrimary = true, OwnershipVerifiedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new SeededSite(agent.Id, website.Id, host);
    }

    // One post of a website's lead form, as a visitor sends it: a new request (its own controller), the security
    // question answered right. Answers where the visitor is sent.
    private static async Task<string> SubmitAsync(IPRODbContext db, Platform platform, string host, string type, string email,
        string page = "/", string message = "", int? leadMagnetBlockId = null, int? didYouKnowBlockId = null)
    {
        var controller = new PublicWebsiteController(db, new Lock583.GrantAll(), platform.Email, NullLogger<PublicWebsiteController>.Instance,
            new ConfigurationBuilder().Build(), platform.Keys, null!, platform.Cache,
            new EmailConsentService(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>()));
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());

        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
        var result = await controller.SubmitLead(new WebsiteLeadFormViewModel
        {
            SubmissionType = type, ReturnPath = page,
            FirstName = "Dana", LastName = "Rivers", Email = email, Message = message, ConsentGiven = true,
            LeadMagnetBlockId = leadMagnetBlockId, DidYouKnowBlockId = didYouKnowBlockId,
            FormStartedAt = drawn,
            CaptchaToken = platform.Keys.CreateProtector("IPRO.Web.PublicWebsite.Captcha.v1").Protect($"7|{drawn}|{Guid.NewGuid():N}"),
            CaptchaAnswer = "7"
        });
        db.ChangeTracker.Clear();   // the next post is another request
        return Assert.IsType<LocalRedirectResult>(result).Url;
    }

    // The structured data block of a rendered public page that describes the business (the one with an address).
    private static JsonElement StructuredData(string html)
    {
        foreach (Match script in Regex.Matches(html, "<script type=\"application/ld(?:\\+|&#x2B;)json\">(.*?)</script>", RegexOptions.Singleline))   // the plus sign is written as an entity when the page is rendered here
        {
            using var document = JsonDocument.Parse(script.Groups[1].Value);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("address", out _))
                return document.RootElement.Clone();
        }
        throw new Xunit.Sdk.XunitException("the page has no structured data with an address");
    }

    private static async Task<List<Client>> TwoClientsAsync(IPRODbContext db, int agentId)
    {
        var clients = new List<Client>
        {
            new() { AgentUserId = agentId, FirstName = "Ann", LastName = "First", Email = "ann.first@example.test" },
            new() { AgentUserId = agentId, FirstName = "Ben", LastName = "Second", Email = "ben.second@example.test" }
        };
        db.Clients.AddRange(clients);
        await db.SaveChangesAsync();
        return clients;
    }

    // The dispatcher is never reached: Cancel changes rows and sends nothing.
    private static ECardsController Cards(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new ECardsController(db, new Lock583.GrantAll(), null!), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));

    private static ELettersController Letters(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new ELettersController(db, new Lock583.GrantAll(), null!), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
