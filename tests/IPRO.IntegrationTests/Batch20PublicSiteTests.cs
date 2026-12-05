using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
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

// 683, the whole-code audit of 2026-11-26: batch 20, group C (public websites).
//   W07-21  an opted-out contact's newsletter attempt goes in the contact's history, not the adviser's notes
//   W07-22  a return path with a control or non-ASCII character goes to the home page
//   W07-23  a form left open past the security question's life says so, not "wrong answer"
//   W07-25  the preview's price card shows only a package sign-up offers
//   W07-26  the calculator script is sent once a page
//   W07-27  the share picture never comes from a hidden block
//   W07-29  a visitor's typed phone and names stay on the lead, not on a contact found by email alone
public class Batch20PublicSiteTests
{
    private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
    private const string TypedPhone = "416-555-0199";

    // ---------------------------------------------------------------- W07-21

    [Fact]
    public async Task An_opted_out_contacts_newsletter_attempt_goes_in_the_history_and_leaves_the_notes_alone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var client = new Client
        {
            AgentUserId = site.AgentId, FirstName = "Avery", LastName = "Stone", Email = "optedout-b20@example.com",
            Notes = "Prefers phone calls.", EmailOptOutAt = DateTime.UtcNow.AddDays(-10), EmailOptOutSource = "link"
        };
        db.Add(client);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await PostLeadAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "optedout-b20@example.com");

        var after = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == client.Id);
        // The adviser's own notes are untouched. (Before: a paragraph was added on every post.)
        Assert.Equal("Prefers phone calls.", after.Notes);
        Assert.NotNull(after.EmailOptOutAt);                       // the opt-out stands, as before
        Assert.False(after.IsNewsletterSubscribed);
        // The attempt is in the contact's history, saying the opt-out stands.
        var history = await db.ClientComments.AsNoTracking().Where(c => c.ClientId == client.Id).Select(c => c.Comment).ToListAsync();
        Assert.Contains(history, note => note.Contains("a confirmation email was sent, and they are subscribed once they press its button.")
            && note.Contains("This contact had opted out of email; the opt-out stays in place until they press the button in that email."));
    }

    // ---------------------------------------------------------------- W07-22

    [Fact]
    public void A_return_path_with_a_control_or_non_ascii_character_goes_to_the_home_page()
    {
        var accented = "/about/x" + (char)0xE9;
        var control = "/about" + (char)0x01 + "x";
        var tab = "/about" + (char)0x09 + "x";
        var spaced = "/about x";
        var delete = "/about" + (char)0x7F;
        foreach (var refused in new[] { accented, control, tab, spaced, delete })
        {
            Assert.Equal("/", PublicWebsiteController.NormalizeReturnPath(refused));
        }

        // An ordinary path, an escaped one and one whose odd character is only in the dropped query are kept.
        Assert.Equal("/about/team", PublicWebsiteController.NormalizeReturnPath("/about/team"));
        Assert.Equal("/about/x%C3%A9", PublicWebsiteController.NormalizeReturnPath("/about/x%C3%A9"));
        Assert.Equal("/about", PublicWebsiteController.NormalizeReturnPath("/about?q=x" + (char)0xE9));
    }

    // ---------------------------------------------------------------- W07-23

    [Fact]
    public async Task A_form_left_open_too_long_says_so_and_a_wrong_answer_still_says_wrong()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();

        // Drawn 40 minutes ago, answered right: the question ran out. (Before: "the answer ... was not right".)
        var (url, controller) = await PostLeadAsync(db, platform, site.Host, WebsiteLeadTypes.Contact, "slow-b20@example.com",
            message: "Please call me.", drawnSecondsAgo: PublicWebsiteController.CaptchaLifetimeSeconds + 600);
        Assert.Equal("/contact", url);
        var note = Assert.IsType<string>(controller.TempData[PublicFormRetry.NoteKey]);
        Assert.Contains("the form was open for more than 30 minutes", note);
        Assert.DoesNotContain("was not right", note);
        Assert.False(await db.WebsiteLeads.AnyAsync(l => l.Email == "slow-b20@example.com"));

        // Drawn a moment ago, answered wrong: the wrong-answer message, as before.
        var (_, wrong) = await PostLeadAsync(db, platform, site.Host, WebsiteLeadTypes.Contact, "wrong-b20@example.com",
            message: "Please call me.", answer: "8");
        var wrongNote = Assert.IsType<string>(wrong.TempData[PublicFormRetry.NoteKey]);
        Assert.Contains("was not right", wrongNote);
        Assert.DoesNotContain("open for more than 30 minutes", wrongNote);
    }

    [Fact]
    public async Task The_contact_form_on_the_advisers_own_website_says_so_too()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var key = await OwnFormKeyAsync(db, site.AgentId);

        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - PublicWebsiteController.CaptchaLifetimeSeconds - 600;
        var view = Assert.IsType<ViewResult>(await Public(db, platform, "app.example.com").SubmitLeadForm(key, new LeadFormEmbedViewModel
        {
            FirstName = "Ada", LastName = "Lane", Email = "slow-own-b20@example.com", Message = "Please call me.", ConsentGiven = true,
            FormStartedAt = drawn, CaptchaToken = Captcha(platform, drawn), CaptchaAnswer = "7"
        }));
        var form = Assert.IsType<LeadFormEmbedViewModel>(view.Model);
        Assert.False(form.Sent);
        Assert.Contains(PublicWebsiteController.FormOpenTooLongMessage, form.Problems);
    }

    // ---------------------------------------------------------------- W07-25

    [Fact]
    public async Task The_preview_price_card_shows_only_a_package_sign_up_offers()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        db.AddRange(
            new BillingRule { PackageName = "IPro Silver", MonthlyPrice = 39m, IsActive = true },
            new BillingRule { PackageName = "IPro Gold", MonthlyPrice = 59m, IsActive = false },
            new BillingRule { PackageName = "IPro Platinum", MonthlyPrice = 99m, IsActive = true, IsHiddenTestPackage = true },
            new BillingRule { PackageName = "Broker Package", MonthlyPrice = 149m, IsActive = true, IsTrialPackage = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        async Task<BillingRule?> CardForAsync(string package)
        {
            var controller = new PreviewController(db) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            Assert.IsType<ViewResult>(await controller.Show(new ProspectPreviewInput { Package = package }));
            return controller.ViewBag.SelectedPackage as BillingRule;
        }

        Assert.Equal(39m, (await CardForAsync("IPro Silver"))?.MonthlyPrice);   // offered: shown, as before
        Assert.Null(await CardForAsync("IPro Gold"));                          // retired (before: its old price)
        Assert.Null(await CardForAsync("IPro Platinum"));                      // a hidden test package
        Assert.Null(await CardForAsync("Broker Package"));                     // a trial package
    }

    // ---------------------------------------------------------------- W07-26

    [Theory]
    [InlineData(PublicSitePages.Modern)]
    [InlineData(PublicSitePages.Classic)]
    [InlineData(PublicSitePages.Editorial)]
    public async Task A_page_with_two_calculators_carries_the_calculator_script_once(string design)
    {
        var site = PublicSitePages.Build(design);
        var resources = site.Pages.Single(p => p.Slug == "resources");
        resources.Blocks.Add(new WebsiteContentBlock
        {
            Id = 5020, BlockType = WebsiteBlockTypes.Calculator, Heading = "Retirement savings", Subheading = "Calculator",
            SettingsJson = new WebsiteCalculatorSettings { CalculatorKind = CalculatorKinds.Retirement }.ToJson(),
            SortOrder = 5020, IsVisible = true, WebsitePageId = resources.Id
        });

        var html = await PublicSitePages.RenderAsync(site.Model("resources"));

        // Two calculators drawn, one script. (Before: one copy of the script per calculator.)
        Assert.Contains("Mortgage payments", html);
        Assert.Contains("Retirement savings", html);
        Assert.Equal(1, html.Split("window.__iproCalcWired = true").Length - 1);
    }

    // ---------------------------------------------------------------- W07-27

    [Theory]
    [InlineData(PublicSitePages.Modern)]
    [InlineData(PublicSitePages.Classic)]
    [InlineData(PublicSitePages.Editorial)]
    public async Task The_share_picture_never_comes_from_a_hidden_block(string design)
    {
        var site = PublicSitePages.Build(design);
        var home = site.Pages.Single(p => p.Slug == "home");
        var first = home.Blocks.OrderBy(b => b.SortOrder).First(b => !string.IsNullOrWhiteSpace(b.ImageUrl));
        first.ImageUrl = "retired-photo.png";
        first.IsVisible = false;

        var html = await PublicSitePages.RenderAsync(site.Model("home"));

        // The adviser hid that section: its photo is not the link-preview picture. (Before: it was og:image.)
        Assert.DoesNotContain("retired-photo.png", html);
        Assert.Contains("property=\"og:image\"", html);   // the next visible block's picture is
    }

    // ---------------------------------------------------------------- W07-29

    [Fact]
    public async Task The_website_form_keeps_a_visitors_phone_and_names_on_the_lead_not_on_a_contact_found_by_email()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var clientId = await BlankContactAsync(db, site.AgentId, "known-b20@example.com");

        var (url, _) = await PostLeadAsync(db, platform, site.Host, WebsiteLeadTypes.Contact, "known-b20@example.com",
            phone: TypedPhone, message: "Please call me.");
        Assert.Equal("/contact?submitted=contact", url);

        await AssertKeptOnTheLeadOnlyAsync(db, clientId, "known-b20@example.com");
    }

    [Fact]
    public async Task A_custom_form_keeps_a_visitors_phone_and_names_on_the_lead_not_on_a_contact_found_by_email()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var clientId = await BlankContactAsync(db, site.AgentId, "known-form-b20@example.com");
        var form = new WebsiteForm { AgentUserId = site.AgentId, Title = "Request a meeting", IsActive = true };
        db.Add(form);
        await db.SaveChangesAsync();
        var topic = new WebsiteFormField { WebsiteFormId = form.Id, FieldType = WebsiteFormFieldTypes.Text, Label = "Topic", IsRequired = false, SortOrder = 1 };
        db.Add(topic);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = Public(db, platform, site.Host);
        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
        var result = await controller.SubmitCustomForm(new WebsiteCustomFormViewModel
        {
            WebsiteFormId = form.Id, ReturnPath = "/meet",
            FirstName = "Dana", LastName = "Rivers", Email = "known-form-b20@example.com", Phone = TypedPhone, ConsentGiven = true,
            FormStartedAt = drawn, CaptchaToken = Captcha(platform, drawn), CaptchaAnswer = "7",
            Answers = new List<CustomAnswerInput> { new() { FieldId = topic.Id, Values = new List<string> { "Retirement" } } }
        });
        db.ChangeTracker.Clear();
        Assert.Equal($"/meet?submitted=form&formId={form.Id}", Assert.IsType<LocalRedirectResult>(result).Url);

        await AssertKeptOnTheLeadOnlyAsync(db, clientId, "known-form-b20@example.com");
    }

    [Fact]
    public async Task The_contact_form_on_the_advisers_own_website_keeps_a_visitors_phone_and_names_on_the_lead()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var clientId = await BlankContactAsync(db, site.AgentId, "known-own-b20@example.com");
        var key = await OwnFormKeyAsync(db, site.AgentId);

        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
        var view = Assert.IsType<ViewResult>(await Public(db, platform, "app.example.com").SubmitLeadForm(key, new LeadFormEmbedViewModel
        {
            FirstName = "Dana", LastName = "Rivers", Email = "known-own-b20@example.com", Phone = TypedPhone, Message = "Please call me.",
            ConsentGiven = true, FormStartedAt = drawn, CaptchaToken = Captcha(platform, drawn), CaptchaAnswer = "7"
        }));
        db.ChangeTracker.Clear();
        Assert.True(Assert.IsType<LeadFormEmbedViewModel>(view.Model).Sent);

        await AssertKeptOnTheLeadOnlyAsync(db, clientId, "known-own-b20@example.com");
    }

    // The contact the adviser made with only an address keeps its blank phone and names; the lead has what was typed.
    private static async Task AssertKeptOnTheLeadOnlyAsync(IPRODbContext db, int clientId, string email)
    {
        var contact = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
        Assert.Equal(string.Empty, contact.Phone);        // before: the visitor's phone
        Assert.Equal(string.Empty, contact.FirstName);    // before: the visitor's names
        Assert.Equal(string.Empty, contact.LastName);
        var lead = await db.WebsiteLeads.AsNoTracking().SingleAsync(l => l.Email == email);
        Assert.Equal(clientId, lead.ClientId);            // still linked to the contact, as before
        Assert.Equal(TypedPhone, lead.Phone);
        Assert.Equal("Dana", lead.FirstName);
        Assert.Equal("Rivers", lead.LastName);
    }

    // ---------------------------------------------------------------- harness

    private sealed class Platform
    {
        public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());
        public IDataProtectionProvider Keys { get; } = new EphemeralDataProtectionProvider();
        public TestEmailRecorder Email { get; } = new();
    }

    private sealed record SeededSite(int AgentId, int WebsiteId, string Host);

    // A published website on its own proven domain, as Batch18PublicSiteTests seeds one.
    private static async Task<SeededSite> SeedSiteAsync(IPRODbContext db)
    {
        var tag = Guid.NewGuid().ToString("N");
        var host = $"b20-{tag}"[..14] + ".example.com";
        var agent = new AgentUser
        {
            UserName = $"b20-{tag}"[..20], Email = $"b20-{tag}"[..14] + "@example.com",
            FirstName = "Dana", LastName = "Rivers", CompanyName = "Rivers Financial",
            DomainName = $"b20-{tag}"[..24], Country = "Canada", Province = "Ontario"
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

    // A contact the adviser added with only an email address.
    private static async Task<int> BlankContactAsync(IPRODbContext db, int agentId, string email)
    {
        var client = new Client { AgentUserId = agentId, FirstName = string.Empty, LastName = string.Empty, Email = email, Phone = string.Empty };
        db.Add(client);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return client.Id;
    }

    // The adviser keeps their own website: the key of the contact form placed on it.
    private static async Task<string> OwnFormKeyAsync(IPRODbContext db, int agentId)
    {
        await OwnWebsitePreference.ChooseAsync(db, agentId, "https://www.rivers-own.example.com");
        return (await OwnWebsitePreference.GetAsync(db, agentId))!.FormKey;
    }

    private static EmailConsentService Consent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static PublicWebsiteController Public(IPRODbContext db, Platform platform, string host)
    {
        db.ChangeTracker.Clear();   // another request
        var controller = new PublicWebsiteController(db, new Lock583.GrantAll(), platform.Email, NullLogger<PublicWebsiteController>.Instance,
            new ConfigurationBuilder().Build(), platform.Keys, null!, platform.Cache, Consent(db));
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        http.Request.Headers.UserAgent = Browser;
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.40");
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    private static string Captcha(Platform platform, long drawn) =>
        platform.Keys.CreateProtector("IPRO.Web.PublicWebsite.Captcha.v1").Protect($"7|{drawn}|{Guid.NewGuid():N}");

    // One post of a website's lead form from /contact. Answers where the visitor is sent, and the controller (its TempData).
    private static async Task<(string Url, PublicWebsiteController Controller)> PostLeadAsync(IPRODbContext db, Platform platform, string host,
        string type, string email, string phone = "", string message = "", long drawnSecondsAgo = 30, string answer = "7")
    {
        var controller = Public(db, platform, host);
        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - drawnSecondsAgo;
        var result = await controller.SubmitLead(new WebsiteLeadFormViewModel
        {
            SubmissionType = type, ReturnPath = "/contact",
            FirstName = "Dana", LastName = "Rivers", Email = email, Phone = phone, Message = message, ConsentGiven = true,
            FormStartedAt = drawn, CaptchaToken = Captcha(platform, drawn), CaptchaAnswer = answer
        });
        db.ChangeTracker.Clear();
        return (Assert.IsType<LocalRedirectResult>(result).Url, controller);
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
