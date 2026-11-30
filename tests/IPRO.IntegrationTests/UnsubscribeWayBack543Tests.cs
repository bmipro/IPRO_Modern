using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 543 (2026-10-03). The owner, testing his own newsletter on the Amazon pilot, clicked its
// "Unsubscribe from future newsletters" link and then could not get back: "when i click back on
// unsbscibe it wont allow me to set it up like i did once before". That link's page confirmed the
// unsubscribe and offered nothing else, while every other client email links to the preferences page,
// which offers birthday and anniversary greetings only, or "Resubscribe to everything". He got back
// only through an older testimonial email's footer. His word on the fix: "go, fix it with the next push".
// A person's click on a newsletter's or a series' unsubscribe link now lands on that same page, after
// the unsubscribe has taken full effect; a mail provider's one-click POST keeps its plain 200.
//
// EML-1 (audit 2026-11-26): opening the link no longer unsubscribes by itself (mail gateways open every link in an
// incoming email). The page asks; the press of its one button is the unsubscribe, and then the person lands on the
// page with the way back, as 543 wanted.
public class UnsubscribeWayBack543Tests
{
    [Fact]
    public async Task Opening_the_link_changes_nothing_and_asks()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (token, clientId) = await SeedNewsletterRecipientAsync(db);

        var controller = NewController(db, "GET");
        var page = Assert.IsType<ViewResult>(await controller.Unsubscribe(token));   // a mail scanner's visit, or a person's

        Assert.True((bool)controller.ViewBag.Ask);
        Assert.Equal("Global Business Solution", (string)controller.ViewBag.Business);
        Assert.Null(page.ViewName);
        db.ChangeTracker.Clear();
        var client = await db.Clients.SingleAsync(c => c.Id == clientId);
        Assert.Null(client.EmailOptOutAt);                                       // still subscribed
        Assert.True(client.IsNewsletterSubscribed);
        Assert.NotEqual(NewsLetterRecipientStatus.Unsubscribed,
            (await db.NewsLetterRecipients.SingleAsync(r => r.UnsubscribeToken == token)).Status);

        // A link nobody sent asks nothing and changes nothing.
        var unknown = NewController(db, "GET");
        Assert.IsType<ViewResult>(await unknown.Unsubscribe("not-a-token"));
        Assert.Null((object?)unknown.ViewBag.Ask);
        Assert.False((bool)unknown.ViewBag.Success);
    }

    [Fact]
    public async Task Opening_the_link_when_already_unsubscribed_goes_to_the_page_with_the_way_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (token, clientId) = await SeedNewsletterRecipientAsync(db);
        await NewController(db, "POST").UnsubscribeNow(token);
        db.ChangeTracker.Clear();

        var redirect = Assert.IsType<RedirectResult>(await NewController(db, "GET").Unsubscribe(token));

        db.ChangeTracker.Clear();
        var client = await db.Clients.SingleAsync(c => c.Id == clientId);
        Assert.EndsWith($"/email-preferences?token={client.EmailPreferencesToken}", redirect.Url);
    }

    [Fact]
    public async Task A_person_who_unsubscribes_from_a_newsletter_lands_on_the_page_with_the_way_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (token, clientId) = await SeedNewsletterRecipientAsync(db);

        var result = await NewController(db, "POST", pressedByAPerson: true).UnsubscribeNow(token);

        var redirect = Assert.IsType<RedirectResult>(result);
        db.ChangeTracker.Clear();
        var client = await db.Clients.SingleAsync(c => c.Id == clientId);
        Assert.NotNull(client.EmailOptOutAt);                                   // the unsubscribe took full effect first
        Assert.Equal(EmailOptOutReason.Unsubscribed, EmailOptOut.ReasonOf(client));
        Assert.False(string.IsNullOrEmpty(client.EmailPreferencesToken));       // a token was made for the page
        Assert.EndsWith($"/email-preferences?token={client.EmailPreferencesToken}", redirect.Url);
        Assert.Equal(NewsLetterRecipientStatus.Unsubscribed,
            (await db.NewsLetterRecipients.SingleAsync(r => r.UnsubscribeToken == token)).Status);
    }

    [Fact]
    public async Task A_mail_providers_one_click_post_still_gets_a_plain_page()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (token, clientId) = await SeedNewsletterRecipientAsync(db);

        var result = await NewController(db, "POST").UnsubscribeNow(token);

        Assert.IsType<ViewResult>(result);
        db.ChangeTracker.Clear();
        Assert.NotNull((await db.Clients.SingleAsync(c => c.Id == clientId)).EmailOptOutAt);
    }

    // 683 (W05-05): the adviser deleted the contact (Recently Deleted keeps them 30 days), and the person then
    // pressed Unsubscribe in a newsletter they already had. The page said "you have been unsubscribed" and nothing
    // recorded it: the recipient row has no client any more. Restore the contact and they were mailed again.
    [Fact]
    public async Task An_unsubscribe_pressed_while_the_contact_is_deleted_is_kept_and_a_restore_brings_them_back_unsubscribed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (token, clientId) = await SeedNewsletterRecipientAsync(db);
        var contact = await db.Clients.AsNoTracking().Where(c => c.Id == clientId).Select(c => new { c.AgentUserId, c.Email }).SingleAsync();
        var agentId = contact.AgentUserId;

        // The adviser deletes the contact: the row of the newsletter they were sent stays, with no client.
        Assert.IsType<RedirectToActionResult>(await Clients(db, agentId).Delete(clientId));
        db.ChangeTracker.Clear();
        Assert.False(await db.Clients.AnyAsync(c => c.Id == clientId));
        Assert.Null((await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.UnsubscribeToken == token)).ClientId);
        Assert.False(await db.ContactEmailSuppressions.AnyAsync(s => s.AgentUserId == agentId));

        // The person presses the page's button.
        var page = NewController(db, "POST", pressedByAPerson: true);
        Assert.IsType<ViewResult>(await page.UnsubscribeNow(token));
        Assert.True((bool)page.ViewBag.Success);
        Assert.Equal("Global Business Solution", (string)page.ViewBag.Business);   // the page names who they unsubscribed from
        db.ChangeTracker.Clear();
        var kept = await db.ContactEmailSuppressions.AsNoTracking().SingleAsync(s => s.AgentUserId == agentId);
        Assert.Equal(ContactOptOuts.Hash(agentId, contact.Email), kept.EmailHash);
        Assert.Equal("newsletter-footer-link", kept.Source);
        Assert.Equal(NewsLetterRecipientStatus.Unsubscribed, (await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.UnsubscribeToken == token)).Status);

        // The adviser restores the contact: they come back unsubscribed, and the adviser is told so.
        var item = await db.ClientRecycleBinItems.AsNoTracking().SingleAsync(i => i.AgentUserId == agentId);
        var restoring = Clients(db, agentId);
        var restored = Assert.IsType<RedirectToActionResult>(await restoring.Restore(item.Id));
        Assert.Equal(nameof(IPRO.Web.Controllers.ClientsController.Details), restored.ActionName);
        Assert.EndsWith("so they are restored as unsubscribed.", (string)restoring.TempData["Success"]!);
        db.ChangeTracker.Clear();
        var back = await db.Clients.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId);
        Assert.NotNull(back.EmailOptOutAt);
        Assert.False(back.IsNewsletterSubscribed);
        Assert.Equal(EmailOptOutReason.Unsubscribed, EmailOptOut.ReasonOf(back));
    }

    // 683 (W05-05): a restore with nothing kept says nothing about unsubscribing, and the contact is as they were.
    [Fact]
    public async Task A_restored_contact_who_did_not_unsubscribe_comes_back_subscribed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (_, clientId) = await SeedNewsletterRecipientAsync(db);
        var agentId = await db.Clients.AsNoTracking().Where(c => c.Id == clientId).Select(c => c.AgentUserId).SingleAsync();

        Assert.IsType<RedirectToActionResult>(await Clients(db, agentId).Delete(clientId));
        db.ChangeTracker.Clear();
        var item = await db.ClientRecycleBinItems.AsNoTracking().SingleAsync(i => i.AgentUserId == agentId);
        var restoring = Clients(db, agentId);
        Assert.IsType<RedirectToActionResult>(await restoring.Restore(item.Id));

        Assert.Equal("Client restored, with their notes, follow-ups, documents and invoices.", (string)restoring.TempData["Success"]!);
        db.ChangeTracker.Clear();
        var back = await db.Clients.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId);
        Assert.Null(back.EmailOptOutAt);
        Assert.True(back.IsNewsletterSubscribed);
    }

    // 683 (W05-05): the address is remembered for the adviser, so the person added again (typed in, imported, or
    // signed up on the website) while the old contact is deleted is opted out by the same press.
    [Fact]
    public async Task An_unsubscribe_for_a_deleted_contact_reaches_the_contact_added_again_with_that_address()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (token, clientId) = await SeedNewsletterRecipientAsync(db);
        var contact = await db.Clients.AsNoTracking().Where(c => c.Id == clientId).Select(c => new { c.AgentUserId, c.Email }).SingleAsync();
        var agentId = contact.AgentUserId;
        Assert.NotNull(await ClientRecycleBin.DeleteToBinAsync(db, clientId));
        db.ChangeTracker.Clear();
        var addedAgain = new Client { AgentUserId = agentId, FirstName = "Bob", LastName = "Moore", Email = contact.Email, IsNewsletterSubscribed = true };
        db.Add(addedAgain);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // A mail provider's own one-click request this time: a plain page, and the same result.
        Assert.IsType<ViewResult>(await NewController(db, "POST").UnsubscribeNow(token));
        db.ChangeTracker.Clear();
        var row = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == addedAgain.Id);
        Assert.NotNull(row.EmailOptOutAt);
        Assert.Equal("newsletter-footer-link", row.EmailOptOutSource);
        Assert.False(row.IsNewsletterSubscribed);
        Assert.Equal(1, await db.ContactEmailSuppressions.CountAsync(s => s.AgentUserId == agentId));

        // Pressed again (the person, after their mail app): no error, still one kept row.
        Assert.IsType<ViewResult>(await NewController(db, "POST").UnsubscribeNow(token));
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.ContactEmailSuppressions.CountAsync(s => s.AgentUserId == agentId));

        // After the 30 days the row keeps no address: there is nothing to remember, and the page still answers.
        var newsletterId = await db.NewsLetterRecipients.AsNoTracking().Where(r => r.UnsubscribeToken == token).Select(r => r.NewsLetterId).SingleAsync();
        var forgotten = Guid.NewGuid().ToString("N");
        db.Add(new NewsLetterRecipient { NewsLetterId = newsletterId, Email = "deleted-9@deleted.invalid", RecipientName = "Deleted contact", UnsubscribeToken = forgotten });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var plain = NewController(db, "POST");
        Assert.IsType<ViewResult>(await plain.UnsubscribeNow(forgotten));
        Assert.True((bool)plain.ViewBag.Success);
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.ContactEmailSuppressions.CountAsync(s => s.AgentUserId == agentId));
    }

    [Fact]
    public void Both_unsubscribe_links_go_to_the_preferences_page_and_it_says_iPro()
    {
        var controller = Read(@"src\IPRO.Web\Controllers\NewsletterController.cs");
        Assert.Equal(3, Count(controller, "PreferencesPageAsync("));             // the newsletter, the series, and the helper itself
        // EML-1: the action that changes anything answers POST only; the GET is a separate action that asks.
        var lines = controller.Replace("\r\n", "\n");
        Assert.Contains("[AllowAnonymous, HttpGet]\n    public async Task<IActionResult> Unsubscribe(string token)", lines);
        Assert.Contains("[AllowAnonymous, HttpPost, ActionName(nameof(Unsubscribe)), IgnoreAntiforgeryToken]\n    public async Task<IActionResult> UnsubscribeNow(string token)", lines);
        var view = Read(@"src\IPRO.Web\Views\Newsletter\Unsubscribe.cshtml");
        Assert.Contains("<form method=\"post\" class=\"mb-0\">", view);
        Assert.Contains("<input type=\"hidden\" name=\"confirm\" value=\"1\" />", view);
        Assert.Contains("_consent.BuildPreferencesUrl(", controller);

        var page = Read(@"src\IPRO.Web\Views\EmailPreferences\Index.cshtml");
        Assert.Contains("Changed your mind? Resubscribe to everything", page);   // the way back the links now reach
        Assert.Contains("sent through iPro.", page);
        Assert.DoesNotContain("sent through IPRO", page);
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private static IPRO.Web.Controllers.NewsletterController NewController(IPRODbContext db, string method, bool pressedByAPerson = false)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:BaseUrl"] = "https://app.example.test"
        }).Build();
        var uow = new UnitOfWork(db);
        var consent = new EmailConsentService(db, config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var controller = new IPRO.Web.Controllers.NewsletterController(
            new NewsLetterService(uow, consent, db), null!, null!, uow, db, null!, null!, null!,
            new EmailDeliveryTracker(db, NullLogger<EmailDeliveryTracker>.Instance, consent),
            consent, config, NullLogger<IPRO.Web.Controllers.NewsletterController>.Instance);
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        if (pressedByAPerson)
        {
            // The page's button posts "confirm"; a mail provider's one-click POST does not.
            ctx.Request.ContentType = "application/x-www-form-urlencoded";
            ctx.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues> { ["confirm"] = "1" });
        }
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        return controller;
    }

    // 683 (W05-05): the adviser's Clients screen, for Delete and Restore.
    private static IPRO.Web.Controllers.ClientsController Clients(IPRODbContext db, int agentId)
    {
        var config = new ConfigurationBuilder().Build();
        var uow = new UnitOfWork(db);
        return Lock583.Prepare(new IPRO.Web.Controllers.ClientsController(new ClientService(uow, db), null!, uow, db, new Lock583.GrantAll(), null!, null!, null!,
                new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), config,
                new EmailConsentService(db, config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>())),
            Lock583.User(new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, agentId.ToString())));
    }

    private static async Task<(string Token, int ClientId)> SeedNewsletterRecipientAsync(IPRODbContext db)
    {
        var rule = new BillingRule { PackageName = ($"T543-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t543-{Guid.NewGuid():N}")[..20], Email = "agent543@example.test",
            FirstName = "Way", LastName = "Back", CompanyName = "Global Business Solution",
            DomainName = ($"t543-{Guid.NewGuid():N}")[..24], PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var client = new Client
        {
            AgentUserId = agent.Id, FirstName = "Bob", LastName = "Moore",
            Email = $"bob-{Guid.NewGuid():N}"[..16] + "@example.test", IsNewsletterSubscribed = true
        };
        db.Add(client);
        var newsletter = new NewsLetter { AgentUserId = agent.Id, Subject = "October", HtmlBody = "<p>x</p>" };
        db.Add(newsletter);
        await db.SaveChangesAsync();
        var token = Guid.NewGuid().ToString("N");
        db.Add(new NewsLetterRecipient
        {
            NewsLetterId = newsletter.Id, ClientId = client.Id, Email = client.Email,
            RecipientName = "Bob Moore", UnsubscribeToken = token
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (token, client.Id);
    }

    private static int Count(string source, string needle)
    {
        var count = 0;
        for (var at = source.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = source.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
