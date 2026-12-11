using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: batch 23, group B (public websites, sign-ups, tracking, invoices).
//   EML-10  decision 43: the Did You Know reply is the same for a new and a repeat address
//   EML-5   decision 42: past 30 confirmations an hour the visitor is told the email could not be sent
//   W06-13  a link followed in the first minute after the send is not a click (nor an open)
//   W02-21  opening the invoice page records no view; the page's own script does
//   W07-15  the website visitor hash is keyed with a server secret
//   W07-13  the media proxy's path checks are run by tests
//   TODO 735 (7)  a vote arriving between the poll edit's first check and the delete
public class Batch23PublicTests
{
    private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
    private const string TrackingKey = "unit-test-signing-key-b23";

    // ---------------------------------------------------------------- EML-10 (decision 43)

    // Decision 43 (2026-12-06): an address that had the articles already got "q=0" and read "your details are with
    // the adviser", a new address "q=1" and the usual sentence: anyone could learn who was on the adviser's list.
    [Fact]
    public async Task A_new_and_a_repeat_address_read_the_same_reply_and_nothing_more_is_queued()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var block = await SeedTipsAsync(db, site);
        var now = DateTime.UtcNow;

        // Someone who confirmed with this adviser a month ago: their articles go without an email to press.
        var knownId = await ClientAsync(db, site.AgentId, "known-b23@example.com");
        var known = await db.Clients.SingleAsync(c => c.Id == knownId);
        var earlier = await SignupConfirmations.RequestAsync(db, known, EmailSignupKinds.Newsletter, site.Host, now.AddDays(-30));
        await SignupConfirmations.ConfirmAsync(db, Consent(db), (await SignupConfirmations.FindAsync(db, earlier, now.AddDays(-30)))!, now.AddDays(-30));
        db.ChangeTracker.Clear();

        Task<Answer> AskAsync(string email) =>
            SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.DidYouKnow, email, page: "/tips", didYouKnowBlockId: block);

        var first = await AskAsync("known-b23@example.com");
        Assert.Equal("/tips?submitted=didyouknow&q=1", first.Url);
        Assert.Equal(1, await db.DidYouKnowEmailQueueItems.CountAsync(q => q.ClientId == knownId));

        // Ten minutes later (not a repeat inside five) the same address asks again: everything is queued already.
        await db.WebsiteLeads.ExecuteUpdateAsync(u => u.SetProperty(l => l.CreatedAt, now.AddMinutes(-10)));
        var again = await AskAsync("known-b23@example.com");
        // And a stranger's address, never seen before.
        var fresh = await AskAsync("fresh-b23@example.com");

        // One reply for both. (Before: "q=0" for the address that had them already.)
        Assert.Equal(fresh.Url, again.Url);
        Assert.Equal("/tips?submitted=didyouknow&q=1", again.Url);
        Assert.Null(again.Note);
        // What is queued is as it was: nothing more for the known address, one held article for the new one.
        Assert.Equal(1, await db.DidYouKnowEmailQueueItems.CountAsync(q => q.ClientId == knownId));
        var freshId = await db.Clients.Where(c => c.Email == "fresh-b23@example.com").Select(c => c.Id).SingleAsync();
        Assert.Equal(new[] { DidYouKnowQueueStatuses.AwaitingConfirmation },
            (await db.DidYouKnowEmailQueueItems.AsNoTracking().Where(q => q.ClientId == freshId).Select(q => q.Status).ToListAsync()).ToArray());
    }

    // ---------------------------------------------------------------- EML-5 (decision 42)

    [Fact]
    public async Task Past_thirty_confirmations_an_hour_a_newsletter_visitor_is_told_to_try_again_in_an_hour()
    {
        Assert.Equal("We couldn't send your confirmation email right now. Please try again in an hour.", PublicWebsiteController.ConfirmationEmailLaterMessage);
        Assert.Equal(30, SignupConfirmations.MaxPerAdviserPerHour);
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        await UseUpTheHourAsync(db, site);

        // The thirty-first sign-up of the hour. (Before: "/?submitted=newsletter", "check your email", and no email.)
        var late = await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "late-b23@example.com");
        Assert.Equal("/", late.Url);
        Assert.NotNull(late.Note);
        Assert.Contains(PublicWebsiteController.ConfirmationEmailLaterMessage, Unescaped(late.Note));   // the note is JSON: its apostrophe is escaped
        Assert.Empty(platform.ConfirmationsTo());
        // The limit stays and nothing is queued for later: still thirty, and the lead is kept for the adviser.
        Assert.Equal(SignupConfirmations.MaxPerAdviserPerHour, await db.EmailSignupConfirmations.CountAsync());
        Assert.True(await db.WebsiteLeads.AnyAsync(l => l.Email == "late-b23@example.com"));
        Assert.False(await db.Clients.Where(c => c.Email == "late-b23@example.com").Select(c => c.IsNewsletterSubscribed).SingleAsync());

        // An hour on, the same person tries again: the email goes and the page says to check it.
        await db.EmailSignupConfirmations.ExecuteUpdateAsync(u => u.SetProperty(c => c.CreatedAt, DateTime.UtcNow.AddHours(-2)));
        await db.WebsiteLeads.ExecuteUpdateAsync(u => u.SetProperty(l => l.CreatedAt, DateTime.UtcNow.AddHours(-1)));
        var retried = await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "late-b23@example.com");
        Assert.Equal("/?submitted=newsletter", retried.Url);
        Assert.Null(retried.Note);
        Assert.Equal(new[] { "late-b23@example.com" }, platform.ConfirmationsTo().ToArray());
    }

    [Fact]
    public async Task Past_thirty_confirmations_an_hour_a_did_you_know_visitor_is_told_too_and_the_articles_stay_held()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var block = await SeedTipsAsync(db, site);
        await UseUpTheHourAsync(db, site);

        var late = await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.DidYouKnow, "reader-b23@example.com", page: "/tips", didYouKnowBlockId: block);
        Assert.Equal("/tips", late.Url);
        Assert.NotNull(late.Note);
        Assert.Contains(PublicWebsiteController.ConfirmationEmailLaterMessage, Unescaped(late.Note));   // the note is JSON: its apostrophe is escaped
        Assert.Empty(platform.ConfirmationsTo());
        // What is recorded behind it is as before: the article waits for their click.
        var readerId = await db.Clients.Where(c => c.Email == "reader-b23@example.com").Select(c => c.Id).SingleAsync();
        Assert.Equal(new[] { DidYouKnowQueueStatuses.AwaitingConfirmation },
            (await db.DidYouKnowEmailQueueItems.AsNoTracking().Where(q => q.ClientId == readerId).Select(q => q.Status).ToListAsync()).ToArray());
    }

    // ---------------------------------------------------------------- W06-13

    [Fact]
    public async Task A_link_followed_on_arrival_opens_its_page_and_records_no_click_and_no_open()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (recipientId, token) = await SeedCardAsync(db, sentSecondsAgo: 2);
        const string target = "https://www.example.com/news";

        var result = Assert.IsType<RedirectResult>(await Tracking(db).Click("ecard", token, target, EmailTrackingLinks.Sign("ecard", token, target, TrackingKey)));
        Assert.Equal(target, result.Url);
        db.ChangeTracker.Clear();
        var row = await db.ECardRecipients.AsNoTracking().SingleAsync(r => r.Id == recipientId);
        // (Before: ClickedAt and OpenedAt both stamped two seconds after the send.)
        Assert.Null(row.ClickedAt);
        Assert.Null(row.OpenedAt);
    }

    // ---------------------------------------------------------------- W02-21

    [Fact]
    public async Task Opening_the_invoice_page_records_no_view_and_the_pages_own_script_does()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agent = new AgentUser
        {
            UserName = $"b23inv-{Guid.NewGuid():N}"[..20], Email = $"b23inv-{Guid.NewGuid():N}"[..14] + "@example.com",
            FirstName = "Pat", LastName = "Sample", DomainName = $"b23inv-{Guid.NewGuid():N}"[..24], Country = "Canada", Province = "Ontario"
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var client = new Client { AgentUserId = agent.Id, FirstName = "Ava", LastName = "Chen", Email = "ava-b23@example.com" };
        db.Add(client);
        await db.SaveChangesAsync();
        var invoice = new ClientInvoice
        {
            AgentUserId = agent.Id, ClientId = client.Id,
            DocumentType = ClientInvoiceDocumentType.Invoice, Status = ClientInvoiceStatus.Sent,
            DocumentNumber = "INV-B23", Total = 100m, Currency = "CAD", ViewToken = Guid.NewGuid().ToString("N"),
            DueDate = DateTime.UtcNow.Date.AddDays(15), SentAt = DateTime.UtcNow.AddMinutes(-1)
        };
        db.ClientInvoices.Add(invoice);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        ClientDocumentController Document() =>
            new(db) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) } } };

        // A mail gateway fetches the link: the page is served, and nothing is recorded. (Before: viewed, count 1.)
        Assert.IsType<ViewResult>(await Document().Show(invoice.ViewToken));
        db.ChangeTracker.Clear();
        var afterGet = await db.ClientInvoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        Assert.Null(afterGet.FirstViewedAt);
        Assert.Equal(0, afterGet.ViewCount);

        // The page loaded in a browser: its script posts, and the view is recorded.
        Assert.IsType<NoContentResult>(await Document().Seen(invoice.ViewToken));
        db.ChangeTracker.Clear();
        var afterScript = await db.ClientInvoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        Assert.NotNull(afterScript.FirstViewedAt);
        Assert.Equal(1, afterScript.ViewCount);

        // A token that matches nothing answers the same and records nothing.
        Assert.IsType<NoContentResult>(await Document().Seen("no-such-token"));

        // The page carries the script that does it (the client's view only, inside the document before </body>).
        var page = Lock583.Read(@"src\IPRO.Web\Views\ClientInvoices\_ClientInvoiceDocument.cshtml");
        Assert.Contains("fetch('/invoice/@Uri.EscapeDataString(Model.ViewToken)/seen', { method: 'POST'", page);
    }

    // ---------------------------------------------------------------- W07-15

    [Fact]
    public void The_visitor_hash_is_keyed_with_a_secret_the_database_does_not_hold()
    {
        const string month = "2026-12";
        string Plain(string ip) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"7|{month}|{ip}|{Browser}")));

        var keyed = PublicWebsiteController.VisitorHashFor("secret-one", 7, month, "203.0.113.20", Browser);
        Assert.Equal(64, keyed.Length);
        // Not the plain hash anyone can rebuild by trying every address. (Before: it was exactly that.)
        Assert.NotEqual(Plain("203.0.113.20"), keyed);
        // The same visitor that month is the same hash; another secret gives another.
        Assert.Equal(keyed, PublicWebsiteController.VisitorHashFor("secret-one", 7, month, "203.0.113.20", Browser));
        Assert.NotEqual(keyed, PublicWebsiteController.VisitorHashFor("secret-two", 7, month, "203.0.113.20", Browser));
        Assert.NotEqual(keyed, PublicWebsiteController.VisitorHashFor("secret-one", 7, month, "203.0.113.21", Browser));
        // With no secret at all (a local run) it is the plain hash, as before.
        Assert.Equal(Plain("203.0.113.20"), PublicWebsiteController.VisitorHashFor(null, 7, month, "203.0.113.20", Browser));

        // The secret: its own setting, else none (X04-05, batch 32: it no longer borrows the link-signing secret).
        IConfiguration Config(params (string Key, string Value)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();
        Assert.Equal("own", PublicWebsiteController.VisitorHashKey(Config(("Analytics:VisitorHashKey", "own"), ("Email:TrackingSigningKey", "links"))));
        Assert.Null(PublicWebsiteController.VisitorHashKey(Config(("Email:TrackingSigningKey", "links"), ("Email:AzureEventWebhookSecret", "hook"))));
        Assert.Null(PublicWebsiteController.VisitorHashKey(Config()));
    }

    [Fact]
    public async Task A_page_view_is_recorded_under_the_keyed_hash()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        db.Add(new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "About", Slug = "about", NavigationLabel = "About", IsPublished = true, SortOrder = 1 });
        db.Add(new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "Home", Slug = "home", NavigationLabel = "Home", IsHomePage = true, IsPublished = true, SortOrder = 0 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var queue = new KeptViews();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Analytics:VisitorHashKey"] = "site-secret-b23" }).Build();

        var month = DateTime.UtcNow.ToString("yyyy-MM");
        Assert.IsType<ViewResult>(await Public(db, new Platform(), site.Host, queue, configuration: config).Page("about"));
        var view = Assert.Single(queue.Views);
        Assert.Equal(PublicWebsiteController.VisitorHashFor("site-secret-b23", site.WebsiteId, month, "203.0.113.20", Browser), view.VisitorHash);
        Assert.NotEqual(PublicWebsiteController.VisitorHashFor(null, site.WebsiteId, month, "203.0.113.20", Browser), view.VisitorHash);
    }

    // ---------------------------------------------------------------- W07-13

    [Theory]
    [InlineData("photos\\x.png")]                              // a backslash, which some storage layers take for a slash
    [InlineData("..\\agent-documents\\x.pdf")]
    [InlineData("%25252e%25252e/agent-documents/x.pdf")]       // ".." under three layers of encoding
    [InlineData("%2Fagent-documents%2Fx.pdf")]                 // an encoded leading slash
    [InlineData("a/./b.png")]
    public async Task A_proxied_path_with_a_backslash_or_a_deeply_hidden_step_is_refused_before_storage_is_asked(string path)
    {
        var blobs = new RecordingPictures();
        Assert.IsType<NotFoundResult>(await Media(blobs).Get("agent-logos", path));
        Assert.Empty(blobs.Asked);
    }

    [Theory]
    [InlineData("agent-documents")]
    [InlineData("client-documents")]
    [InlineData("")]
    public async Task A_container_that_is_not_public_is_not_found(string container)
    {
        var blobs = new RecordingPictures();
        Assert.IsType<NotFoundResult>(await Media(blobs).Get(container, "x.png"));
        Assert.Empty(blobs.Asked);
    }

    [Fact]
    public async Task An_address_that_storage_resolves_into_another_container_is_refused()
    {
        // A storage layer that files the name somewhere else (as a diverging ParseBlobUrl would): the final check
        // compares the container the address really names.
        var blobs = new RecordingPictures { FileUnder = "agent-photos" };
        Assert.IsType<NotFoundResult>(await Media(blobs).Get("agent-logos", "x.png"));
        Assert.Empty(blobs.Asked);
    }

    [Fact]
    public async Task A_normal_picture_name_is_served()
    {
        var blobs = new RecordingPictures();
        Assert.IsType<FileStreamResult>(await Media(blobs).Get("website-media", "0a1b_report..final.png"));
        Assert.Single(blobs.Asked);
    }

    // ---------------------------------------------------------------- TODO 735 (7): W03-14's re-check

    // W03-14 (batch 22): a poll edit checks for votes, then holds the poll's row and checks again before it deletes the
    // questions. The test of batch 22 seeds the vote before the edit, so the first check alone already caught it. Here
    // the vote lands after the first check, just as the edit takes the poll's row: only the second check sees it.
    [Fact]
    public async Task A_vote_that_lands_after_the_first_check_still_stops_the_edit()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b23poll", "b23poll@example.com");
        var (surveyId, questionId) = await SeedPollAsync(testDb, agentId);

        string connection;
        await using (var probe = testDb.CreateContext()) connection = probe.Database.GetConnectionString()!;
        var voteOnHold = new VoteWhenThePollIsHeld(testDb, surveyId);
        var options = new DbContextOptionsBuilder<IPRODbContext>()
            .UseMySql(connection, new MySqlServerVersion(new Version(8, 0, 36)))
            .AddInterceptors(voteOnHold)
            .Options;

        await using (var db = new IPRODbContext(options))
        {
            var controller = Polls(db, agentId);
            var result = await controller.Edit(new PollSurveyBuilderViewModel
            {
                Id = surveyId, Title = "Renamed poll", Subject = "One question", IntroText = "A quick one.",
                Questions = new List<PollQuestionInput> { new() { Text = "First new question", Options = new List<string> { "Yes", "No" } } }
            });
            Assert.True(voteOnHold.Voted, "the vote was cast while the edit held the poll");
            Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(result).ActionName);
            Assert.Equal(PollsController.LockedByVotes, controller.TempData["Error"]);
        }

        // The questions the vote was cast on are still there, and so is the vote.
        await using var check = testDb.CreateContext();
        Assert.Equal(new[] { "Which month suits you?" },
            await check.PollQuestions.AsNoTracking().Where(q => q.PollSurveyId == surveyId).Select(q => q.Text).ToListAsync());
        Assert.Equal(2, await check.PollOptions.AsNoTracking().CountAsync(o => o.PollQuestionId == questionId));
        Assert.Equal("Best month for a review?", await check.PollSurveys.AsNoTracking().Where(s => s.Id == surveyId).Select(s => s.Title).SingleAsync());
        Assert.Equal(1, await check.PollRecipients.AsNoTracking().CountAsync(r => r.PollSurveyId == surveyId && r.Status == PollRecipientStatus.Responded));
    }

    // ---------------------------------------------------------------- review fixes (batch 23)

    // BE-1: the visitor refused for the hour presses Send again at once: a repeat inside five minutes read "check your email".
    [Fact]
    public async Task Sent_again_at_once_after_the_hours_refusal_the_newsletter_form_still_says_so()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        await UseUpTheHourAsync(db, site);

        var late = await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "again-b23@example.com");
        Assert.Contains(PublicWebsiteController.ConfirmationEmailLaterMessage, Unescaped(late.Note));
        var again = await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "again-b23@example.com");
        Assert.Equal("/", again.Url);   // (Before: "/?submitted=newsletter", and no email.)
        Assert.Contains(PublicWebsiteController.ConfirmationEmailLaterMessage, Unescaped(again.Note));
        Assert.Empty(platform.ConfirmationsTo());
        Assert.Equal(1, await db.WebsiteLeads.CountAsync(l => l.Email == "again-b23@example.com"));
    }

    // BE-2: while the hour is used up, an address on the list (subscribed, or with a confirmation waiting) read "check
    // your email" and a new one the refusal, which told anyone who was on the adviser's list.
    [Fact]
    public async Task While_the_hour_is_used_up_a_known_address_reads_the_same_refusal_as_a_new_one()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var listedId = await ClientAsync(db, site.AgentId, "listed-b23@example.com");
        await db.Clients.Where(c => c.Id == listedId).ExecuteUpdateAsync(u => u.SetProperty(c => c.IsNewsletterSubscribed, true));
        var waitingId = await ClientAsync(db, site.AgentId, "waiting-b23@example.com");
        Assert.NotNull(await SignupConfirmations.RequestAsync(db, await db.Clients.SingleAsync(c => c.Id == waitingId), EmailSignupKinds.Newsletter, site.Host, DateTime.UtcNow));
        var bouncedId = await ClientAsync(db, site.AgentId, "bounced-b23@example.com");
        await db.Clients.Where(c => c.Id == bouncedId).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.EmailOptOutAt, DateTime.UtcNow.AddDays(-3)).SetProperty(c => c.EmailOptOutSource, "provider:bounced"));
        db.ChangeTracker.Clear();
        await UseUpTheHourAsync(db, site);

        // The service answers the hour first, whoever the address is.
        foreach (var id in new[] { waitingId, bouncedId })
        {
            var client = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == id);
            Assert.Equal(SignupConfirmations.Refusal.HourlyAllowanceUsed,
                (await SignupConfirmations.RequestWithReasonAsync(db, client, EmailSignupKinds.Newsletter, site.Host, DateTime.UtcNow)).Refusal);
        }

        foreach (var email in new[] { "new-b23@example.com", "listed-b23@example.com", "waiting-b23@example.com", "bounced-b23@example.com" })
        {
            var answer = await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, email);
            Assert.Equal("/", answer.Url);
            Assert.Contains(PublicWebsiteController.ConfirmationEmailLaterMessage, Unescaped(answer.Note));
        }
        Assert.Empty(platform.ConfirmationsTo());
    }

    // BE-3: the contact's history said "a confirmation email was sent" when the hour had refused it.
    [Fact]
    public async Task The_contacts_history_says_no_confirmation_went_when_the_hour_refused_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        await UseUpTheHourAsync(db, site);

        await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "history-b23@example.com");
        var clientId = await db.Clients.Where(c => c.Email == "history-b23@example.com").Select(c => c.Id).SingleAsync();
        var history = await db.ClientComments.AsNoTracking().Where(c => c.ClientId == clientId).Select(c => c.Comment).ToListAsync();
        Assert.Contains(history, note => note.Contains("no confirmation email was sent, because the website's confirmation emails for this hour were used up"));
        Assert.DoesNotContain(history, note => note.Contains("a confirmation email was sent, and they are subscribed"));
    }

    // BE-6: the page's script, run by a mail gateway as the email arrives, counted a view; and the post had no limit.
    [Fact]
    public async Task An_invoice_page_seen_in_the_first_minute_after_sending_is_not_a_view_and_the_post_is_limited()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agent = new AgentUser
        {
            UserName = $"b23sn-{Guid.NewGuid():N}"[..20], Email = $"b23sn-{Guid.NewGuid():N}"[..14] + "@example.com",
            FirstName = "Pat", LastName = "Sample", DomainName = $"b23sn-{Guid.NewGuid():N}"[..24], Country = "Canada", Province = "Ontario"
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var client = new Client { AgentUserId = agent.Id, FirstName = "Ava", LastName = "Chen", Email = "ava-sn-b23@example.com" };
        db.Add(client);
        await db.SaveChangesAsync();
        var invoice = new ClientInvoice
        {
            AgentUserId = agent.Id, ClientId = client.Id,
            DocumentType = ClientInvoiceDocumentType.Invoice, Status = ClientInvoiceStatus.Sent,
            DocumentNumber = "INV-B23-SN", Total = 100m, Currency = "CAD", ViewToken = Guid.NewGuid().ToString("N"),
            DueDate = DateTime.UtcNow.Date.AddDays(15), SentAt = DateTime.UtcNow.AddSeconds(-3)
        };
        db.ClientInvoices.Add(invoice);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = new ClientDocumentController(db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) } }
        };
        Assert.IsType<NoContentResult>(await controller.Seen(invoice.ViewToken));
        db.ChangeTracker.Clear();
        var row = await db.ClientInvoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        Assert.Null(row.FirstViewedAt);   // (Before: viewed three seconds after it was sent.)
        Assert.Equal(0, row.ViewCount);
        Assert.False(ClientDocumentController.OnArrival(DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow));

        var seen = typeof(ClientDocumentController).GetMethod(nameof(ClientDocumentController.Seen))!;
        var limit = Assert.Single(seen.GetCustomAttributes(typeof(Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute), false));
        Assert.Equal(EndpointRateLimits.PollVote, ((Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute)limit).PolicyName);
    }

    // ---------------------------------------------------------------- harness

    // One platform: the websites of several advisers share its memory, its keys and its email service.
    private sealed class Platform
    {
        public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());
        public IDataProtectionProvider Keys { get; } = new EphemeralDataProtectionProvider();
        public TestEmailRecorder Email { get; } = new();

        public List<string> ConfirmationsTo() => Email.Sent
            .Where(m => m.Tags != null && m.Tags.TryGetValue("ipro_entity", out var entity) && entity == "signup_confirmation")
            .Select(m => m.To)
            .ToList();
    }

    private sealed record SeededSite(int AgentId, int WebsiteId, string Host);

    // Where the visitor is sent, and the note a turned-down form carries (null when the form was taken).
    private sealed record Answer(string Url, string? Note);

    private sealed class KeptViews : IPageViewQueue
    {
        public List<WebsitePageView> Views { get; } = new();

        public bool TryQueue(WebsitePageView view)
        {
            Views.Add(view);
            return true;
        }
    }

    private static async Task<SeededSite> SeedSiteAsync(IPRODbContext db)
    {
        var tag = Guid.NewGuid().ToString("N");
        var host = $"b23-{tag}"[..14] + ".example.com";
        var agent = new AgentUser
        {
            UserName = $"b23-{tag}"[..20], Email = $"b23-{tag}"[..14] + "@example.com",
            FirstName = "Dana", LastName = "Rivers", CompanyName = "Rivers Financial",
            DomainName = $"b23-{tag}"[..24], Country = "Canada", Province = "Ontario"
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

    // A published "tips" page with a visible Did You Know block of one published article. Answers the block's id.
    private static async Task<int> SeedTipsAsync(IPRODbContext db, SeededSite site)
    {
        var page = new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "Tips", Slug = "tips", NavigationLabel = "Tips", IsPublished = true };
        var article = new Article { AgentUserId = site.AgentId, Title = "Tip 1", Content = "<p>A tip.</p>", IsPublished = true };
        db.AddRange(page, article);
        await db.SaveChangesAsync();
        var block = new WebsiteContentBlock
        {
            WebsitePageId = page.Id, BlockType = WebsiteBlockTypes.DidYouKnow, Heading = "Did you know?", IsVisible = true,
            SettingsJson = new WebsiteDidYouKnowSettings { ArticleIds = new List<int> { article.Id } }.ToJson()
        };
        db.Add(block);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return block.Id;
    }

    // The adviser's thirty confirmation emails of this hour, already issued for another contact.
    private static async Task UseUpTheHourAsync(IPRODbContext db, SeededSite site)
    {
        var otherId = await ClientAsync(db, site.AgentId, "earlier-b23@example.com");
        for (var n = 0; n < SignupConfirmations.MaxPerAdviserPerHour; n++)
        {
            db.EmailSignupConfirmations.Add(new EmailSignupConfirmation
            {
                AgentUserId = site.AgentId, ClientId = otherId, Kind = EmailSignupKinds.Newsletter,
                TokenHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                SentToHash = SignupConfirmations.AddressKey("earlier-b23@example.com"), SourceDomain = site.Host,
                CreatedAt = DateTime.UtcNow.AddMinutes(-10), ExpiresAt = DateTime.UtcNow.AddDays(SignupConfirmations.LinkDays)
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task<int> ClientAsync(IPRODbContext db, int agentId, string email)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Re", LastName = "Cipient", Email = email, Country = "Canada" };
        db.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
    }

    private static EmailConsentService Consent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static PublicWebsiteController Public(IPRODbContext db, Platform platform, string host, IPageViewQueue? queue = null,
        string visitor = "203.0.113.20", IConfiguration? configuration = null)
    {
        db.ChangeTracker.Clear();   // another request
        var controller = new PublicWebsiteController(db, new Lock583.GrantAll(), platform.Email, NullLogger<PublicWebsiteController>.Instance,
            configuration ?? new ConfigurationBuilder().Build(), platform.Keys, null!, platform.Cache, Consent(db), queue);
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        http.Request.Headers.UserAgent = Browser;
        http.Connection.RemoteIpAddress = IPAddress.Parse(visitor);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    // One post of a website's lead form from `visitor`, the security question answered right.
    private static async Task<Answer> SubmitAsync(IPRODbContext db, Platform platform, string host, string type, string email,
        string visitor = "203.0.113.10", string page = "/", int? didYouKnowBlockId = null)
    {
        var controller = Public(db, platform, host, visitor: visitor);
        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
        var result = await controller.SubmitLead(new WebsiteLeadFormViewModel
        {
            SubmissionType = type, ReturnPath = page,
            FirstName = "Dana", LastName = "Rivers", Email = email, ConsentGiven = true,
            DidYouKnowBlockId = didYouKnowBlockId,
            FormStartedAt = drawn,
            CaptchaToken = platform.Keys.CreateProtector("IPRO.Web.PublicWebsite.Captcha.v1").Protect($"7|{drawn}|{Guid.NewGuid():N}"),
            CaptchaAnswer = "7"
        });
        db.ChangeTracker.Clear();   // the next post is another request
        return new Answer(Assert.IsType<LocalRedirectResult>(result).Url, controller.TempData[PublicFormRetry.NoteKey] as string);
    }

    private static EmailTrackingController Tracking(IPRODbContext db)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Email:TrackingSigningKey"] = TrackingKey })
            .Build();
        var consent = new EmailConsentService(db, config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        return new EmailTrackingController(
            db,
            new NewsLetterService(new UnitOfWork(db), consent, db),
            new EmailDeliveryTracker(db, NullLogger<EmailDeliveryTracker>.Instance, consent),
            config,
            NullLogger<EmailTrackingController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = TestEmailRecorder.PlatformRequest() }
        };
    }

    private static async Task<(int RecipientId, string Token)> SeedCardAsync(IPRODbContext db, int sentSecondsAgo)
    {
        var agent = new AgentUser
        {
            UserName = $"b23c-{Guid.NewGuid():N}"[..20], Email = "agent-b23@example.com",
            FirstName = "Arrival", LastName = "Check", DomainName = $"b23c-{Guid.NewGuid():N}"[..24]
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var client = new Client { AgentUserId = agent.Id, FirstName = "Bo", LastName = "Lane", Email = "bo-b23@example.com" };
        db.Add(client);
        var card = new ECard { AgentUserId = agent.Id, Occasion = "simple-birthday", Subject = "Happy Birthday" };
        db.Add(card);
        await db.SaveChangesAsync();
        var token = Guid.NewGuid().ToString("N");
        var recipient = new ECardRecipient
        {
            ECardId = card.Id, ClientId = client.Id, Email = client.Email, RecipientName = "Bo Lane",
            Status = ECardRecipientStatuses.Sent, SentAt = DateTime.UtcNow.AddSeconds(-sentSecondsAgo), TrackingToken = token
        };
        db.Add(recipient);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (recipient.Id, token);
    }

    private static MediaController Media(IBlobStorageService blobs) =>
        new(blobs, NullLogger<MediaController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    // Storage that keeps every address it was asked for and answers each with a small picture. Its addresses are built
    // as the real service builds them, under FileUnder when it is set (a storage layer that diverges).
    private sealed class RecordingPictures : IBlobStorageService
    {
        public string? FileUnder { get; init; }
        public List<string> Asked { get; } = new();
        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(false);
        public Task<Stream?> DownloadAsync(string blobUrl)
        {
            Asked.Add(blobUrl);
            return Task.FromResult<Stream?>(new MemoryStream(new byte[] { 1, 2, 3 }));
        }
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://pictures.blob.core.windows.net/{FileUnder ?? containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    private static async Task<(int SurveyId, int QuestionId)> SeedPollAsync(TestDatabase testDb, int agentId)
    {
        await using var db = testDb.CreateContext();
        var survey = new PollSurvey { AgentUserId = agentId, Title = "Best month for a review?", Subject = "Quick question", IntroText = "A quick one.", Status = PollSurveyStatus.Draft };
        db.Add(survey);
        await db.SaveChangesAsync();
        var question = new PollQuestion { PollSurveyId = survey.Id, Text = "Which month suits you?", SortOrder = 0 };
        db.Add(question);
        await db.SaveChangesAsync();
        db.Add(new PollOption { PollQuestionId = question.Id, Text = "March", SortOrder = 0 });
        db.Add(new PollOption { PollQuestionId = question.Id, Text = "April", SortOrder = 1 });
        await db.SaveChangesAsync();
        return (survey.Id, question.Id);
    }

    private static PollsController Polls(IPRODbContext db, int agentId)
    {
        var consent = new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var dispatcher = new PollDispatcher(db, new TestEmailRecorder(), consent, Lock583.Config, NullLogger<PollDispatcher>.Instance);
        return Lock583.Prepare(new PollsController(db, new ClientService(new UnitOfWork(db), db), new Lock583.GrantAll(), dispatcher, consent),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
    }

    // A website vote cast from another connection the moment the edit takes the poll's row (its UPDATE of
    // PollSurveys), after the edit's first check for votes and before its second.
    private sealed class VoteWhenThePollIsHeld : DbCommandInterceptor
    {
        private readonly TestDatabase _testDb;
        private readonly int _surveyId;

        public VoteWhenThePollIsHeld(TestDatabase testDb, int surveyId)
        {
            _testDb = testDb;
            _surveyId = surveyId;
        }

        public bool Voted { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Voted && command.CommandText.Contains("UPDATE `PollSurveys`", StringComparison.Ordinal))
            {
                Voted = true;
                await using var other = _testDb.CreateContext();
                other.PollRecipients.Add(new PollRecipient
                {
                    PollSurveyId = _surveyId, Source = PollRecipientSource.Website, Status = PollRecipientStatus.Responded,
                    Email = string.Empty, RecipientName = "Website visitor", VoteToken = Guid.NewGuid().ToString("N"), RespondedAt = DateTime.UtcNow
                });
                await other.SaveChangesAsync(cancellationToken);
            }
            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static string Unescaped(string? jsonNote) => System.Text.RegularExpressions.Regex.Unescape(jsonNote ?? string.Empty);

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
