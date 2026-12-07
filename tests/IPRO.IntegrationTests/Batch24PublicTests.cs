using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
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
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: batch 24, group B (public website forms, email events, the contact import).
//   W07-15        decision 48: blocked spam attempts (their IP addresses) are deleted after 90 days, nightly
//   W07-20        decision 49: the public forms take 10 posts in 5 minutes per visitor address (it was 3)
//   TODO 736 (8)  a confirmation email that was tried and did not go is no longer answered "check your email"
//   TODO 736 (9)  an open or click the provider reports from the first minute after the send is not recorded
//   W02-23        the import says why rows were skipped, and says so when the file has no Email column
//   W02-24        a date of birth that is no date is named in the import's result
public class Batch24PublicTests
{
    private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
    private const string AzureSecret = "azure-s3cret-683-b24";

    // ---------------------------------------------------------------- W07-15 (decision 48)

    // Decision 48 (2026-12-06): nothing ever deleted a WebsiteSpamAttempts row. The nightly job removes the rows
    // older than 90 days, for every adviser's site, a batch at a time; everything else stays.
    [Fact]
    public async Task Spam_attempts_older_than_ninety_days_are_removed_for_every_site_and_everything_else_is_kept()
    {
        Assert.Equal(90, WebsiteSpamAttemptPurgeJob.KeepDays);
        var now = new DateTime(2027, 3, 15, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc), WebsiteSpamAttemptPurgeJob.Cutoff(now));

        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var first = await SeedSiteAsync(db);
        var second = await SeedSiteAsync(db);
        var quiet = await SeedSiteAsync(db);
        var tooOld = WebsiteSpamAttemptPurgeJob.Cutoff(now).AddDays(-1);
        var justInside = WebsiteSpamAttemptPurgeJob.Cutoff(now).AddDays(1);
        WebsiteSpamAttempt Attempt(SeededSite site, DateTime at) => new()
        {
            AgentUserId = site.AgentId, AgentWebsiteId = site.WebsiteId, Reason = WebsiteSpamAttemptReasons.Honeypot,
            SourceDomain = site.Host, SourcePage = "/", IpAddress = "203.0.113.77", CreatedAt = at
        };

        // More old rows on the first site than one batch takes, so the job must come back for the rest.
        var oldOnFirst = WebsiteSpamAttemptPurgeJob.BatchRows + 50;
        db.AddRange(Enumerable.Range(0, oldOnFirst).Select(_ => Attempt(first, tooOld)));
        db.AddRange(Attempt(first, justInside), Attempt(first, now.AddDays(-1)),
            Attempt(second, tooOld), Attempt(second, tooOld.AddMonths(-8)), Attempt(second, justInside),
            Attempt(quiet, now.AddDays(-2)));
        // A lead just as old: not the job's business.
        db.Add(new WebsiteLead
        {
            AgentUserId = first.AgentId, AgentWebsiteId = first.WebsiteId, SubmissionType = WebsiteLeadTypes.Contact,
            FirstName = "Dana", LastName = "Rivers", Email = "old-lead-b24@example.com", SourceDomain = first.Host, SourcePage = "/",
            IpAddress = "203.0.113.77", ConsentGiven = true, CreatedAt = tooOld, UpdatedAt = tooOld
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var job = new WebsiteSpamAttemptPurgeJob(db, NullLogger<WebsiteSpamAttemptPurgeJob>.Instance);

        // No time at all: nothing is removed (the budget is honoured before each statement).
        Assert.Equal(0, await job.RunAsync(now, TimeSpan.Zero));
        Assert.Equal(oldOnFirst + 6, await db.WebsiteSpamAttempts.CountAsync());

        // A night's run: every row older than 90 days goes, on both sites. (Before: there was no job.)
        Assert.Equal(oldOnFirst + 2, await job.RunAsync(now, TimeSpan.FromMinutes(5)));
        var kept = await db.WebsiteSpamAttempts.AsNoTracking().ToListAsync();
        Assert.Equal(4, kept.Count);
        Assert.All(kept, a => Assert.True(a.CreatedAt >= WebsiteSpamAttemptPurgeJob.Cutoff(now)));
        Assert.Equal(2, kept.Count(a => a.AgentWebsiteId == first.WebsiteId));
        Assert.Equal(1, kept.Count(a => a.AgentWebsiteId == second.WebsiteId));
        Assert.Equal(1, kept.Count(a => a.AgentWebsiteId == quiet.WebsiteId));
        Assert.Equal(1, await db.WebsiteLeads.CountAsync(l => l.Email == "old-lead-b24@example.com"));

        // Run again (twice in a night, or the next night): nothing to do, nothing more removed.
        Assert.Equal(0, await job.RunAsync(now, TimeSpan.FromMinutes(5)));
        Assert.Equal(4, await db.WebsiteSpamAttempts.CountAsync());
    }

    // Only Program.cs can put the job on the schedule (the coordinator's line; see the hand-over).
    [Fact]
    public void The_portal_runs_the_spam_attempt_clean_up_every_night()
    {
        var program = Lock583.Read(@"src\IPRO.Web\Program.cs");
        Assert.Contains("RecurringJob.AddOrUpdate<WebsiteSpamAttemptPurgeJob>(\"website-spam-attempt-purge\", job => job.RunAsync(), \"15 8 * * *\");", program);
    }

    // ---------------------------------------------------------------- W07-20 (decision 49)

    // Decision 49 (2026-12-06): 10 posts in 5 minutes per visitor address, all sites together, on every public form.
    // RateLimitByAction582Tests drives the real limiter with the same number.
    [Fact]
    public void The_public_forms_take_ten_posts_in_five_minutes_per_visitor_address_on_all_sites_together()
    {
        var (limit, window) = EndpointRateLimits.Policies[EndpointRateLimits.PublicForm];
        Assert.Equal(10, limit);                                    // (Before: 3.)
        Assert.Equal(TimeSpan.FromMinutes(5), window);
        foreach (var action in new[] { "SubmitLead", "SubmitCustomForm", "SubmitTestimonial", "SubmitLeadForm" })
        {
            var method = typeof(PublicWebsiteController).GetMethod(action)!;
            Assert.Equal(EndpointRateLimits.PublicForm,
                System.Reflection.CustomAttributeExtensions.GetCustomAttribute<EnableRateLimitingAttribute>(method)?.PolicyName);
        }
        // One limit, not one per site: the count is kept per action and visitor address, and the host is no part of it.
        Assert.Contains("ActionOf(context) + \" \" + RateLimitVisitor.Key(context),", Lock583.Read(@"src\IPRO.Web\Infrastructure\EndpointRateLimits.cs"));
    }

    // ---------------------------------------------------------------- TODO 736 (8), review BE-4

    // The platform's send gate holds the confirmation (the hourly sending limit): the row is withdrawn and no email
    // goes. (Before: "/?submitted=newsletter", "check your email".) While it is held, for the time the gate named, no
    // confirmation is tried and every sign-up reads the same sentence: an address already on the adviser's list, a new
    // one, on this adviser's website or another's. (Review fix, batch 24: a new address was still tried, and read
    // "check your email" while a listed one read the refusal.)
    [Fact]
    public async Task A_confirmation_the_send_gate_holds_is_not_answered_check_your_email_and_a_known_address_reads_the_same()
    {
        Assert.Equal("We couldn't send your confirmation email right now. Please try again later.", PublicWebsiteController.ConfirmationEmailNotSentMessage);
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var listedId = await ClientAsync(db, site.AgentId, "listed-b24@example.com");
        await db.Clients.Where(c => c.Id == listedId).ExecuteUpdateAsync(u => u.SetProperty(c => c.IsNewsletterSubscribed, true));
        db.ChangeTracker.Clear();
        var held = new Platform(new TestEmailRecorder { Answer = EmailSendResult.Deferred(TimeSpan.FromMinutes(20)) });

        var late = await SubmitAsync(db, held, site.Host, WebsiteLeadTypes.Newsletter, "new-b24@example.com");
        Assert.Equal("/", late.Url);
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(late.Note));
        Assert.Contains(held.Email.Sent, s => s.To == "new-b24@example.com");            // it was tried
        Assert.False(await db.EmailSignupConfirmations.AnyAsync());                         // and withdrawn, as before
        Assert.True(await db.WebsiteLeads.AnyAsync(l => l.Email == "new-b24@example.com"));   // the adviser still has the lead
        // The adviser's history of the contact says what happened.
        var newId = await db.Clients.Where(c => c.Email == "new-b24@example.com").Select(c => c.Id).SingleAsync();
        var history = await db.ClientComments.AsNoTracking().Where(c => c.ClientId == newId).Select(c => c.Comment).ToListAsync();
        Assert.Contains(history, note => note.Contains("the confirmation email could not be sent just then"));
        Assert.DoesNotContain(history, note => note.Contains("a confirmation email was sent, and they are subscribed"));

        // An address already subscribed needs no email. It reads the same sentence, so the reply tells nobody who is listed.
        var listed = await SubmitAsync(db, held, site.Host, WebsiteLeadTypes.Newsletter, "listed-b24@example.com");
        Assert.Equal("/", listed.Url);
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(listed.Note));
        // A second new address reads it too, and its email is not even tried: the gate named 20 minutes.
        var second = await SubmitAsync(db, held, site.Host, WebsiteLeadTypes.Newsletter, "second-b24@example.com");
        Assert.Equal("/", second.Url);
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(second.Note));
        Assert.Equal(new[] { "new-b24@example.com" }, held.ConfirmationsTo().ToArray());
        Assert.False(await db.EmailSignupConfirmations.AnyAsync());
        Assert.True(await db.WebsiteLeads.AnyAsync(l => l.Email == "second-b24@example.com"));
        // The gate is one for the whole platform: another adviser's website answers the same, without a try.
        var other = await SeedSiteAsync(db);
        var elsewhere = await SubmitAsync(db, held, other.Host, WebsiteLeadTypes.Newsletter, "elsewhere-b24@example.com");
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(elsewhere.Note));
        Assert.Single(held.ConfirmationsTo());
        // A message that sends no confirmation is not affected.
        var contact = await SubmitAsync(db, held, site.Host, WebsiteLeadTypes.Contact, "asker-b24@example.com", message: "Please call me.");
        Assert.Equal("/?submitted=contact", contact.Url);
        Assert.Null(contact.Note);

        // The same server (its memory) with an email service that would send: until the time the gate named is over,
        // a listed address and a new one still read the SAME sentence, and nothing is sent. (Review fix, batch 24:
        // here the new one read "check your email" and the listed one the refusal, which told who is on the list.)
        var early = new Platform(new TestEmailRecorder(), sameServerAs: held);
        var listedAgain = await SubmitAsync(db, early, site.Host, WebsiteLeadTypes.Newsletter, "listed-b24@example.com");
        var fresh = await SubmitAsync(db, early, site.Host, WebsiteLeadTypes.Newsletter, "fresh-b24@example.com");
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(listedAgain.Note));
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(fresh.Note));
        Assert.Equal(listedAgain.Url, fresh.Url);
        Assert.Empty(early.ConfirmationsTo());

        // The time the gate named is over (the memory entry has lapsed): both read the usual reply again, and the new
        // address gets its email.
        held.Cache.Remove(PublicWebsiteController.ConfirmationSendHeldKey);
        var after = await SubmitAsync(db, early, site.Host, WebsiteLeadTypes.Newsletter, "after-b24@example.com");
        Assert.Equal("/?submitted=newsletter", after.Url);
        Assert.Null(after.Note);
        Assert.Equal(new[] { "after-b24@example.com" }, early.ConfirmationsTo().ToArray());
        var listedAfter = await SubmitAsync(db, early, site.Host, WebsiteLeadTypes.Newsletter, "listed-b24@example.com");
        Assert.Equal("/?submitted=newsletter", listedAfter.Url);
        Assert.Null(listedAfter.Note);
    }

    // The memory lasts as long as the gate said, and never longer than an hour.
    [Fact]
    public async Task The_hold_is_remembered_for_the_time_the_gate_named_and_an_hour_at_most()
    {
        Assert.Equal(TimeSpan.FromHours(1), PublicWebsiteController.ConfirmationSendHeldMax);
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        // The gate names a moment: a tenth of a second.
        var brief = new Platform(new TestEmailRecorder { Answer = EmailSendResult.Deferred(TimeSpan.FromMilliseconds(100)) });
        var late = await SubmitAsync(db, brief, site.Host, WebsiteLeadTypes.Newsletter, "brief-b24@example.com");
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(late.Note));
        await Task.Delay(400);
        // (Review fix, batch 24: it was remembered for five minutes at least, whatever the gate said.)
        Assert.False(brief.Cache.TryGetValue(PublicWebsiteController.ConfirmationSendHeldKey, out _));
    }

    // An address the email library will not take (the form's own check lets a comma through). Review fix (batch 24):
    // the library's refusal came back as "not right now", was remembered for the adviser, and any visitor could so
    // make listed addresses read another sentence than new ones. It is a refusal of that one address: not tried, not
    // remembered, and the next sign-ups, listed or new, read the usual reply.
    [Fact]
    public async Task An_address_the_email_library_refuses_is_told_to_that_request_and_changes_nobody_elses_reply()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var listedId = await ClientAsync(db, site.AgentId, "listed-b24@example.com");
        await db.Clients.Where(c => c.Id == listedId).ExecuteUpdateAsync(u => u.SetProperty(c => c.IsNewsletterSubscribed, true));
        db.ChangeTracker.Clear();
        // What the email service answers when its library throws on such an address.
        var picky = new Platform(new TestEmailRecorder { Answer = EmailSendResult.FailedTransient("Email send failed: the address is not a valid email address.") });

        var bad = await SubmitAsync(db, picky, site.Host, WebsiteLeadTypes.Newsletter, "a,b-b24@example.com");
        Assert.Equal("/", bad.Url);
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(bad.Note));
        Assert.Empty(picky.ConfirmationsTo());                               // never handed to the email service
        Assert.False(await db.EmailSignupConfirmations.AnyAsync());            // nothing issued for it
        Assert.False(picky.Cache.TryGetValue(PublicWebsiteController.ConfirmationSendHeldKey, out _));

        var works = new Platform(new TestEmailRecorder(), sameServerAs: picky);
        var listed = await SubmitAsync(db, works, site.Host, WebsiteLeadTypes.Newsletter, "listed-b24@example.com");
        var fresh = await SubmitAsync(db, works, site.Host, WebsiteLeadTypes.Newsletter, "fresh-b24@example.com");
        Assert.Equal("/?submitted=newsletter", listed.Url);
        Assert.Null(listed.Note);
        Assert.Equal("/?submitted=newsletter", fresh.Url);
        Assert.Null(fresh.Note);
        Assert.Equal(new[] { "fresh-b24@example.com" }, works.ConfirmationsTo().ToArray());
    }

    // The provider does not answer. The visitor presses Send again at once (a repeat inside five minutes): it is
    // tried again, and the page still does not say "check your email".
    [Fact]
    public async Task A_provider_failure_is_said_and_said_again_when_the_form_is_sent_again_at_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var listedId = await ClientAsync(db, site.AgentId, "listed-b24@example.com");
        await db.Clients.Where(c => c.Id == listedId).ExecuteUpdateAsync(u => u.SetProperty(c => c.IsNewsletterSubscribed, true));
        db.ChangeTracker.Clear();
        var down = new Platform(new TestEmailRecorder { Answer = EmailSendResult.FailedTransient("Azure email rejected the send. Status: 503.") });

        var first = await SubmitAsync(db, down, site.Host, WebsiteLeadTypes.Newsletter, "retry-b24@example.com");
        Assert.Equal("/", first.Url);                                   // (Before: "/?submitted=newsletter".)
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(first.Note));

        var again = await SubmitAsync(db, down, site.Host, WebsiteLeadTypes.Newsletter, "retry-b24@example.com");
        Assert.Equal("/", again.Url);
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(again.Note));
        Assert.Equal(2, down.ConfirmationsTo().Count);                  // tried both times
        Assert.Equal(1, await db.WebsiteLeads.CountAsync(l => l.Email == "retry-b24@example.com"));
        Assert.False(await db.EmailSignupConfirmations.AnyAsync());

        // Review fix (batch 24): a failure of the provider is told to the request it happened to and is NOT remembered
        // (only the send gate's own hold is). So once the provider answers again, a listed address and a new one read
        // the same usual reply; before, the listed one read the refusal for five more minutes.
        Assert.False(down.Cache.TryGetValue(PublicWebsiteController.ConfirmationSendHeldKey, out _));
        var back = new Platform(new TestEmailRecorder(), sameServerAs: down);
        var listed = await SubmitAsync(db, back, site.Host, WebsiteLeadTypes.Newsletter, "listed-b24@example.com");
        var fresh = await SubmitAsync(db, back, site.Host, WebsiteLeadTypes.Newsletter, "fresh-b24@example.com");
        Assert.Equal("/?submitted=newsletter", listed.Url);
        Assert.Null(listed.Note);
        Assert.Equal("/?submitted=newsletter", fresh.Url);
        Assert.Null(fresh.Note);
    }

    // The provider refuses this one address for good. That request is told; nothing is remembered for the adviser,
    // because the refusal says nothing about the next address.
    [Fact]
    public async Task A_refusal_of_one_address_is_told_to_that_request_only()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var listedId = await ClientAsync(db, site.AgentId, "listed-b24@example.com");
        await db.Clients.Where(c => c.Id == listedId).ExecuteUpdateAsync(u => u.SetProperty(c => c.IsNewsletterSubscribed, true));
        db.ChangeTracker.Clear();
        var refusing = new Platform(new TestEmailRecorder { Answer = EmailSendResult.Failed("Mailbox unavailable") });

        var refused = await SubmitAsync(db, refusing, site.Host, WebsiteLeadTypes.Newsletter, "refused-b24@example.com");
        Assert.Equal("/", refused.Url);
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(refused.Note));

        var listed = await SubmitAsync(db, refusing, site.Host, WebsiteLeadTypes.Newsletter, "listed-b24@example.com");
        Assert.Equal("/?submitted=newsletter", listed.Url);
        Assert.Null(listed.Note);
    }

    // Did You Know: the articles stay held for the click, and the page says the email did not go, also on a repeat.
    [Fact]
    public async Task A_did_you_know_confirmation_that_did_not_go_is_said_too_and_the_articles_stay_held()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var block = await SeedTipsAsync(db, site);
        var held = new Platform(new TestEmailRecorder { Answer = EmailSendResult.Deferred(TimeSpan.FromMinutes(2)) });

        var late = await SubmitAsync(db, held, site.Host, WebsiteLeadTypes.DidYouKnow, "reader-b24@example.com", page: "/tips", didYouKnowBlockId: block);
        Assert.Equal("/tips", late.Url);                                // (Before: "/tips?submitted=didyouknow&q=1".)
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(late.Note));
        var readerId = await db.Clients.Where(c => c.Email == "reader-b24@example.com").Select(c => c.Id).SingleAsync();
        Assert.Equal(new[] { DidYouKnowQueueStatuses.AwaitingConfirmation },
            (await db.DidYouKnowEmailQueueItems.AsNoTracking().Where(q => q.ClientId == readerId).Select(q => q.Status).ToListAsync()).ToArray());

        var again = await SubmitAsync(db, held, site.Host, WebsiteLeadTypes.DidYouKnow, "reader-b24@example.com", page: "/tips", didYouKnowBlockId: block);
        Assert.Equal("/tips", again.Url);
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(again.Note));

        // Review fix (batch 24): while the gate holds, another reader reads the same, and no second email is tried.
        var next = await SubmitAsync(db, held, site.Host, WebsiteLeadTypes.DidYouKnow, "reader2-b24@example.com", page: "/tips", didYouKnowBlockId: block);
        Assert.Equal("/tips", next.Url);
        Assert.Contains(PublicWebsiteController.ConfirmationEmailNotSentMessage, Unescaped(next.Note));
        Assert.Equal(new[] { "reader-b24@example.com" }, held.ConfirmationsTo().ToArray());
    }

    // ---------------------------------------------------------------- TODO 736 (9), review BE-7 (W06-13)

    // The provider's own engagement report (Azure Communication Services): an open or a click in the first minute
    // after the send is the receiving mail system checking the email, and its write-once stamp hid the real open.
    [Fact]
    public async Task An_open_or_click_the_provider_reports_from_the_first_minute_is_not_recorded_and_a_later_one_is()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), EmailTrackingController.ArrivalCheckWindow);
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var sent = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var messageId = "acs-b24-" + Guid.NewGuid().ToString("N")[..12];
        var recipientId = await SeedNewsletterRecipientAsync(db, messageId, sent);

        // Two seconds and five seconds after the send: a gateway opens the email and follows its link.
        Assert.IsType<OkResult>(await PostAzureAsync(db, EngagementReport(messageId, "view", sent.AddSeconds(2))));
        Assert.IsType<OkResult>(await PostAzureAsync(db, EngagementReport(messageId, "click", sent.AddSeconds(5))));
        var row = await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.Id == recipientId);
        Assert.Null(row.OpenedAt);                                      // (Before: opened two seconds after sending.)
        Assert.Null(row.ClickedAt);
        Assert.Equal(NewsLetterRecipientStatus.Sent, row.Status);

        // A delivery report from the same first minute is no engagement: recorded as always.
        Assert.IsType<OkResult>(await PostAzureAsync(db, DeliveryReport(messageId, "Delivered", sent.AddSeconds(3))));
        row = await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.Id == recipientId);
        Assert.Equal(NewsLetterRecipientStatus.Delivered, row.Status);
        Assert.NotNull(row.DeliveredAt);

        // Ten minutes later the reader opens it, then follows a link: both are theirs.
        Assert.IsType<OkResult>(await PostAzureAsync(db, EngagementReport(messageId, "view", sent.AddMinutes(10))));
        Assert.IsType<OkResult>(await PostAzureAsync(db, EngagementReport(messageId, "click", sent.AddMinutes(11))));
        row = await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.Id == recipientId);
        Assert.Equal(sent.AddMinutes(10), row.OpenedAt);
        Assert.Equal(sent.AddMinutes(11), row.ClickedAt);
        Assert.Equal(NewsLetterRecipientStatus.Clicked, row.Status);
    }

    // A row that keeps no send time is recorded as before, and the rule reads each kind's own row.
    [Fact]
    public async Task The_first_minute_rule_needs_the_rows_own_send_time()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var messageId = "acs-b24-" + Guid.NewGuid().ToString("N")[..12];
        var noSendTime = await SeedNewsletterRecipientAsync(db, messageId, sentAt: null);

        Assert.IsType<OkResult>(await PostAzureAsync(db, EngagementReport(messageId, "view", at)));
        Assert.Equal(at, (await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.Id == noSendTime)).OpenedAt);

        var timed = await SeedNewsletterRecipientAsync(db, "acs-b24-" + Guid.NewGuid().ToString("N")[..12], at);
        var match = new EmailEventCorrelation.TrackedMatch(EmailEventCorrelation.TrackedKind.Newsletter, timed, null);
        Assert.True(await AzureEmailEventsController.IsArrivalCheckAsync(db, match, at.AddSeconds(59)));
        Assert.True(await AzureEmailEventsController.IsArrivalCheckAsync(db, match, at.AddSeconds(-5)));     // reported before the row was stamped
        Assert.False(await AzureEmailEventsController.IsArrivalCheckAsync(db, match, at.AddSeconds(60)));
        // Review fix (batch 24, finding 9): "before" is the moment of stamping, not any earlier time. An action timed
        // well before the row's send time (a row stamped again by a later send) is the reader's, and is recorded.
        Assert.Equal(TimeSpan.FromMinutes(5), AzureEmailEventsController.ArrivalCheckBeforeSend);
        Assert.True(await AzureEmailEventsController.IsArrivalCheckAsync(db, match, at.AddMinutes(-4)));
        Assert.False(await AzureEmailEventsController.IsArrivalCheckAsync(db, match, at.AddMinutes(-6)));
        // Another kind's row with the same number is another row: no such card, so nothing to compare with.
        Assert.False(await AzureEmailEventsController.IsArrivalCheckAsync(db,
            new EmailEventCorrelation.TrackedMatch(EmailEventCorrelation.TrackedKind.ECard, timed, null), at.AddSeconds(2)));
    }

    // ---------------------------------------------------------------- W02-23

    // A file whose first row names no email column: another program's own headings, or no heading row at all.
    // (Before: every row skipped, "0 imported, 2 skipped, 0 errors" and no reason.)
    [Theory]
    [InlineData("Name,Given Name,Family Name,E-mail 1 - Value\r\nPat Lee,Pat,Lee,pat-b24@example.com\r\nBo Ng,Bo,Ng,bo-b24@example.com\r\n")]
    [InlineData("Pat,Lee,pat-b24@example.com\r\nBo,Ng,bo-b24@example.com\r\nCy,Dee,cy-b24@example.com\r\n")]
    public async Task A_file_with_no_email_column_is_answered_with_the_reason(string text)
    {
        var result = await Importer().ImportCsvAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), 7);
        Assert.Equal((0, 0, 0), (result.Imported, result.Skipped, result.Errors));
        Assert.Equal(new[] { ContactImporter.NoEmailColumnMessage }, result.Messages);
        Assert.Empty(result.Clients);
        Assert.Contains("none of them is Email", ContactImporter.NoEmailColumnMessage);
    }

    [Fact]
    public async Task The_import_page_says_a_file_has_no_email_column_instead_of_import_complete()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b24-noemail", "b24-noemail@example.com");
        await using var db = testDb.CreateContext();
        var controller = Clients(db, agentId);

        Assert.IsType<RedirectToActionResult>(await controller.ImportCsv(Csv("Name,Phone\r\nPat Lee,416-555-0100\r\n")));
        Assert.Equal(ContactImporter.NoEmailColumnMessage, controller.TempData["Error"]);
        Assert.Null(controller.TempData["Success"]);
        Assert.Equal(0, await db.Clients.CountAsync());
    }

    // The result says why each skipped row was skipped. (Before: "5 skipped" and no more.)
    [Fact]
    public async Task The_import_says_why_rows_were_skipped_and_names_a_date_of_birth_it_could_not_read()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b24-import", "b24-import@example.com");
        await using var db = testDb.CreateContext();
        db.Add(new Client { AgentUserId = agentId, FirstName = "Kim", LastName = "Reader", Email = "kim-b24@example.com", Country = "Canada" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var controller = Clients(db, agentId);
        var text = "First Name,Last Name,Email,Date of Birth\r\n" +
                   "Pat,Lee,pat-b24@example.com,1975-12-01\r\n" +      // imported
                   "Ann,Roe,,\r\n" +                                   // no email address
                   "Bo,,bo-b24@example.com,\r\n" +                     // no last name
                   "Kim,Reader,KIM-b24@example.com,\r\n" +             // already a client
                   "Pat,Lee,pat-b24@example.com,\r\n" +                // in the file twice
                   "Cy,Dee,not-an-email,\r\n" +                        // not an email address
                   "Di,Fox,di-b24@example.com,31/02/1970\r\n";         // imported; no such date

        Assert.IsType<RedirectToActionResult>(await controller.ImportCsv(Csv(text)));

        Assert.Null(controller.TempData["Error"]);
        var message = Assert.IsType<string>(controller.TempData["Success"]);
        Assert.StartsWith("Import complete: 2 imported, 5 skipped, 0 errors.", message);
        Assert.Contains(" Skipped: 1 with no email address; 1 with no first name or no last name; 2 already among your clients, or in the file twice; 1 with an email address that is not valid.", message);
        Assert.Contains("the date of birth 31/02/1970 could not be read as a date, so it was left blank", message);
        var saved = await db.Clients.AsNoTracking().Where(c => c.AgentUserId == agentId).OrderBy(c => c.Email).ToListAsync();
        Assert.Equal(new[] { "di-b24@example.com", "kim-b24@example.com", "pat-b24@example.com" }, saved.Select(c => c.Email).ToArray());
        Assert.Null(saved[0].DateOfBirth);
        Assert.Equal(new DateTime(1975, 12, 1), saved[2].DateOfBirth);

        // Nothing skipped, nothing said.
        Assert.Equal(string.Empty, ClientsController.ImportSkipNote(0, 0, 0, 0, 0));
        Assert.Equal(" Skipped: 3 over your package's contact limit.", ClientsController.ImportSkipNote(0, 0, 0, 0, 3));
    }

    // ---------------------------------------------------------------- W02-24

    // A date of birth that is no date at all was left blank with nothing said; one that could be read either way
    // has been named since batch 20 (U01-22). An empty birthday, also as Outlook writes it, is still not a problem.
    [Fact]
    public async Task A_date_of_birth_that_is_no_date_is_named_and_an_empty_one_is_not()
    {
        var text = "First Name,Last Name,Email,Date of Birth\r\n" +
                   "Pat,Lee,pat-b24@example.com,31/02/1970\r\n" +      // row 2: no such day
                   "Bo,Ng,bo-b24@example.com,unknown\r\n" +            // row 3: a word
                   "Cy,Dee,cy-b24@example.com,25569\r\n" +             // row 4: a spreadsheet's day number
                   "Di,Fox,di-b24@example.com,0/0/00\r\n" +            // Outlook's empty birthday
                   "Ed,Gee,ed-b24@example.com,\r\n" +                  // none
                   "Flo,Hay,flo-b24@example.com,1970-04-03\r\n";       // read
        var result = await Importer().ImportCsvAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), 7);

        Assert.Equal((6, 0, 0), (result.Imported, result.Skipped, result.Errors));
        Assert.Equal(new DateTime(1970, 4, 3), result.Clients.Single(c => c.FirstName == "Flo").DateOfBirth);
        Assert.All(result.Clients.Where(c => c.FirstName != "Flo"), c => Assert.Null(c.DateOfBirth));
        Assert.Equal(3, result.Messages.Count);                         // (Before: none.)
        Assert.StartsWith("Row 2: the date of birth 31/02/1970 could not be read as a date", result.Messages[0]);
        Assert.StartsWith("Row 3: the date of birth unknown could not be read as a date", result.Messages[1]);
        Assert.StartsWith("Row 4: the date of birth 25569 could not be read as a date", result.Messages[2]);

        Assert.True(ContactImporter.IsBlankBirthDate(null));
        Assert.True(ContactImporter.IsBlankBirthDate("  "));
        Assert.True(ContactImporter.IsBlankBirthDate("0/0/00"));
        Assert.True(ContactImporter.IsBlankBirthDate("00-00-0000"));
        Assert.False(ContactImporter.IsBlankBirthDate("10/10/00"));
    }

    // ---------------------------------------------------------------- harness

    // One platform: the websites of several advisers share its memory, its keys and its email service. A second one
    // made with sameServerAs is the same server (memory and keys) with another email service behind it.
    private sealed class Platform
    {
        public Platform(TestEmailRecorder? email = null, Platform? sameServerAs = null)
        {
            Email = email ?? new TestEmailRecorder();
            Cache = sameServerAs?.Cache ?? new MemoryCache(new MemoryCacheOptions());
            Keys = sameServerAs?.Keys ?? new EphemeralDataProtectionProvider();
        }

        public IMemoryCache Cache { get; }
        public IDataProtectionProvider Keys { get; }
        public TestEmailRecorder Email { get; }

        // Every confirmation email tried, sent or not (the recorder notes the attempt before it answers).
        public List<string> ConfirmationsTo() => Email.Sent
            .Where(m => m.Tags != null && m.Tags.TryGetValue("ipro_entity", out var entity) && entity == "signup_confirmation")
            .Select(m => m.To)
            .ToList();
    }

    private sealed record SeededSite(int AgentId, int WebsiteId, string Host);

    // Where the visitor is sent, and the note a turned-down form carries (null when the form was taken).
    private sealed record Answer(string Url, string? Note);

    // A published website on its own proven domain, as Batch23PublicTests seeds one.
    private static async Task<SeededSite> SeedSiteAsync(IPRODbContext db)
    {
        var tag = Guid.NewGuid().ToString("N");
        var host = $"b24-{tag}"[..14] + ".example.com";
        var agent = new AgentUser
        {
            UserName = $"b24-{tag}"[..20], Email = $"b24-{tag}"[..14] + "@example.com",
            FirstName = "Dana", LastName = "Rivers", CompanyName = "Rivers Financial",
            DomainName = $"b24-{tag}"[..24], Country = "Canada", Province = "Ontario"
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

    private static async Task<int> ClientAsync(IPRODbContext db, int agentId, string email)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Re", LastName = "Cipient", Email = email, Country = "Canada" };
        db.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
    }

    private static EmailConsentService Consent(IPRODbContext db, IConfiguration? configuration = null) =>
        new(db, configuration ?? new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static PublicWebsiteController Public(IPRODbContext db, Platform platform, string host, string visitor)
    {
        db.ChangeTracker.Clear();   // another request
        var controller = new PublicWebsiteController(db, new Lock583.GrantAll(), platform.Email, NullLogger<PublicWebsiteController>.Instance,
            new ConfigurationBuilder().Build(), platform.Keys, null!, platform.Cache, Consent(db));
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
        string visitor = "203.0.113.24", string page = "/", int? didYouKnowBlockId = null, string? message = null)
    {
        var controller = Public(db, platform, host, visitor);
        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
        var result = await controller.SubmitLead(new WebsiteLeadFormViewModel
        {
            SubmissionType = type, ReturnPath = page,
            FirstName = "Dana", LastName = "Rivers", Email = email, ConsentGiven = true,
            Message = message ?? string.Empty,
            DidYouKnowBlockId = didYouKnowBlockId,
            FormStartedAt = drawn,
            CaptchaToken = platform.Keys.CreateProtector("IPRO.Web.PublicWebsite.Captcha.v1").Protect($"7|{drawn}|{Guid.NewGuid():N}"),
            CaptchaAnswer = "7"
        });
        db.ChangeTracker.Clear();   // the next post is another request
        return new Answer(Assert.IsType<LocalRedirectResult>(result).Url, controller.TempData[PublicFormRetry.NoteKey] as string);
    }

    // The note is JSON: its apostrophe is escaped.
    private static string Unescaped(string? jsonNote) => System.Text.RegularExpressions.Regex.Unescape(jsonNote ?? string.Empty);

    // A newsletter recipient whose email the provider accepted under `messageId`, sent at `sentAt` (null: no send time kept).
    private static async Task<int> SeedNewsletterRecipientAsync(IPRODbContext db, string messageId, DateTime? sentAt)
    {
        var tag = Guid.NewGuid().ToString("N");
        var agent = new AgentUser
        {
            UserName = $"b24e-{tag}"[..20], Email = $"b24e-{tag}"[..14] + "@example.com",
            FirstName = "Batch", LastName = "Twentyfour", CompanyName = "Twentyfour Co",
            DomainName = $"b24e-{tag}"[..24], Country = "Canada", Province = "Ontario",
            TrialEndsAt = DateTime.UtcNow.AddDays(10)
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var newsletter = new NewsLetter { AgentUserId = agent.Id, Subject = "December", HtmlBody = "<p>x</p>" };
        db.Add(newsletter);
        await db.SaveChangesAsync();
        var client = new Client { AgentUserId = agent.Id, FirstName = "C", LastName = "Reader", Email = $"r-{tag}"[..12] + "@example.com" };
        db.Add(client);
        await db.SaveChangesAsync();
        var recipient = new NewsLetterRecipient
        {
            NewsLetterId = newsletter.Id, ClientId = client.Id, Email = client.Email, RecipientName = "C",
            UnsubscribeToken = Guid.NewGuid().ToString("N"), SendGridMessageId = messageId,
            Status = NewsLetterRecipientStatus.Sent, SentAt = sentAt
        };
        db.Add(recipient);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return recipient.Id;
    }

    private static string Stamp(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string EngagementReport(string messageId, string engagementType, DateTime at) =>
        JsonSerializer.Serialize(new object[]
        {
            new Dictionary<string, object>
            {
                ["eventType"] = "Microsoft.Communication.EmailEngagementTrackingReportReceived",
                ["data"] = new Dictionary<string, object>
                {
                    ["messageId"] = messageId,
                    ["engagementType"] = engagementType,
                    ["userActionTimeStamp"] = Stamp(at),
                },
            },
        });

    private static string DeliveryReport(string messageId, string status, DateTime at) =>
        JsonSerializer.Serialize(new object[]
        {
            new Dictionary<string, object>
            {
                ["eventType"] = "Microsoft.Communication.EmailDeliveryReportReceived",
                ["data"] = new Dictionary<string, object>
                {
                    ["messageId"] = messageId,
                    ["status"] = status,
                    ["deliveryStatusDetails"] = new Dictionary<string, string> { ["statusMessage"] = "ok" },
                    ["deliveryAttemptTimeStamp"] = Stamp(at),
                },
            },
        });

    // One call of Azure's event endpoint, as Batch17EmailTests makes it.
    private static async Task<IActionResult> PostAzureAsync(IPRODbContext db, string body)
    {
        db.ChangeTracker.Clear();   // another request
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Email:AzureEventWebhookSecret"] = AzureSecret })
            .Build();
        var consent = Consent(db, config);
        var controller = new AzureEmailEventsController(db, new NewsLetterService(new UnitOfWork(db), consent, db),
            new EmailDeliveryTracker(db, NullLogger<EmailDeliveryTracker>.Instance, consent), consent, config,
            NullLogger<AzureEmailEventsController>.Instance);
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString("?secret=" + Uri.EscapeDataString(AzureSecret));
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        http.Request.ContentLength = Encoding.UTF8.GetByteCount(body);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        var result = await controller.Index();
        db.ChangeTracker.Clear();
        return result;
    }

    private static ContactImporter Importer() => new(NullLogger<ContactImporter>.Instance);

    // The adviser's Clients pages with the real importer, signed in as `agentId`.
    private static ClientsController Clients(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new ClientsController(null!, Importer(), new UnitOfWork(db), db, new Lock583.GrantAll(), null!, null!, null!,
                new EphemeralDataProtectionProvider(), Lock583.Config, null!),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString(CultureInfo.InvariantCulture))));

    private static IFormFile Csv(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "clients.csv");
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
