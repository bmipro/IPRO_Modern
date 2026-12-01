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

    // TODO 696 (1): the unsubscribe wrote the WHOLE recipient row back as this request had read it, so a delivery
    // or open report that landed between the read and the save was written over. It writes its own three values.
    [Fact]
    public async Task A_delivery_report_that_lands_while_the_unsubscribe_is_handled_is_not_written_over()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (token, _) = await SeedNewsletterRecipientAsync(db);

        // What this request has read: the row as it was before the report.
        var read = await db.NewsLetterRecipients.SingleAsync(r => r.UnsubscribeToken == token);
        Assert.Null(read.DeliveredAt);

        // The provider's report lands through another connection.
        var delivered = new DateTime(2026, 11, 30, 14, 5, 0);
        await using (var other = testDb.CreateContext())
        {
            Assert.Equal(1, await other.NewsLetterRecipients.Where(r => r.UnsubscribeToken == token).ExecuteUpdateAsync(u => u
                .SetProperty(r => r.DeliveredAt, delivered)
                .SetProperty(r => r.OpenedAt, delivered.AddMinutes(2))));
        }

        Assert.IsType<ViewResult>(await NewController(db, "POST").UnsubscribeNow(token));

        db.ChangeTracker.Clear();
        var row = await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.UnsubscribeToken == token);
        Assert.Equal(NewsLetterRecipientStatus.Unsubscribed, row.Status);
        Assert.Equal("unsubscribe", row.LastEvent);
        Assert.Equal(delivered, row.DeliveredAt);
        Assert.Equal(delivered.AddMinutes(2), row.OpenedAt);

        // And the action itself no longer asks for the whole row to be written.
        var source = Read(@"src\IPRO.Web\Controllers\NewsletterController.cs");
        var start = source.IndexOf("public async Task<IActionResult> UnsubscribeNow(string token)", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task<IActionResult?> PreferencesPageAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "UnsubscribeNow or PreferencesPageAsync has moved");
        Assert.DoesNotContain("_uow.NewsLetterRecipients.Update(", source[start..end]);
    }

    // TODO 696 (2): a contact deleted more than 30 days ago leaves the row with a placeholder in place of the
    // address, and both pages printed it to the person as their address. They say "This address" then.
    [Fact]
    public async Task A_row_that_keeps_no_address_is_never_shown_its_placeholder()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (token, _) = await SeedNewsletterRecipientAsync(db);
        var newsletterId = await db.NewsLetterRecipients.AsNoTracking().Where(r => r.UnsubscribeToken == token).Select(r => r.NewsLetterId).SingleAsync();
        var forgotten = Guid.NewGuid().ToString("N");
        db.Add(new NewsLetterRecipient { NewsLetterId = newsletterId, Email = "deleted-123@deleted.invalid", RecipientName = "Deleted contact", UnsubscribeToken = forgotten });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // The page that asks.
        var asked = NewController(db, "GET");
        Assert.IsType<ViewResult>(await asked.Unsubscribe(forgotten));
        Assert.True((bool)asked.ViewBag.Ask);
        Assert.Equal(string.Empty, (string)asked.ViewBag.Email);
        Assert.Equal("Global Business Solution", (string)asked.ViewBag.Business);   // it still names who the email was from

        // The page after the button.
        var pressed = NewController(db, "POST", pressedByAPerson: true);
        Assert.IsType<ViewResult>(await pressed.UnsubscribeNow(forgotten));
        Assert.True((bool)pressed.ViewBag.Success);
        Assert.Equal(string.Empty, (string)pressed.ViewBag.Email);

        // The rule: a real address is shown as it is, a placeholder or nothing is not shown.
        Assert.Equal("bob@example.test", IPRO.Web.Controllers.NewsletterController.ShownAddress("  bob@example.test "));
        Assert.Equal(string.Empty, IPRO.Web.Controllers.NewsletterController.ShownAddress("deleted-9@DELETED.INVALID"));
        Assert.Equal(string.Empty, IPRO.Web.Controllers.NewsletterController.ShownAddress(null));
        Assert.Equal(string.Empty, IPRO.Web.Controllers.NewsletterController.ShownAddress("   "));

        // The page, drawn with what the two actions hand it: the question and the answer both say "This address"
        // when there is none to name. (The answer used to begin with nothing: " will no longer receive...".)
        const string sentence = "This address will no longer receive newsletters or other marketing emails from Global Business Solution.";
        var question = await DomainGuideScreens595Tests.RenderWebAsync<object?>("~/Views/Newsletter/Unsubscribe.cshtml", null,
            new Dictionary<string, object?> { ["Ask"] = true, ["Success"] = false, ["Email"] = (string)asked.ViewBag.Email, ["Business"] = "Global Business Solution" });
        Assert.Contains(sentence, question);
        var answer = await DomainGuideScreens595Tests.RenderWebAsync<object?>("~/Views/Newsletter/Unsubscribe.cshtml", null,
            new Dictionary<string, object?> { ["Success"] = true, ["Email"] = (string)pressed.ViewBag.Email, ["Business"] = "Global Business Solution" });
        Assert.Contains("You have been unsubscribed", answer);
        Assert.Contains(sentence, answer);
        Assert.DoesNotContain("deleted.invalid", question + answer);
    }

    // TODO 696 (4): the unsubscribe link of a series cancelled the enrolment whatever its state. A series that had
    // finished read "Cancelled" after the person pressed Unsubscribe in its last email, and one already stopped had
    // its date moved. Only an enrolment that could still send (active, or failed and open to a retry) is cancelled.
    [Fact]
    public async Task Unsubscribing_from_a_series_cancels_only_an_enrolment_that_could_still_send()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (_, seededClientId) = await SeedNewsletterRecipientAsync(db);
        var agentId = await db.Clients.AsNoTracking().Where(c => c.Id == seededClientId).Select(c => c.AgentUserId).SingleAsync();
        var campaign = new DripCampaign { AgentUserId = agentId, Name = "Welcome series", IsActive = true };
        db.Add(campaign);
        await db.SaveChangesAsync();
        var finishedAt = new DateTime(2026, 9, 1, 9, 0, 0);
        var stoppedAt = new DateTime(2026, 10, 1, 12, 0, 0);
        async Task<DripCampaignEnrollment> EnrolAsync(string tag, DripCampaignEnrollmentStatus status, DateTime? completedAt = null, DateTime? cancelledAt = null)
        {
            var person = new Client { AgentUserId = agentId, FirstName = tag, LastName = "Series", Email = $"{tag}-696@example.test", IsNewsletterSubscribed = true };
            db.Add(person);
            await db.SaveChangesAsync();
            var enrolment = new DripCampaignEnrollment
            {
                AgentUserId = agentId, DripCampaignId = campaign.Id, ClientId = person.Id, Status = status, NextStepIndex = 1,
                StartedAt = new DateTime(2026, 8, 1, 9, 0, 0), NextSendAt = new DateTime(2026, 12, 15, 9, 0, 0),
                CompletedAt = completedAt, CancelledAt = cancelledAt, UnsubscribeToken = Guid.NewGuid().ToString("N")
            };
            db.Add(enrolment);
            await db.SaveChangesAsync();
            return enrolment;
        }
        var finished = await EnrolAsync("finished", DripCampaignEnrollmentStatus.Completed, completedAt: finishedAt);
        var stopped = await EnrolAsync("stopped", DripCampaignEnrollmentStatus.Cancelled, cancelledAt: stoppedAt);
        var running = await EnrolAsync("running", DripCampaignEnrollmentStatus.Active);
        var failed = await EnrolAsync("failed", DripCampaignEnrollmentStatus.Failed);
        db.ChangeTracker.Clear();

        foreach (var enrolment in new[] { finished, stopped, running, failed })
        {
            var page = NewController(db, "POST");   // a mail provider's own one-click request: a plain page
            Assert.IsType<ViewResult>(await page.UnsubscribeNow(enrolment.UnsubscribeToken));
            Assert.True((bool)page.ViewBag.Success);
            Assert.Equal("series", (string)page.ViewBag.Channel);
            db.ChangeTracker.Clear();
        }

        Task<DripCampaignEnrollment> RowAsync(DripCampaignEnrollment enrolment) => db.DripCampaignEnrollments.AsNoTracking().SingleAsync(e => e.Id == enrolment.Id);
        var finishedRow = await RowAsync(finished);
        Assert.Equal(DripCampaignEnrollmentStatus.Completed, finishedRow.Status);   // it finished; it was not cancelled
        Assert.Null(finishedRow.CancelledAt);
        Assert.Equal(finishedAt, finishedRow.CompletedAt);
        var stoppedRow = await RowAsync(stopped);
        Assert.Equal(DripCampaignEnrollmentStatus.Cancelled, stoppedRow.Status);
        Assert.Equal(stoppedAt, stoppedRow.CancelledAt);                            // the day it was stopped, not today
        foreach (var couldStillSend in new[] { running, failed })
        {
            var row = await RowAsync(couldStillSend);
            Assert.Equal(DripCampaignEnrollmentStatus.Cancelled, row.Status);
            Assert.NotNull(row.CancelledAt);
            Assert.True(row.CancelledAt > stoppedAt);
        }

        // Whatever the enrolment's state, the person asked to stop hearing from this adviser, and that is kept.
        foreach (var enrolment in new[] { finished, stopped, running, failed })
        {
            var person = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == enrolment.ClientId);
            Assert.NotNull(person.EmailOptOutAt);
            Assert.Equal("drip-footer-link", person.EmailOptOutSource);
        }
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
