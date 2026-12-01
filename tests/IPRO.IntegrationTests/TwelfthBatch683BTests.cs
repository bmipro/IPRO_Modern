using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Utility;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: a twelfth batch, group B's public-site half (the overall limit and the
// sign-in lock are in TwelfthBatch683BDataTests). The owner decided each of these on 2026-12-01.
//   EML-3   a newsletter sign-up by someone not subscribed now always confirms again; a click belongs to the
//           address its email went to
//   W07-03  one visitor address causes at most 50 sign-up confirmation emails a day; past that the sign-up is
//           turned down and nothing is made
//   W07-06  page views are kept 13 months; the same page by the same visitor within 5 minutes is one view; the row
//           is written after the page, not before it
public class TwelfthBatch683BTests
{
    private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";

    // ---------------------------------------------------------------- EML-3

    // 683 (EML-3): the confirmation row held the contact only, so one click counted for whatever address the contact
    // had later. The row now keeps the address the email went to (a hash), and the click proves that address alone.
    [Fact]
    public async Task A_click_proves_the_address_its_email_went_to_and_no_other()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var clientId = await ClientAsync(db, site.AgentId, "first-683@example.test");
        var client = await db.Clients.SingleAsync(c => c.Id == clientId);
        var now = DateTime.UtcNow;

        var token = await SignupConfirmations.RequestAsync(db, client, EmailSignupKinds.Newsletter, "site.example.test", now);
        Assert.NotNull(token);
        // The row keeps a hash of the address, never the address.
        var kept = await db.EmailSignupConfirmations.AsNoTracking().SingleAsync();
        Assert.Equal(SignupConfirmations.AddressKey("first-683@example.test"), kept.SentToHash);
        Assert.Equal(64, kept.SentToHash!.Length);
        Assert.DoesNotContain("first-683", kept.SentToHash);
        // Capitals and spaces around it are the same address.
        Assert.Equal(SignupConfirmations.AddressKey("first-683@example.test"), SignupConfirmations.AddressKey("  First-683@Example.TEST "));
        Assert.NotEqual(SignupConfirmations.AddressKey("first-683@example.test"), SignupConfirmations.AddressKey("second-683@example.test"));

        Assert.Equal(SignupConfirmations.Outcome.Subscribed,
            await SignupConfirmations.ConfirmAsync(db, Consent(db), (await SignupConfirmations.FindAsync(db, token, now))!, now));
        db.ChangeTracker.Clear();
        client = await db.Clients.SingleAsync(c => c.Id == clientId);
        Assert.True(await SignupConfirmations.AlreadyConfirmedAsync(db, client));

        // The same address written with capitals is still proven.
        client.Email = "First-683@Example.test";
        await db.SaveChangesAsync();
        Assert.True(await SignupConfirmations.AlreadyConfirmedAsync(db, client));

        // The adviser (or the client, in the portal) changes the address: the old click proves nothing for it.
        // Before: still true, and the new address inherited "confirmed".
        client.Email = "second-683@example.test";
        await db.SaveChangesAsync();
        Assert.False(await SignupConfirmations.AlreadyConfirmedAsync(db, client));

        // ...and the new address can be asked: a new email goes, to be pressed from the new inbox.
        var again = await SignupConfirmations.RequestAsync(db, client, EmailSignupKinds.DidYouKnow, "site.example.test", now);
        Assert.NotNull(again);
        var rows = await db.EmailSignupConfirmations.AsNoTracking().OrderBy(c => c.Id).ToListAsync();
        Assert.Equal(SignupConfirmations.AddressKey("second-683@example.test"), rows[^1].SentToHash);
    }

    // 683 (EML-3): a link still unpressed when the address changed subscribed the NEW address when pressed from the
    // OLD inbox. It no longer works, and it does not keep the new address from being asked the same day.
    [Fact]
    public async Task A_link_pressed_after_the_address_changed_no_longer_works_and_the_new_address_is_asked()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var clientId = await ClientAsync(db, site.AgentId, "old-inbox-683@example.test");
        var client = await db.Clients.SingleAsync(c => c.Id == clientId);
        var now = DateTime.UtcNow;

        var sentToOld = await SignupConfirmations.RequestAsync(db, client, EmailSignupKinds.Newsletter, "site.example.test", now);
        Assert.NotNull(sentToOld);
        client.Email = "new-inbox-683@example.test";
        await db.SaveChangesAsync();

        // The link in the old inbox: found (it is a real link), but pressing it subscribes nobody and spends nothing.
        var row = await SignupConfirmations.FindAsync(db, sentToOld, now);
        Assert.NotNull(row);
        Assert.Equal(SignupConfirmations.Outcome.Gone, await SignupConfirmations.ConfirmAsync(db, Consent(db), row!, now));
        db.ChangeTracker.Clear();
        client = await db.Clients.SingleAsync(c => c.Id == clientId);
        Assert.False(client.IsNewsletterSubscribed);
        Assert.Null((await db.EmailSignupConfirmations.AsNoTracking().SingleAsync()).ConfirmedAt);
        Assert.False(await SignupConfirmations.AlreadyConfirmedAsync(db, client));

        // The same day, the form on the website asks the new address (the unpressed email to the old one does not count
        // as "one is already waiting")...
        var sentToNew = await SignupConfirmations.RequestAsync(db, client, EmailSignupKinds.Newsletter, "site.example.test", now.AddHours(1));
        Assert.NotNull(sentToNew);
        // ...and a second request for the new address in that day sends nothing more, as before.
        Assert.Null(await SignupConfirmations.RequestAsync(db, client, EmailSignupKinds.Newsletter, "site.example.test", now.AddHours(2)));

        // Pressed from the new inbox, it subscribes them.
        Assert.Equal(SignupConfirmations.Outcome.Subscribed,
            await SignupConfirmations.ConfirmAsync(db, Consent(db), (await SignupConfirmations.FindAsync(db, sentToNew, now.AddHours(3)))!, now.AddHours(3)));
        db.ChangeTracker.Clear();
        Assert.True((await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId)).IsNewsletterSubscribed);
    }

    // 683 (EML-3): rows made before this rule have no address on them. A link sent last week still works for its seven
    // days (nobody who signed up before the release finds a dead link); a click made before the rule proves nothing
    // for any address, so that person is asked once more.
    [Fact]
    public async Task A_row_from_before_the_rule_still_confirms_while_pending_and_proves_nothing_once_confirmed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var pendingId = await ClientAsync(db, site.AgentId, "pending-683@example.test");
        var confirmedId = await ClientAsync(db, site.AgentId, "confirmed-683@example.test");
        var now = DateTime.UtcNow;
        var token = SignupConfirmations.NewToken();
        db.AddRange(
            new EmailSignupConfirmation
            {
                AgentUserId = site.AgentId, ClientId = pendingId, Kind = EmailSignupKinds.Newsletter,
                TokenHash = SignupConfirmations.HashToken(token), SourceDomain = "site.example.test",
                CreatedAt = now.AddDays(-2), ExpiresAt = now.AddDays(5), SentToHash = null
            },
            new EmailSignupConfirmation
            {
                AgentUserId = site.AgentId, ClientId = confirmedId, Kind = EmailSignupKinds.Newsletter,
                TokenHash = SignupConfirmations.HashToken(SignupConfirmations.NewToken()), SourceDomain = "site.example.test",
                CreatedAt = now.AddDays(-40), ExpiresAt = now.AddDays(-33), ConfirmedAt = now.AddDays(-39), SentToHash = null
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(SignupConfirmations.Outcome.Subscribed,
            await SignupConfirmations.ConfirmAsync(db, Consent(db), (await SignupConfirmations.FindAsync(db, token, now))!, now));
        db.ChangeTracker.Clear();
        Assert.True((await db.Clients.AsNoTracking().SingleAsync(c => c.Id == pendingId)).IsNewsletterSubscribed);

        var confirmedBefore = await db.Clients.SingleAsync(c => c.Id == confirmedId);
        Assert.False(await SignupConfirmations.AlreadyConfirmedAsync(db, confirmedBefore));
    }

    // 683 (EML-3), the owner 2026-12-01 "confirm again": a client who had confirmed once and then turned the newsletter
    // off was put back on the list, with no email and no click, by anyone who typed their address into the form.
    [Fact]
    public async Task A_newsletter_sign_up_by_someone_not_subscribed_now_sends_the_confirmation_and_only_the_click_subscribes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var now = DateTime.UtcNow;

        // They confirmed once, at this very address...
        var clientId = await ClientAsync(db, site.AgentId, "back-again-683@example.test");
        var client = await db.Clients.SingleAsync(c => c.Id == clientId);
        var first = await SignupConfirmations.RequestAsync(db, client, EmailSignupKinds.Newsletter, site.Host, now.AddDays(-30));
        await SignupConfirmations.ConfirmAsync(db, Consent(db), (await SignupConfirmations.FindAsync(db, first, now.AddDays(-30)))!, now.AddDays(-30));
        db.ChangeTracker.Clear();
        client = await db.Clients.SingleAsync(c => c.Id == clientId);
        Assert.True(client.IsNewsletterSubscribed);
        // ...and turned the newsletter off since (their portal's switch: no opt-out of all email).
        client.IsNewsletterSubscribed = false;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Someone types their address into the sign-up form.
        var answer = await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "back-again-683@example.test");
        Assert.Equal("/?submitted=newsletter", answer.Url);

        // Before: subscribed at once, no email. Now: the email goes, and they stay off the list until they press.
        Assert.Equal(new[] { "back-again-683@example.test" }, platform.ConfirmationsTo().ToArray());
        Assert.False((await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId)).IsNewsletterSubscribed);
        Assert.Contains(await db.ClientComments.AsNoTracking().Where(c => c.ClientId == clientId).Select(c => c.Comment).ToListAsync(),
            note => note.Contains("a confirmation email was sent, and they are subscribed once they press its button."));

        // The button in that email is their own word.
        var html = platform.Email.Sent.Single(m => m.To == "back-again-683@example.test").Html;
        var link = Regex.Match(html, @"email-preferences/confirm\?t=([A-Za-z0-9_\-]+)");
        Assert.True(link.Success, "the confirmation email carries its link");
        var row = await SignupConfirmations.FindAsync(db, link.Groups[1].Value, DateTime.UtcNow);
        Assert.NotNull(row);
        Assert.Equal(SignupConfirmations.Outcome.Subscribed, await SignupConfirmations.ConfirmAsync(db, Consent(db), row!, DateTime.UtcNow));
        db.ChangeTracker.Clear();
        Assert.True((await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId)).IsNewsletterSubscribed);

        // Someone who IS subscribed is left as they are: no email, still subscribed.
        var memberId = await ClientAsync(db, site.AgentId, "member-683@example.test", subscribed: true);
        db.ChangeTracker.Clear();
        Assert.Equal("/?submitted=newsletter", (await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "member-683@example.test")).Url);
        Assert.Single(platform.ConfirmationsTo());
        Assert.True((await db.Clients.AsNoTracking().SingleAsync(c => c.Id == memberId)).IsNewsletterSubscribed);

        // The shortcut is gone from the form's code.
        var source = Read(@"src\IPRO.Web\Controllers\PublicWebsiteController.cs");
        Assert.DoesNotContain("proven by an earlier click", source);
    }

    // 683 (EML-3): the Did You Know shortcut stays (articles go at once to someone already confirmed) but it now
    // belongs to the address: after a change of address the articles wait for a click from the new inbox.
    [Fact]
    public async Task Did_You_Know_articles_go_at_once_only_to_a_contact_confirmed_at_the_address_they_have_now()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var now = DateTime.UtcNow;
        var page = new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "Tips", Slug = "tips", NavigationLabel = "Tips" };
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

        // Two contacts who each confirmed a newsletter sign-up a month ago.
        async Task<int> ConfirmedAsync(string email)
        {
            var id = await ClientAsync(db, site.AgentId, email);
            var contact = await db.Clients.SingleAsync(c => c.Id == id);
            var token = await SignupConfirmations.RequestAsync(db, contact, EmailSignupKinds.Newsletter, site.Host, now.AddDays(-30));
            await SignupConfirmations.ConfirmAsync(db, Consent(db), (await SignupConfirmations.FindAsync(db, token, now.AddDays(-30)))!, now.AddDays(-30));
            return id;
        }
        var sameAddress = await ConfirmedAsync("same-683@example.test");
        var changed = await ConfirmedAsync("before-683@example.test");
        // The second one's address has changed since.
        (await db.Clients.SingleAsync(c => c.Id == changed)).Email = "after-683@example.test";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Task<Answer> AskAsync(string email) =>
            SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.DidYouKnow, email, page: "/tips", didYouKnowBlockId: block.Id);
        async Task<string> StatusAsync(int clientId) =>
            (await db.DidYouKnowEmailQueueItems.AsNoTracking().SingleAsync(q => q.ClientId == clientId)).Status;

        // Confirmed at the address they still have: the article is on its way, no email to press.
        Assert.Equal("/tips?submitted=didyouknow&q=1", (await AskAsync("same-683@example.test")).Url);
        Assert.Equal(DidYouKnowQueueStatuses.Queued, await StatusAsync(sameAddress));
        Assert.Empty(platform.ConfirmationsTo());

        // Confirmed at an address they no longer have: held, and the new address is asked. (Before: sent at once.)
        Assert.Equal("/tips?submitted=didyouknow&q=1", (await AskAsync("after-683@example.test")).Url);
        Assert.Equal(DidYouKnowQueueStatuses.AwaitingConfirmation, await StatusAsync(changed));
        Assert.Equal(new[] { "after-683@example.test" }, platform.ConfirmationsTo().ToArray());
    }

    // ---------------------------------------------------------------- W07-03

    // 683 (W07-03), the owner 2026-12-01: the security sum is plain text in the page, so a script can read it; each
    // accepted sign-up with a fresh address cost the adviser a contact and a confirmation email to a stranger. One
    // visitor address causes at most 50 confirmation emails a day on all the advisers' websites together; past
    // that the sign-up is turned down before anything is made.
    [Fact]
    public async Task One_visitor_address_causes_fifty_confirmations_a_day_and_the_next_sign_up_makes_nothing()
    {
        Assert.Equal(50, PublicWebsiteController.ConfirmationsPerVisitorAddressADay);
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var platform = new Platform();
        // Two advisers' websites: the allowance is the visitor's, on the whole platform (and each adviser sends at
        // most 30 confirmations an hour, so fifty need two).
        var first = await SeedSiteAsync(db);
        var second = await SeedSiteAsync(db);
        const string room = "203.0.113.50";   // a seminar room on one Wi-Fi

        for (var n = 0; n < PublicWebsiteController.ConfirmationsPerVisitorAddressADay; n++)
        {
            var site = n % 2 == 0 ? first : second;
            Assert.Equal("/?submitted=newsletter", (await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, $"guest{n}-683@example.test", room)).Url);
        }
        Assert.Equal(50, platform.ConfirmationsTo().Count);
        Assert.Equal(50, await db.WebsiteLeads.CountAsync());
        Assert.Equal(50, await db.Clients.CountAsync());
        Assert.Equal(50, await db.EmailSignupConfirmations.CountAsync());

        // The fifty-first: the form comes back saying to try again tomorrow, and NOTHING was made.
        var turnedDown = await SubmitAsync(db, platform, first.Host, WebsiteLeadTypes.Newsletter, "guest50-683@example.test", room);
        Assert.Equal("/", turnedDown.Url);
        Assert.NotNull(turnedDown.Note);
        Assert.Contains(PublicWebsiteController.TryAgainTomorrowMessage, turnedDown.Note);
        Assert.Contains("try again tomorrow", PublicWebsiteController.TryAgainTomorrowMessage);
        Assert.Equal(50, platform.ConfirmationsTo().Count);
        Assert.Equal(50, await db.WebsiteLeads.CountAsync());
        Assert.Equal(50, await db.Clients.CountAsync());
        Assert.False(await db.Clients.AnyAsync(c => c.Email == "guest50-683@example.test"));
        Assert.False(await db.WebsiteLeads.AnyAsync(l => l.Email == "guest50-683@example.test"));
        Assert.Equal(50, await db.EmailSignupConfirmations.CountAsync());

        // A Did You Know request needs a confirmation too: turned down the same way.
        var articles = await SubmitAsync(db, platform, second.Host, WebsiteLeadTypes.DidYouKnow, "curious-683@example.test", room);
        Assert.Equal("/", articles.Url);
        Assert.Contains(PublicWebsiteController.TryAgainTomorrowMessage, articles.Note);
        Assert.Equal(50, await db.WebsiteLeads.CountAsync());

        // A message that sends no confirmation is not affected: the contact form still reaches the adviser.
        var message = await SubmitAsync(db, platform, first.Host, WebsiteLeadTypes.Contact, "question-683@example.test", room, message: "Please call me.");
        Assert.Equal("/?submitted=contact", message.Url);
        Assert.Null(message.Note);
        Assert.Equal(51, await db.WebsiteLeads.CountAsync());
        Assert.True(await db.Clients.AnyAsync(c => c.Email == "question-683@example.test"));

        // Nor is someone already subscribed, who would get no email anyway.
        var memberId = await ClientAsync(db, second.AgentId, "member50-683@example.test", subscribed: true);
        db.ChangeTracker.Clear();
        Assert.Equal("/?submitted=newsletter", (await SubmitAsync(db, platform, second.Host, WebsiteLeadTypes.Newsletter, "member50-683@example.test", room)).Url);
        Assert.Equal(52, await db.WebsiteLeads.CountAsync());
        Assert.True((await db.Clients.AsNoTracking().SingleAsync(c => c.Id == memberId)).IsNewsletterSubscribed);
        Assert.Equal(50, platform.ConfirmationsTo().Count);

        // The limit is that address's: a visitor from anywhere else signs up as always.
        Assert.Equal("/?submitted=newsletter", (await SubmitAsync(db, platform, first.Host, WebsiteLeadTypes.Newsletter, "elsewhere-683@example.test", "203.0.113.51")).Url);
        Assert.Equal(51, platform.ConfirmationsTo().Count);
        Assert.Equal("elsewhere-683@example.test", platform.ConfirmationsTo()[^1]);
    }

    // 683 (W07-03): the count rises only when a confirmation is really issued, it is the forty-ninth that still goes,
    // and an IPv6 visitor is their /64 (the block one home or office is given), as for every other per-visitor limit.
    [Fact]
    public async Task The_allowance_counts_issued_confirmations_only_and_an_IPv6_visitor_is_their_block()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        static string KeyOf(string address) => "signup-confirmations-visitor:" + RateLimitVisitor.Key(IPAddress.Parse(address));

        // A contact-form message and an already-subscribed person's sign-up cost the visitor nothing.
        const string office = "203.0.113.60";
        await ClientAsync(db, site.AgentId, "member-count-683@example.test", subscribed: true);
        db.ChangeTracker.Clear();
        await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Contact, "hello-683@example.test", office, message: "Hello.");
        await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "member-count-683@example.test", office);
        Assert.False(platform.Cache.TryGetValue(KeyOf(office), out int[]? none) && none != null && none[0] > 0);

        // One real sign-up: one.
        await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "one-683@example.test", office);
        Assert.Equal(1, platform.Cache.Get<int[]>(KeyOf(office))![0]);

        // At forty-nine the next still goes, and makes fifty; the one after is turned down.
        platform.Cache.Get<int[]>(KeyOf(office))![0] = PublicWebsiteController.ConfirmationsPerVisitorAddressADay - 1;
        Assert.Equal("/?submitted=newsletter", (await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "fiftieth-683@example.test", office)).Url);
        Assert.Equal(PublicWebsiteController.ConfirmationsPerVisitorAddressADay, platform.Cache.Get<int[]>(KeyOf(office))![0]);
        Assert.Equal("/", (await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "fifty-first-683@example.test", office)).Url);
        Assert.False(await db.Clients.AnyAsync(c => c.Email == "fifty-first-683@example.test"));

        // IPv6: another address of the same /64 is the same visitor; the next /64 is someone else.
        platform.Cache.Set(KeyOf("2001:db8:1:2::1"), new[] { PublicWebsiteController.ConfirmationsPerVisitorAddressADay }, TimeSpan.FromHours(1));
        Assert.Equal("/", (await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "v6-same-683@example.test", "2001:db8:1:2::99")).Url);
        Assert.Equal("/?submitted=newsletter", (await SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "v6-other-683@example.test", "2001:db8:1:3::1")).Url);
    }

    // 683 (W07-03, the review of batch 12): a repeat inside five minutes is answered before the allowance is asked. A
    // repeat Did You Know request from a used-up address still queued held articles for a contact not yet confirmed
    // and told the page they were coming, while the confirmation email was refused. Nothing is queued there either.
    [Fact]
    public async Task A_repeat_Did_You_Know_request_from_a_used_up_address_queues_nothing_and_says_try_again_tomorrow()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var now = DateTime.UtcNow;
        const string room = "203.0.113.70";
        var key = "signup-confirmations-visitor:" + RateLimitVisitor.Key(IPAddress.Parse(room));
        var page = new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "Tips", Slug = "tips", NavigationLabel = "Tips" };
        var saving = new Article { AgentUserId = site.AgentId, Title = "Saving", Content = "<p>A tip.</p>", IsPublished = true };
        var insurance = new Article { AgentUserId = site.AgentId, Title = "Insurance", Content = "<p>A tip.</p>", IsPublished = true };
        db.AddRange(page, saving, insurance);
        await db.SaveChangesAsync();
        WebsiteContentBlock TipsOf(Article article) => new()
        {
            WebsitePageId = page.Id, BlockType = WebsiteBlockTypes.DidYouKnow, Heading = "Did you know?", IsVisible = true,
            SettingsJson = new WebsiteDidYouKnowSettings { ArticleIds = new List<int> { article.Id } }.ToJson()
        };
        var firstBlock = TipsOf(saving);
        var secondBlock = TipsOf(insurance);
        db.AddRange(firstBlock, secondBlock);
        await db.SaveChangesAsync();
        // Someone who confirmed with this adviser a month ago, at the address they still have.
        var sureId = await ClientAsync(db, site.AgentId, "sure-683@example.test");
        var sure = await db.Clients.SingleAsync(c => c.Id == sureId);
        var earlier = await SignupConfirmations.RequestAsync(db, sure, EmailSignupKinds.Newsletter, site.Host, now.AddDays(-30));
        await SignupConfirmations.ConfirmAsync(db, Consent(db), (await SignupConfirmations.FindAsync(db, earlier, now.AddDays(-30)))!, now.AddDays(-30));
        db.ChangeTracker.Clear();

        Task<Answer> AskAsync(string email, WebsiteContentBlock block) =>
            SubmitAsync(db, platform, site.Host, WebsiteLeadTypes.DidYouKnow, email, room, page: "/tips", didYouKnowBlockId: block.Id);
        async Task<List<string>> QueuedForAsync(string email)
        {
            var contactId = await db.Clients.AsNoTracking().Where(c => c.Email == email).Select(c => c.Id).SingleAsync();
            return await db.DidYouKnowEmailQueueItems.AsNoTracking().Where(q => q.ClientId == contactId).OrderBy(q => q.Id).Select(q => q.Status).ToListAsync();
        }

        // A first request while the address still has its allowance: one article held, one confirmation email.
        Assert.Equal("/tips?submitted=didyouknow&q=1", (await AskAsync("curious-683@example.test", firstBlock)).Url);
        Assert.Equal(new[] { DidYouKnowQueueStatuses.AwaitingConfirmation }, (await QueuedForAsync("curious-683@example.test")).ToArray());
        Assert.Equal(new[] { "curious-683@example.test" }, platform.ConfirmationsTo().ToArray());

        // The address uses its day up (the other forty-nine came from the same room).
        platform.Cache.Get<int[]>(key)![0] = PublicWebsiteController.ConfirmationsPerVisitorAddressADay;

        // The same person asks for the other block a moment later: a repeat. Before: its article was queued as held
        // and the page read "q=2", with no email to press. Now nothing is added and the form says why.
        var repeat = await AskAsync("curious-683@example.test", secondBlock);
        Assert.Equal("/tips", repeat.Url);
        Assert.NotNull(repeat.Note);
        Assert.Contains(PublicWebsiteController.TryAgainTomorrowMessage, repeat.Note);
        Assert.Equal(new[] { DidYouKnowQueueStatuses.AwaitingConfirmation }, (await QueuedForAsync("curious-683@example.test")).ToArray());
        Assert.Single(platform.ConfirmationsTo());
        Assert.Equal(1, await db.WebsiteLeads.CountAsync());

        // Someone already confirmed needs no email: from that same used-up address their request, and its repeat
        // for the other block, are served as before.
        Assert.Equal("/tips?submitted=didyouknow&q=1", (await AskAsync("sure-683@example.test", firstBlock)).Url);
        Assert.Equal("/tips?submitted=didyouknow&q=1", (await AskAsync("sure-683@example.test", secondBlock)).Url);
        Assert.Equal(new[] { DidYouKnowQueueStatuses.Queued, DidYouKnowQueueStatuses.Queued }, (await QueuedForAsync("sure-683@example.test")).ToArray());
        Assert.Single(platform.ConfirmationsTo());
        Assert.Equal(2, await db.WebsiteLeads.CountAsync());   // one lead each; the repeats made none
    }

    // ---------------------------------------------------------------- W07-06 (b): repeats

    // 683 (W07-06): every reload wrote a row. The same page by the same visitor again within five minutes is one
    // view. One shared memory, as one app has: the rule lives there.
    [Fact]
    public async Task The_same_page_by_the_same_visitor_within_five_minutes_is_counted_once()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), PublicWebsiteController.PageViewRepeatWindow);
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var pages = await SeedPagesAsync(db, site);
        var platform = new Platform();
        Task<int> RowsAsync() => db.WebsitePageViews.AsNoTracking().CountAsync(v => v.AgentWebsiteId == site.WebsiteId);

        // No queue is given here, so the row is written inside the request, as every older test has it.
        Assert.Equal("about", await ShownAsync(Public(db, platform, site.Host).Page("about")));
        Assert.Equal(1, await RowsAsync());

        // The same visitor reloads, twice: still one. (Before: three.)
        Assert.Equal("about", await ShownAsync(Public(db, platform, site.Host).Page("about")));
        Assert.Equal("about", await ShownAsync(Public(db, platform, site.Host).Page("about")));
        Assert.Equal(1, await RowsAsync());

        // Another page is another view; so is the home page.
        Assert.Equal("services", await ShownAsync(Public(db, platform, site.Host).Page("services")));
        Assert.Equal(2, await RowsAsync());
        Assert.Equal("home", await ShownAsync(Public(db, platform, site.Host).Index()));
        Assert.Equal("home", await ShownAsync(Public(db, platform, site.Host).Index()));
        Assert.Equal(3, await RowsAsync());

        // Another visitor (another address, or another browser at the same address) is counted for themselves.
        await Public(db, platform, site.Host, visitor: "203.0.113.21").Page("about");
        Assert.Equal(4, await RowsAsync());
        await Public(db, platform, site.Host, userAgent: "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_0)").Page("about");
        Assert.Equal(5, await RowsAsync());

        var rows = await db.WebsitePageViews.AsNoTracking().Where(v => v.AgentWebsiteId == site.WebsiteId).OrderBy(v => v.Id).ToListAsync();
        Assert.Equal(new[] { "/about", "/services", "/", "/about", "/about" }, rows.Select(v => v.Path).ToArray());
        Assert.Equal((int?)pages["about"], rows[0].WebsitePageId);
        Assert.Equal(3, rows.Select(v => v.VisitorHash).Distinct().Count());   // three visitors

        // Once the five minutes are over (the note in memory is gone) the same visitor's view counts again.
        var afterTheWindow = new Platform();
        await Public(db, afterTheWindow, site.Host).Page("about");
        Assert.Equal(6, await RowsAsync());
    }

    // ---------------------------------------------------------------- W07-06 (c): off the request

    // 683 (W07-06): the page waited for its own page-view insert. With the app's queue the view is handed over and
    // the page answers; the row is written afterwards. A page that is not found hands over nothing and writes nothing.
    [Fact]
    public async Task A_page_hands_its_view_to_the_queue_and_writes_no_row_itself_and_a_404_hands_over_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var pages = await SeedPagesAsync(db, site);
        var platform = new Platform();
        var queue = new KeptViews();

        Assert.Equal("about", await ShownAsync(Public(db, platform, site.Host, queue).Page("about")));
        var view = Assert.Single(queue.Views);
        Assert.Equal(site.WebsiteId, view.AgentWebsiteId);
        Assert.Equal((int?)pages["about"], view.WebsitePageId);
        Assert.Equal("/about", view.Path);
        Assert.Equal(site.Host, view.SourceDomain);
        Assert.Equal(64, view.VisitorHash.Length);
        Assert.DoesNotContain("203.0.113", view.VisitorHash);
        // Nothing was written by the request. (Before: the row was there before the page was drawn.)
        Assert.Equal(0, await db.WebsitePageViews.CountAsync());

        // Not found: the 404 page, nothing queued, nothing written.
        var missing = Public(db, platform, site.Host, queue);
        var notFound = Assert.IsType<ViewResult>(await missing.Page("no-such-page"));
        Assert.True(Assert.IsType<PublicWebsiteViewModel>(notFound.Model).PageNotFound);
        Assert.Equal(StatusCodes.Status404NotFound, missing.Response.StatusCode);
        Assert.Single(queue.Views);
        // An old-style address a scanner probes: the bare 404, and nothing either.
        Assert.IsType<NotFoundResult>(await Public(db, platform, site.Host, queue).Page("wp-login.php"));
        Assert.Single(queue.Views);
        Assert.Equal(0, await db.WebsitePageViews.CountAsync());

        // A repeat is not queued twice; the home page is its own view.
        await Public(db, platform, site.Host, queue).Page("about");
        await Public(db, platform, site.Host, queue).Index();
        Assert.Equal(new[] { "/about", "/" }, queue.Views.Select(v => v.Path).ToArray());

        // A crawler, a browser that asks not to be tracked: not a visit, as before.
        await Public(db, platform, site.Host, queue, visitor: "203.0.113.30", userAgent: "Mozilla/5.0 (compatible; Googlebot/2.1)").Page("services");
        var dnt = Public(db, platform, site.Host, queue, visitor: "203.0.113.31");
        dnt.Request.Headers["DNT"] = "1";
        await dnt.Page("services");
        Assert.Equal(2, queue.Views.Count);

        // A queue that takes nothing (it is full): the page is served all the same, and no row is written.
        var full = new KeptViews { Full = true };
        Assert.Equal("services", await ShownAsync(Public(db, platform, site.Host, full, visitor: "203.0.113.32").Page("services")));
        Assert.Equal(1, full.Offered);
        Assert.Equal(0, await db.WebsitePageViews.CountAsync());

        // What was handed over is written by the writer, with a database context of its own.
        await Writer(testDb).WriteAsync(queue.Views, CancellationToken.None);
        var written = await db.WebsitePageViews.AsNoTracking().ToListAsync();
        Assert.Equal(new[] { "/", "/about" }, written.Select(v => v.Path).OrderBy(p => p, StringComparer.Ordinal).ToArray());
        Assert.All(written, v => Assert.Equal(site.WebsiteId, v.AgentWebsiteId));
    }

    // 683 (W07-06): the writer. One row the database refuses (its website was deleted a moment ago) is lost alone, not
    // with the rows beside it; a full queue refuses the newest view and never waits; the running service writes what
    // it is given.
    [Fact]
    public async Task The_writer_loses_one_bad_row_alone_refuses_past_its_capacity_and_writes_while_it_runs()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        WebsitePageView View(string path, int? websiteId = null) =>
            new() { AgentWebsiteId = websiteId ?? site.WebsiteId, SourceDomain = site.Host, Path = path, VisitorHash = new string('a', 64), CreatedAt = DateTime.UtcNow };

        // A batch with a row for a website that does not exist.
        await Writer(testDb).WriteAsync(new[] { View("/one"), View("/gone", websiteId: int.MaxValue - 5), View("/two") }, CancellationToken.None);
        Assert.Equal(new[] { "/one", "/two" }, (await db.WebsitePageViews.AsNoTracking().OrderBy(v => v.Path).Select(v => v.Path).ToListAsync()).ToArray());
        // An empty batch, and a batch of one bad row, are nothing and no error.
        await Writer(testDb).WriteAsync(Array.Empty<WebsitePageView>(), CancellationToken.None);
        await Writer(testDb).WriteAsync(new[] { View("/gone-alone", websiteId: int.MaxValue - 6) }, CancellationToken.None);
        Assert.Equal(2, await db.WebsitePageViews.CountAsync());

        // Nothing reads this one: it takes its capacity and then answers false at once.
        var idle = Writer(testDb);
        for (var n = 0; n < PageViewWriter.Capacity; n++) Assert.True(idle.TryQueue(View("/waiting")));
        Assert.False(idle.TryQueue(View("/one-too-many")));

        // The service itself: started, given three views, it writes them.
        var running = Writer(testDb);
        await running.StartAsync(CancellationToken.None);
        try
        {
            foreach (var path in new[] { "/a", "/b", "/c" }) Assert.True(running.TryQueue(View(path)));
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (await db.WebsitePageViews.CountAsync() < 5 && DateTime.UtcNow < deadline) await Task.Delay(50);
            Assert.Equal(new[] { "/a", "/b", "/c", "/one", "/two" },
                (await db.WebsitePageViews.AsNoTracking().OrderBy(v => v.Path).Select(v => v.Path).ToListAsync()).ToArray());
        }
        finally
        {
            await running.StopAsync(CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------- W07-06 (a): 13 months

    // 683 (W07-06), the owner 2026-12-01 "13 months": nothing ever deleted a page-view row. The nightly job removes
    // the rows older than 13 months from both tables, a batch at a time, inside its time budget.
    [Fact]
    public async Task Page_views_older_than_thirteen_months_are_removed_a_batch_at_a_time_and_the_rest_are_kept()
    {
        Assert.Equal(13, PageViewRetentionJob.KeepMonths);
        var now = new DateTime(2027, 3, 15, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 2, 15, 12, 0, 0, DateTimeKind.Utc), PageViewRetentionJob.Cutoff(now));

        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var first = await SeedSiteAsync(db);
        var second = await SeedSiteAsync(db);
        var quiet = await SeedSiteAsync(db);
        var tooOld = PageViewRetentionJob.Cutoff(now).AddDays(-1);
        var justInside = PageViewRetentionJob.Cutoff(now).AddDays(1);
        WebsitePageView SiteView(SeededSite site, DateTime at) =>
            new() { AgentWebsiteId = site.WebsiteId, SourceDomain = site.Host, Path = "/", VisitorHash = "v", CreatedAt = at };
        PlatformPageView PlatformView(DateTime at) =>
            new() { Host = "www.example.test", Path = "/", VisitorHash = "v", CreatedAt = at };

        db.AddRange(SiteView(first, tooOld), SiteView(first, tooOld.AddMonths(-6)), SiteView(first, justInside), SiteView(first, now.AddDays(-1)),
            SiteView(second, tooOld), SiteView(second, justInside),
            SiteView(quiet, now.AddDays(-2)));
        // More old platform rows than one batch takes, so the job must come back for the rest.
        var oldPlatformRows = PageViewRetentionJob.BatchRows + 50;
        db.AddRange(Enumerable.Range(0, oldPlatformRows).Select(_ => PlatformView(tooOld)));
        db.AddRange(PlatformView(justInside), PlatformView(now.AddHours(-1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var job = new PageViewRetentionJob(db, NullLogger<PageViewRetentionJob>.Instance);

        // No time at all: nothing is removed (the budget is honoured before each statement).
        Assert.Equal(0, await job.RunAsync(now, TimeSpan.Zero));
        Assert.Equal(7, await db.WebsitePageViews.CountAsync());
        Assert.Equal(oldPlatformRows + 2, await db.PlatformPageViews.CountAsync());

        // A night's run: every row older than 13 months goes, from both tables. (Before: there was no job.)
        Assert.Equal(oldPlatformRows + 3, await job.RunAsync(now, TimeSpan.FromMinutes(5)));
        Assert.Equal(2, await db.PlatformPageViews.CountAsync());
        Assert.False(await db.PlatformPageViews.AnyAsync(v => v.CreatedAt < PageViewRetentionJob.Cutoff(now)));
        var keptRows = await db.WebsitePageViews.AsNoTracking().ToListAsync();
        Assert.Equal(4, keptRows.Count);
        Assert.All(keptRows, v => Assert.True(v.CreatedAt >= PageViewRetentionJob.Cutoff(now)));
        Assert.Equal(2, keptRows.Count(v => v.AgentWebsiteId == first.WebsiteId));
        Assert.Equal(1, keptRows.Count(v => v.AgentWebsiteId == second.WebsiteId));
        Assert.Equal(1, keptRows.Count(v => v.AgentWebsiteId == quiet.WebsiteId));

        // The next night finds nothing to do.
        Assert.Equal(0, await job.RunAsync(now, TimeSpan.FromMinutes(5)));
        Assert.Equal(4, await db.WebsitePageViews.CountAsync());
    }

    // 683 (W07-06, W10-05): the three things only Program.cs can do.
    [Fact]
    public void The_portal_registers_the_writer_the_nightly_job_and_the_overall_limit_where_they_belong()
    {
        var program = Read(@"src\IPRO.Web\Program.cs");
        Assert.Contains("builder.Services.AddSingleton<IPRO.Web.Infrastructure.PageViewWriter>();", program);
        Assert.Contains("builder.Services.AddSingleton<IPRO.Web.Infrastructure.IPageViewQueue>(sp => sp.GetRequiredService<IPRO.Web.Infrastructure.PageViewWriter>());", program);
        Assert.Contains("builder.Services.AddHostedService(sp => sp.GetRequiredService<IPRO.Web.Infrastructure.PageViewWriter>());", program);
        Assert.Contains("RecurringJob.AddOrUpdate<PageViewRetentionJob>(\"page-view-retention\", job => job.RunAsync(), \"45 7 * * *\");", program);
        // The writer serves pages, not the schedule: it is registered outside the "this instance runs the jobs" block.
        var jobsOnly = program.IndexOf("builder.Services.AddHostedService<IPRO.Web.Infrastructure.GalleryTileBackfillService>();", StringComparison.Ordinal);
        var writer = program.IndexOf("builder.Services.AddSingleton<IPRO.Web.Infrastructure.PageViewWriter>();", StringComparison.Ordinal);
        Assert.True(jobsOnly >= 0 && writer > jobsOnly);
        Assert.True(program.IndexOf("builder.Services.AddHealthChecks();", StringComparison.Ordinal) < writer);

        // The overall limit: after the files (they must not count) and routing, right after the per-action limiter,
        // and before the session and sign-in middleware (a refused request costs no look-up).
        int At(string line) { var at = program.IndexOf(line, StringComparison.Ordinal); Assert.True(at >= 0, line); return at; }
        Assert.Contains("app.UseRouting();\napp.UseRateLimiter();\n", program);
        Assert.True(At("\napp.UseStaticFiles();") < At("\napp.UseRouting();"));
        Assert.True(At("\napp.UseRateLimiter();") < At("\napp.UseOverallPageLimit();"));
        Assert.True(At("\napp.UseOverallPageLimit();") < At("\napp.UseSession();"));
        Assert.True(At("\napp.UseOverallPageLimit();") < At("\napp.UseAuthentication();"));
        Assert.Equal(program.IndexOf("app.UseOverallPageLimit();", StringComparison.Ordinal), program.LastIndexOf("app.UseOverallPageLimit();", StringComparison.Ordinal));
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

    // What a post of the lead form answered: where the visitor is sent, and the note a turned-down form carries
    // (its message and the fields to fix), or null when the form was taken.
    private sealed record Answer(string Url, string? Note);

    // The app's page-view queue, kept in a list.
    private sealed class KeptViews : IPageViewQueue
    {
        public List<WebsitePageView> Views { get; } = new();
        public bool Full { get; init; }
        public int Offered { get; private set; }

        public bool TryQueue(WebsitePageView view)
        {
            Offered++;
            if (Full) return false;
            Views.Add(view);
            return true;
        }
    }

    // A published website on its own proven domain (592), as EleventhBatch683Tests seeds one. The package grants
    // everything (Lock583.GrantAll), so a new address becomes a contact, as it does for a subscriber.
    private static async Task<SeededSite> SeedSiteAsync(IPRODbContext db)
    {
        var tag = Guid.NewGuid().ToString("N");
        var host = $"t683-{tag}"[..14] + ".example.test";
        var agent = new AgentUser
        {
            UserName = $"t683-{tag}"[..20], Email = $"t683-{tag}"[..14] + "@example.test",
            FirstName = "Dana", LastName = "Rivers", CompanyName = "Rivers Financial",
            DomainName = $"t683-{tag}"[..24], Country = "Canada", Province = "Ontario"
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

    // A home page and two more, published. Answers each page's id by its address.
    private static async Task<Dictionary<string, int>> SeedPagesAsync(IPRODbContext db, SeededSite site)
    {
        var pages = new List<WebsitePage>
        {
            new() { AgentWebsiteId = site.WebsiteId, Title = "Home", Slug = "home", NavigationLabel = "Home", IsHomePage = true, IsPublished = true, SortOrder = 0 },
            new() { AgentWebsiteId = site.WebsiteId, Title = "About", Slug = "about", NavigationLabel = "About", IsPublished = true, SortOrder = 1 },
            new() { AgentWebsiteId = site.WebsiteId, Title = "Services", Slug = "services", NavigationLabel = "Services", IsPublished = true, SortOrder = 2 },
        };
        db.AddRange(pages);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return pages.ToDictionary(p => p.Slug, p => p.Id);
    }

    private static async Task<int> ClientAsync(IPRODbContext db, int agentId, string email, bool subscribed = false)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Re", LastName = "Cipient", Email = email, Country = "Canada", IsNewsletterSubscribed = subscribed };
        db.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
    }

    private static EmailConsentService Consent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    // A request to a website's public side: a new controller (its own request), the platform's shared memory, a
    // visitor address and a browser. `queue`: the app's page-view queue; none = the row is written in the request.
    private static PublicWebsiteController Public(IPRODbContext db, Platform platform, string host, IPageViewQueue? queue = null,
        string visitor = "203.0.113.20", string userAgent = Browser)
    {
        db.ChangeTracker.Clear();   // another request
        var controller = new PublicWebsiteController(db, new Lock583.GrantAll(), platform.Email, NullLogger<PublicWebsiteController>.Instance,
            new ConfigurationBuilder().Build(), platform.Keys, null!, platform.Cache, Consent(db), queue);
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        http.Request.Headers.UserAgent = userAgent;
        http.Connection.RemoteIpAddress = IPAddress.Parse(visitor);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    // The address of the page a public request showed.
    private static async Task<string?> ShownAsync(Task<IActionResult> request) =>
        Assert.IsType<PublicWebsiteViewModel>(Assert.IsType<ViewResult>(await request).Model).CurrentPage?.Slug;

    // One post of a website's lead form, as a visitor sends it from `visitor`: a new request, the security question
    // answered right.
    private static async Task<Answer> SubmitAsync(IPRODbContext db, Platform platform, string host, string type, string email,
        string visitor = "203.0.113.10", string page = "/", string message = "", int? didYouKnowBlockId = null)
    {
        var controller = Public(db, platform, host, visitor: visitor);
        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
        var result = await controller.SubmitLead(new WebsiteLeadFormViewModel
        {
            SubmissionType = type, ReturnPath = page,
            FirstName = "Dana", LastName = "Rivers", Email = email, Message = message, ConsentGiven = true,
            DidYouKnowBlockId = didYouKnowBlockId,
            FormStartedAt = drawn,
            CaptchaToken = platform.Keys.CreateProtector("IPRO.Web.PublicWebsite.Captcha.v1").Protect($"7|{drawn}|{Guid.NewGuid():N}"),
            CaptchaAnswer = "7"
        });
        db.ChangeTracker.Clear();   // the next post is another request
        return new Answer(Assert.IsType<LocalRedirectResult>(result).Url, controller.TempData[PublicFormRetry.NoteKey] as string);
    }

    // The writer with a database context of its own for each batch, as the app gives it one.
    private static PageViewWriter Writer(TestDatabase testDb)
    {
        var services = new ServiceCollection();
        services.AddScoped<IPRODbContext>(_ => testDb.CreateContext());
        return new PageViewWriter(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<PageViewWriter>.Instance);
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative)).Replace("\r\n", "\n");
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
