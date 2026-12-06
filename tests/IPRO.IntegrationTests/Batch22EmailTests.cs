using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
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

// 683 (audit 2026-11-26) batch 22, group D: sign-up confirmations, opt-outs, email events and newsletter pages.
//   EML-5   a confirmation whose email failed stayed, and blocked a new one for a day
//   EML-7   held articles: a newsletter click did not release them, old ones stayed for ever, and a held row was due
//           a minute later (a build from before 678 would have sent it unconfirmed)
//   EML-8   two sign-ups at once each sent a confirmation; unpressed rows were never removed; the hourly count had no
//           index (the index is the coordinator's: IPRODbContext and StartupSchemaRepair)
//   EML-9   a website form post read all of the adviser's kept opt-outs
//   L01-22  the same, for one new contact: one address is looked up
//   W07-09  the host lookup compared LOWER() of each column, so no index was used (indexes: the coordinator's)
//   L01-11  two first emails to one client at once each used their own unsubscribe token
//   W05-20  unknown unsubscribe tokens scanned the enrollments table (the index is the coordinator's)
//   W05-26  newsletter pages loaded whole subscriber, recipient and newsletter rows they do not show
// W06-17 was already fixed by W06-02 (a35bc63d): SuppressUntrackedAsync no longer returns early for an opted-out client.
public class Batch22EmailTests
{
    private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";

    // ---- EML-5 ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_confirmation_whose_email_failed_is_withdrawn_so_the_next_sign_up_sends_one()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform(new TestEmailRecorder { Answer = EmailSendResult.Failed("Mailbox unavailable") });

        await PostLeadAsync(db, platform, site.Host, WebsiteLeadTypes.Newsletter, "failed-b22@example.com");

        var contact = await db.Clients.AsNoTracking().SingleAsync(c => c.AgentUserId == site.AgentId && c.Email == "failed-b22@example.com");
        Assert.Contains(platform.Email.Sent, s => s.To == "failed-b22@example.com");          // it was tried
        // Before: the unsent request stayed, and RequestAsync answered "one is already waiting" for a day.
        Assert.False(await db.EmailSignupConfirmations.AnyAsync(c => c.ClientId == contact.Id));
        Assert.NotNull(await SignupConfirmations.RequestAsync(db, await db.Clients.SingleAsync(c => c.Id == contact.Id),
            EmailSignupKinds.Newsletter, site.Host, DateTime.UtcNow));
    }

    [Fact]
    public async Task Withdrawing_removes_only_an_unpressed_confirmation()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await AgentAsync(db);
        var clientId = await ClientAsync(db, agentId, "withdraw-b22@example.com");
        var now = DateTime.UtcNow;

        var token = await SignupConfirmations.RequestAsync(db, await db.Clients.SingleAsync(c => c.Id == clientId), EmailSignupKinds.Newsletter, "site.example.com", now);
        Assert.NotNull(token);
        Assert.Equal(1, await SignupConfirmations.WithdrawAsync(db, token!));
        Assert.False(await db.EmailSignupConfirmations.AnyAsync(c => c.ClientId == clientId));

        // A pressed one is the record of the person's consent: never withdrawn.
        var pressed = await SignupConfirmations.RequestAsync(db, await db.Clients.SingleAsync(c => c.Id == clientId), EmailSignupKinds.Newsletter, "site.example.com", now);
        await SignupConfirmations.ConfirmAsync(db, Consent(db), (await SignupConfirmations.FindAsync(db, pressed, now))!, now);
        Assert.Equal(0, await SignupConfirmations.WithdrawAsync(db, pressed!));
        Assert.True(await db.EmailSignupConfirmations.AnyAsync(c => c.ClientId == clientId && c.ConfirmedAt != null));
    }

    // ---- EML-7 ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_newsletter_click_also_lets_the_held_articles_go()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await AgentAsync(db);
        var clientId = await ClientAsync(db, agentId, "both-b22@example.com");
        var now = DateTime.UtcNow;
        var articles = await ArticlesAsync(db, agentId, 2);
        foreach (var a in articles)
            db.DidYouKnowEmailQueueItems.Add(new DidYouKnowEmailQueueItem { ArticleId = a.Id, ClientId = clientId, ScheduledForUtc = SignupConfirmations.HeldUntil, Status = DidYouKnowQueueStatuses.AwaitingConfirmation, CreatedAt = now });
        await db.SaveChangesAsync();

        var token = await SignupConfirmations.RequestAsync(db, await db.Clients.SingleAsync(c => c.Id == clientId), EmailSignupKinds.Newsletter, "site.example.com", now);
        Assert.Equal(SignupConfirmations.Outcome.Subscribed,
            await SignupConfirmations.ConfirmAsync(db, Consent(db), (await SignupConfirmations.FindAsync(db, token, now))!, now));

        db.ChangeTracker.Clear();
        var items = await db.DidYouKnowEmailQueueItems.AsNoTracking().Where(q => q.ClientId == clientId).ToListAsync();
        Assert.Equal(2, items.Count);
        Assert.All(items, q => Assert.Equal(DidYouKnowQueueStatuses.Queued, q.Status));   // before: still held
        Assert.All(items, q => Assert.True(q.ScheduledForUtc < now.AddHours(1)));
    }

    [Fact]
    public async Task A_newsletter_click_of_someone_opted_out_before_it_sends_no_held_articles()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await AgentAsync(db);
        var clientId = await ClientAsync(db, agentId, "wayback-b22@example.com");
        var now = DateTime.UtcNow;
        var article = (await ArticlesAsync(db, agentId, 1)).Single();
        // Opted out first; the articles asked for afterwards are held (the Did You Know form does not check the
        // opt-out, and sends no confirmation for it). The opt-out did not retire them: they came after it.
        await Consent(db).SuppressAllAsync(await db.Clients.SingleAsync(c => c.Id == clientId), "link");
        var held = new DidYouKnowEmailQueueItem { ArticleId = article.Id, ClientId = clientId, ScheduledForUtc = SignupConfirmations.HeldUntil, Status = DidYouKnowQueueStatuses.AwaitingConfirmation, CreatedAt = now };
        db.DidYouKnowEmailQueueItems.Add(held);
        await db.SaveChangesAsync();

        var token = await SignupConfirmations.RequestAsync(db, await db.Clients.SingleAsync(c => c.Id == clientId), EmailSignupKinds.Newsletter, "site.example.com", now);
        Assert.Equal(SignupConfirmations.Outcome.Subscribed,
            await SignupConfirmations.ConfirmAsync(db, Consent(db), (await SignupConfirmations.FindAsync(db, token, now))!, now));

        db.ChangeTracker.Clear();
        // The newsletter's click lifts the opt-out, but the articles held while opted out stay held. (Without the
        // guard they were released.)
        Assert.Null((await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId)).EmailOptOutAt);
        var still = await db.DidYouKnowEmailQueueItems.AsNoTracking().SingleAsync(q => q.Id == held.Id);
        Assert.Equal(DidYouKnowQueueStatuses.AwaitingConfirmation, still.Status);
        Assert.Equal(SignupConfirmations.HeldUntil, still.ScheduledForUtc);
    }

    [Fact]
    public async Task A_held_article_is_due_in_2100_until_the_click_gives_it_a_time()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedSiteAsync(db);
        var platform = new Platform();
        var blockId = await DidYouKnowBlockAsync(db, site);

        await PostLeadAsync(db, platform, site.Host, WebsiteLeadTypes.DidYouKnow, "curious-b22@example.com", didYouKnowBlockId: blockId);

        var contactId = await db.Clients.AsNoTracking().Where(c => c.Email == "curious-b22@example.com").Select(c => c.Id).SingleAsync();
        var held = await db.DidYouKnowEmailQueueItems.AsNoTracking().SingleAsync(q => q.ClientId == contactId);
        Assert.Equal(DidYouKnowQueueStatuses.AwaitingConfirmation, held.Status);
        Assert.Equal(SignupConfirmations.HeldUntil, held.ScheduledForUtc);   // before: a minute after the request
        Assert.Contains(platform.Email.Sent, s => s.To == "curious-b22@example.com");

        var now = DateTime.UtcNow;
        Assert.Equal(1, await SignupConfirmations.ReleaseHeldArticlesAsync(db, contactId, now));
        db.ChangeTracker.Clear();
        var released = await db.DidYouKnowEmailQueueItems.AsNoTracking().SingleAsync(q => q.ClientId == contactId);
        Assert.Equal(DidYouKnowQueueStatuses.Queued, released.Status);
        Assert.True(released.ScheduledForUtc < now.AddHours(1));
    }

    // ---- EML-7, EML-8: the nightly clean-up -----------------------------------------------------------------

    [Fact]
    public async Task The_sweep_removes_old_held_articles_and_expired_unpressed_links_and_keeps_every_consent()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await AgentAsync(db);
        var clientId = await ClientAsync(db, agentId, "sweep-b22@example.com");
        var now = DateTime.UtcNow;
        var articles = await ArticlesAsync(db, agentId, 3);
        var oldHeld = new DidYouKnowEmailQueueItem { ArticleId = articles[0].Id, ClientId = clientId, ScheduledForUtc = SignupConfirmations.HeldUntil, Status = DidYouKnowQueueStatuses.AwaitingConfirmation, CreatedAt = now.AddDays(-SignupConfirmations.LinkDays - 1) };
        var newHeld = new DidYouKnowEmailQueueItem { ArticleId = articles[1].Id, ClientId = clientId, ScheduledForUtc = SignupConfirmations.HeldUntil, Status = DidYouKnowQueueStatuses.AwaitingConfirmation, CreatedAt = now.AddDays(-1) };
        var oldQueued = new DidYouKnowEmailQueueItem { ArticleId = articles[2].Id, ClientId = clientId, ScheduledForUtc = now.AddDays(-20), Status = DidYouKnowQueueStatuses.Sent, SentAtUtc = now.AddDays(-20), CreatedAt = now.AddDays(-20) };
        db.DidYouKnowEmailQueueItems.AddRange(oldHeld, newHeld, oldQueued);
        var expired = Confirmation(agentId, clientId, createdAt: now.AddDays(-10), confirmedAt: null);
        var consent = Confirmation(agentId, clientId, createdAt: now.AddDays(-30), confirmedAt: now.AddDays(-29));
        // A link still working, of another contact (this one's own working link would keep its held rows: the test below).
        var otherId = await ClientAsync(db, agentId, "sweep-other-b22@example.com");
        var live = Confirmation(agentId, otherId, createdAt: now.AddDays(-2), confirmedAt: null);
        db.EmailSignupConfirmations.AddRange(expired, live, consent);
        await db.SaveChangesAsync();

        var (heldArticles, confirmations) = await SignupConfirmations.SweepAsync(db, now);
        Assert.Equal(1, heldArticles);
        Assert.Equal(1, confirmations);

        db.ChangeTracker.Clear();
        var items = await db.DidYouKnowEmailQueueItems.AsNoTracking().Where(q => q.ClientId == clientId).Select(q => q.Id).ToListAsync();
        Assert.Equal(new[] { newHeld.Id, oldQueued.Id }.OrderBy(i => i), items.OrderBy(i => i));
        var rows = await db.EmailSignupConfirmations.AsNoTracking().Where(c => c.ClientId == clientId || c.ClientId == otherId).Select(c => c.Id).ToListAsync();
        Assert.Equal(new[] { live.Id, consent.Id }.OrderBy(i => i), rows.OrderBy(i => i));

        // A second run finds nothing more.
        Assert.Equal((0, 0), await SignupConfirmations.SweepAsync(db, now));
    }

    // A later request sends a new link for articles already held (PublicWebsiteController, heldBefore > 0). While that
    // link still works, its click must find them: the sweep keeps them, however old the held rows are.
    [Fact]
    public async Task The_sweep_keeps_old_held_articles_while_the_contact_has_a_link_that_still_works()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await AgentAsync(db);
        var clientId = await ClientAsync(db, agentId, "relinked-b22@example.com");
        var now = DateTime.UtcNow;
        var article = (await ArticlesAsync(db, agentId, 1)).Single();
        var oldHeld = new DidYouKnowEmailQueueItem { ArticleId = article.Id, ClientId = clientId, ScheduledForUtc = SignupConfirmations.HeldUntil, Status = DidYouKnowQueueStatuses.AwaitingConfirmation, CreatedAt = now.AddDays(-SignupConfirmations.LinkDays - 2) };
        db.DidYouKnowEmailQueueItems.Add(oldHeld);
        var firstLink = Confirmation(agentId, clientId, createdAt: now.AddDays(-SignupConfirmations.LinkDays - 2), confirmedAt: null);   // expired
        firstLink.Kind = EmailSignupKinds.DidYouKnow;
        var laterLink = Confirmation(agentId, clientId, createdAt: now.AddDays(-3), confirmedAt: null);                                // still works
        laterLink.Kind = EmailSignupKinds.DidYouKnow;
        db.EmailSignupConfirmations.AddRange(firstLink, laterLink);
        await db.SaveChangesAsync();

        Assert.Equal((0, 1), await SignupConfirmations.SweepAsync(db, now));   // before: (1, 1), the held article gone
        db.ChangeTracker.Clear();
        Assert.True(await db.DidYouKnowEmailQueueItems.AnyAsync(q => q.Id == oldHeld.Id && q.Status == DidYouKnowQueueStatuses.AwaitingConfirmation));

        // Once that link has expired too, the next night removes them.
        Assert.Equal((1, 1), await SignupConfirmations.SweepAsync(db, now.AddDays(SignupConfirmations.LinkDays)));
        Assert.False(await db.DidYouKnowEmailQueueItems.AnyAsync(q => q.Id == oldHeld.Id));
    }

    // Wired by the coordinator (hand-over D): the nightly recycle-bin job runs the sweep. No new recurring job.
    [Fact]
    public void The_nightly_recycle_bin_job_runs_the_sign_up_sweep()
    {
        Assert.Contains("SignupConfirmations.SweepAsync(_db, now)", Read(@"src\IPRO.Scheduler\ClientRecycleBinPurgeJob.cs"));
    }

    // ---- EML-8 ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_sign_ups_at_the_same_moment_send_one_confirmation()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var setup = testDb.CreateContext();
        var agentId = await AgentAsync(setup);
        var clientId = await ClientAsync(setup, agentId, "twice-b22@example.com");
        var now = DateTime.UtcNow;

        await using var first = testDb.CreateContext();
        await using var second = testDb.CreateContext();
        var firstClient = await first.Clients.SingleAsync(c => c.Id == clientId);
        var secondClient = await second.Clients.SingleAsync(c => c.Id == clientId);

        // The second request is inside its own work and holds the adviser's row; the first must wait for it.
        await using (var other = await second.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted))
        {
            await second.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {agentId} FOR UPDATE");
            var waiting = SignupConfirmations.RequestAsync(first, firstClient, EmailSignupKinds.Newsletter, "site.example.com", now);
            await Task.WhenAny(waiting, Task.Delay(1500));
            Assert.False(waiting.IsCompleted);   // before: it read "nothing waiting" at once and sent its own

            Assert.NotNull(await SignupConfirmations.RequestAsync(second, secondClient, EmailSignupKinds.Newsletter, "site.example.com", now));
            await other.CommitAsync();
            Assert.Null(await waiting);           // it sees the other one's confirmation and sends nothing
        }

        Assert.Equal(1, await setup.EmailSignupConfirmations.AsNoTracking().CountAsync(c => c.ClientId == clientId));
    }

    // The coordinator's index (hand-over D): the hourly count reads by adviser and time.
    [Fact]
    public async Task The_hourly_count_has_its_index_from_the_model_and_from_the_start_up_step()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await AssertStepAddsIndexAsync(db, "EmailSignupConfirmations", "AgentUserId,CreatedAt",
            () => StartupSchemaRepair.EnsureEmailSignupConfirmationSchemaAsync(db));
    }

    // ---- EML-9, L01-22 --------------------------------------------------------------------------------------

    [Fact]
    public async Task One_address_finds_its_kept_opt_out_and_nobody_elses()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await AgentAsync(db);
        var otherAgentId = await AgentAsync(db);
        var optedOutAt = new DateTime(2026, 10, 2, 9, 0, 0, DateTimeKind.Utc);
        db.ContactEmailSuppressions.Add(new ContactEmailSuppression
        {
            AgentUserId = agentId, EmailHash = ContactOptOuts.Hash(agentId, "kept-b22@example.com"), OptedOutAt = optedOutAt, Source = "link"
        });
        await db.SaveChangesAsync();

        var kept = await ContactOptOuts.ForAddressAsync(db, agentId, "  Kept-B22@Example.com ");
        Assert.NotNull(kept);
        Assert.Equal(optedOutAt, kept!.OptedOutAt);
        Assert.Equal("link", kept.Source);
        Assert.Null(await ContactOptOuts.ForAddressAsync(db, otherAgentId, "kept-b22@example.com"));   // another adviser's
        Assert.Null(await ContactOptOuts.ForAddressAsync(db, agentId, "someone-else-b22@example.com"));
        Assert.Null(await ContactOptOuts.ForAddressAsync(db, agentId, "  "));

        var added = new Client { AgentUserId = agentId, Email = "kept-b22@example.com", IsNewsletterSubscribed = true };
        Assert.True(await ContactOptOuts.ApplyKeptAsync(db, added));
        Assert.Equal(optedOutAt, added.EmailOptOutAt);
        Assert.False(added.IsNewsletterSubscribed);
        Assert.False(await ContactOptOuts.ApplyKeptAsync(db, new Client { AgentUserId = otherAgentId, Email = "kept-b22@example.com" }));
    }

    [Fact]
    public async Task One_address_finds_the_opt_out_of_a_deleted_contacts_snapshot_by_mailbox()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await AgentAsync(db);
        var optedOutAt = new DateTime(2026, 9, 2, 8, 30, 0, DateTimeKind.Utc);
        var deleted = new Client { AgentUserId = agentId, FirstName = "Pat", LastName = "Lee", Email = "Pat.Lee+news@gmail.com", EmailOptOutAt = optedOutAt, EmailOptOutSource = "bounced:hard" };
        var plain = new Client { AgentUserId = agentId, FirstName = "Sam", LastName = "Fox", Email = "samfox.b22@gmail.com" };
        db.AddRange(deleted, plain);
        await db.SaveChangesAsync();
        await ClientRecycleBin.DeleteToBinAsync(db, deleted.Id);
        await ClientRecycleBin.DeleteToBinAsync(db, plain.Id);
        db.ChangeTracker.Clear();

        // Another spelling of the same Gmail mailbox, as ForAgentAsync compares (Hash).
        var kept = await ContactOptOuts.ForAddressAsync(db, agentId, "patlee@googlemail.com");
        Assert.NotNull(kept);
        Assert.Equal(optedOutAt, kept!.OptedOutAt);
        Assert.Equal("bounced:hard", kept.Source);
        Assert.Equal(kept, (await ContactOptOuts.ForAgentAsync(db, agentId))[ContactOptOuts.Hash(agentId, "patlee@gmail.com")]);
        // A deleted contact who never opted out leaves nothing to keep.
        Assert.Null(await ContactOptOuts.ForAddressAsync(db, agentId, "samfox.b22@gmail.com"));
    }

    [Fact]
    public void A_website_form_post_reads_only_its_own_address()
    {
        var source = Read(@"src\IPRO.Web\Controllers\PublicWebsiteController.cs");
        var keep = Slice(source, "private async Task KeepEarlierOptOutAsync(Client client)", "\n    }");
        Assert.Contains("ContactOptOuts.ApplyKeptAsync(_db, client)", keep);
        Assert.DoesNotContain("ContactOptOuts.ForAgentAsync", source);
    }

    // ---- W07-09 ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_host_lookup_compares_the_columns_as_stored_and_still_ignores_case()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var site = await SeedSiteAsync(db, host: $"WWW.Upper-{tag}.Example.COM");

        Assert.Equal(site.WebsiteId, (await FindWebsiteAsync(db, $"www.upper-{tag}.example.com"))?.Id);
        Assert.Equal(site.WebsiteId, (await FindWebsiteAsync(db, $"upper-{tag}.example.com"))?.Id);
        Assert.Null(await FindWebsiteAsync(db, $"www.nobody-{tag}.example.com"));

        var body = Slice(Read(@"src\IPRO.Web\Controllers\PublicWebsiteController.cs"),
            "private async Task<IPRO.Entities.AgentWebsite?> FindWebsiteForHostRawAsync(", "private async Task<IActionResult> BuildWebsiteViewAsync(");
        Assert.DoesNotContain(".ToLower()", body);
    }

    // The coordinator's indexes (hand-over D): the two AgentDomains columns the lookup reads with no index.
    [Fact]
    public async Task The_domain_columns_the_host_lookup_reads_have_their_indexes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await AssertStepAddsIndexAsync(db, "AgentDomains", "RootDomain", () => StartupSchemaRepair.EnsureAdviserIndexesAsync(db));
        await AssertStepAddsIndexAsync(db, "AgentDomains", "WwwDomain", () => StartupSchemaRepair.EnsureAdviserIndexesAsync(db));
    }

    // ---- L01-11 ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_first_emails_at_once_use_the_one_stored_unsubscribe_token()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var setup = testDb.CreateContext();
        var agentId = await AgentAsync(setup);
        var clientId = await ClientAsync(setup, agentId, "token-b22@example.com");

        // Two senders, each with the client as it was before either wrote a token.
        await using var first = testDb.CreateContext();
        await using var second = testDb.CreateContext();
        var a = await first.Clients.SingleAsync(c => c.Id == clientId);
        var b = await second.Clients.SingleAsync(c => c.Id == clientId);
        Assert.Equal(string.Empty, a.EmailPreferencesToken);
        Assert.Equal(string.Empty, b.EmailPreferencesToken);

        var firstToken = await Consent(first).GetOrCreateTokenAsync(a);
        var secondToken = await Consent(second).GetOrCreateTokenAsync(b);

        Assert.Equal(firstToken, secondToken);   // before: the second made its own and overwrote the first
        var stored = await setup.Clients.AsNoTracking().Where(c => c.Id == clientId).Select(c => c.EmailPreferencesToken).SingleAsync();
        Assert.Equal(firstToken, stored);
        Assert.Equal(firstToken, await Consent(second).GetOrCreateTokenAsync(b));   // a token already held is kept
    }

    // ---- W05-20 ---------------------------------------------------------------------------------------------

    // The coordinator's index (hand-over D): an unsubscribe token that is not a newsletter recipient's is looked up
    // in the campaign enrollments by that column.
    [Fact]
    public async Task The_campaign_unsubscribe_token_has_its_index_from_the_model_and_from_the_start_up_step()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await AssertStepAddsIndexAsync(db, "DripCampaignEnrollments", "UnsubscribeToken",
            () => StartupSchemaRepair.EnsureDripCampaignEnrollmentSchemaAsync(db));
    }

    // ---- W05-26 ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_newsletter_list_reads_subject_and_date_only()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, UniqueName("b22n"), $"{Guid.NewGuid():N}@example.test");
        await using var db = testDb.CreateContext();
        var otherId = await AgentAsync(db);
        db.NewsLetters.AddRange(
            new NewsLetter { AgentUserId = agentId, Subject = "Winter news", HtmlBody = "<p>A long body.</p>", TextBody = "A long body." },
            new NewsLetter { AgentUserId = otherId, Subject = "Not mine", HtmlBody = "<p>x</p>" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var view = Assert.IsType<ViewResult>(await Newsletters(db, agentId).Index());
        var list = Assert.IsAssignableFrom<IEnumerable<NewsLetter>>(view.Model).ToList();
        var only = Assert.Single(list);
        Assert.Equal("Winter news", only.Subject);
        Assert.True(only.Id > 0);
        Assert.Equal(string.Empty, only.HtmlBody);   // before: every newsletter's whole body
        Assert.Equal(string.Empty, only.TextBody);
    }

    [Fact]
    public async Task The_newsletter_edit_page_loads_no_recipients_and_the_count_is_the_databases()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, UniqueName("b22e"), $"{Guid.NewGuid():N}@example.test");
        await using var db = testDb.CreateContext();
        var newsletter = new NewsLetter { AgentUserId = agentId, Subject = "December news", HtmlBody = "<p>Hello</p>" };
        db.NewsLetters.Add(newsletter);
        db.Clients.AddRange(
            new Client { AgentUserId = agentId, FirstName = "Sub", LastName = "Scribed", Email = "sub-b22@example.com", IsNewsletterSubscribed = true },
            new Client { AgentUserId = agentId, FirstName = "Not", LastName = "Subscribed", Email = "not-b22@example.com", IsNewsletterSubscribed = false },
            new Client { AgentUserId = agentId, FirstName = "Opted", LastName = "Out", Email = "out-b22@example.com", IsNewsletterSubscribed = true, EmailOptOutAt = DateTime.UtcNow.AddDays(-1), EmailOptOutSource = "link" });
        await db.SaveChangesAsync();
        var send = new NewsLetterSend { NewsLetterId = newsletter.Id, AgentUserId = agentId, Status = NewsLetterSendStatus.Sent, ScheduledAt = DateTime.UtcNow.AddDays(-1), SentAt = DateTime.UtcNow.AddDays(-1), TotalRecipients = 1, TotalSent = 1 };
        db.NewsLetterSends.Add(send);
        await db.SaveChangesAsync();
        db.NewsLetterRecipients.Add(new NewsLetterRecipient { NewsLetterId = newsletter.Id, NewsLetterSendId = send.Id, Email = "sub-b22@example.com", RecipientName = "Sub Scribed", Status = NewsLetterRecipientStatus.Sent, SentAt = DateTime.UtcNow.AddDays(-1) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = Newsletters(db, agentId);
        Assert.IsType<ViewResult>(await controller.Edit(newsletter.Id));
        Assert.Null((object?)controller.ViewBag.Recipients);   // before: every recipient of every send
        Assert.Equal(1, (int)controller.ViewBag.SubscriberCount);

        var body = Slice(Read(@"src\IPRO.Web\Controllers\NewsletterController.cs"), "private async Task LoadNewsletterContextAsync()", "\n    }");
        Assert.DoesNotContain("GetNewsletterSubscribersAsync", body);
        Assert.Contains("CountAsync(", body);
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative)).Replace("\r\n", "\n");
    }

    private static string Slice(string source, string start, string end)
    {
        var from = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"'{start}' moved; this test needs updating");
        var to = source.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        Assert.True(to > from, $"the end of '{start}' was not found");
        return source[from..to];
    }

    private static string UniqueName(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..16];

    private static EmailConsentService Consent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static async Task<int> AgentAsync(IPRODbContext db)
    {
        var tag = Guid.NewGuid().ToString("N");
        var agent = new AgentUser
        {
            UserName = $"b22-{tag}"[..20], Email = $"b22-{tag}"[..14] + "@example.test",
            FirstName = "Dana", LastName = "Rivers", CompanyName = "Rivers Financial",
            DomainName = $"b22-{tag}"[..24], Country = "Canada", Province = "Ontario",
            TrialEndsAt = DateTime.UtcNow.AddDays(10), IsActive = true
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<int> ClientAsync(IPRODbContext db, int agentId, string email)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Re", LastName = "Cipient", Email = email, Country = "Canada" };
        db.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
    }

    private static async Task<List<Article>> ArticlesAsync(IPRODbContext db, int agentId, int count)
    {
        var articles = Enumerable.Range(0, count).Select(i => new Article { AgentUserId = agentId, Title = $"Tip {i}", Content = "<p>A tip.</p>", IsPublished = true }).ToList();
        db.AddRange(articles);
        await db.SaveChangesAsync();
        return articles;
    }

    private static EmailSignupConfirmation Confirmation(int agentId, int clientId, DateTime createdAt, DateTime? confirmedAt) => new()
    {
        AgentUserId = agentId, ClientId = clientId, Kind = EmailSignupKinds.Newsletter,
        TokenHash = SignupConfirmations.HashToken(SignupConfirmations.NewToken()),
        SentToHash = SignupConfirmations.AddressKey("sweep-b22@example.com"),
        SourceDomain = "site.example.com", CreatedAt = createdAt, ExpiresAt = createdAt.AddDays(SignupConfirmations.LinkDays), ConfirmedAt = confirmedAt
    };

    // Drops every index on exactly these columns, runs the start-up step, and finds one again; a second run adds none.
    private static async Task AssertStepAddsIndexAsync(IPRODbContext db, string table, string columns, Func<Task> step)
    {
        foreach (var name in await IndexesOnAsync(db, table, columns))
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE `{table}` DROP INDEX `{name}`");
        Assert.Empty(await IndexesOnAsync(db, table, columns));

        await step();
        Assert.Single(await IndexesOnAsync(db, table, columns));
        await step();
        Assert.Single(await IndexesOnAsync(db, table, columns));
    }

    private static Task<List<string>> IndexesOnAsync(IPRODbContext db, string table, string columns) =>
        db.Database.SqlQueryRaw<string>(
            "SELECT INDEX_NAME AS `Value` FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = {0} " +
            "GROUP BY INDEX_NAME HAVING GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX SEPARATOR ',') = {1}", table, columns).ToListAsync();

    // Edit, Index and Create send nothing: no dispatcher, mailer or AI service is needed (as Batch19MarketingTests).
    private static NewsletterController Newsletters(IPRODbContext db, int agentId)
    {
        var uow = new UnitOfWork(db);
        var configuration = new ConfigurationBuilder().Build();
        var consent = new EmailConsentService(db, configuration, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        return Lock583.Prepare(new NewsletterController(new NewsLetterService(uow, consent, db), new ClientService(uow, db), new Lock583.GrantAll(), uow, db,
                null!, null!, null!, null!, consent, configuration, NullLogger<NewsletterController>.Instance),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
    }

    private sealed class Platform
    {
        public Platform(TestEmailRecorder? email = null) => Email = email ?? new TestEmailRecorder();
        public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());
        public IDataProtectionProvider Keys { get; } = new EphemeralDataProtectionProvider();
        public TestEmailRecorder Email { get; }
    }

    private sealed record SeededSite(int AgentId, int WebsiteId, string Host);

    // A published website on its own proven domain, as Batch20PublicSiteTests seeds one.
    private static async Task<SeededSite> SeedSiteAsync(IPRODbContext db, string? host = null)
    {
        var tag = Guid.NewGuid().ToString("N");
        host ??= $"b22-{tag}"[..14] + ".example.com";
        var agent = new AgentUser
        {
            UserName = $"b22s-{tag}"[..20], Email = $"b22s-{tag}"[..14] + "@example.com",
            FirstName = "Dana", LastName = "Rivers", CompanyName = "Rivers Financial",
            DomainName = $"b22s-{tag}"[..24], Country = "Canada", Province = "Ontario"
        };
        var template = new WebsiteTemplate { TemplateKey = $"tk-{tag}"[..16], Name = "Test", BusinessType = "All" };
        db.AddRange(agent, template);
        await db.SaveChangesAsync();
        var website = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, IsPublished = true, CustomDomain = host };
        db.Add(website);
        await db.SaveChangesAsync();
        var bare = host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
        db.Add(new AgentDomain { AgentUserId = agent.Id, AgentWebsiteId = website.Id, DomainName = host, WwwDomain = host, RootDomain = bare, IsPrimary = true, OwnershipVerifiedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new SeededSite(agent.Id, website.Id, host);
    }

    // A Did You Know block with one published article on a published page of the site.
    private static async Task<int> DidYouKnowBlockAsync(IPRODbContext db, SeededSite site)
    {
        var page = new WebsitePage { AgentWebsiteId = site.WebsiteId, Title = "Tips", Slug = "tips", NavigationLabel = "Tips" };
        var article = new Article { AgentUserId = site.AgentId, Title = "Saving", Content = "<p>A tip.</p>", IsPublished = true };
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

    private static PublicWebsiteController Public(IPRODbContext db, Platform platform, string host)
    {
        db.ChangeTracker.Clear();   // another request
        var controller = new PublicWebsiteController(db, new Lock583.GrantAll(), platform.Email, NullLogger<PublicWebsiteController>.Instance,
            new ConfigurationBuilder().Build(), platform.Keys, null!, platform.Cache, Consent(db));
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        http.Request.Headers.UserAgent = Browser;
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.42");
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    // One post of a website's lead form: a new request, the security question answered right.
    private static async Task<string> PostLeadAsync(IPRODbContext db, Platform platform, string host, string type, string email, int? didYouKnowBlockId = null)
    {
        var controller = Public(db, platform, host);
        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
        var result = await controller.SubmitLead(new WebsiteLeadFormViewModel
        {
            SubmissionType = type, ReturnPath = "/",
            FirstName = "Dana", LastName = "Rivers", Email = email, ConsentGiven = true,
            DidYouKnowBlockId = didYouKnowBlockId,
            FormStartedAt = drawn,
            CaptchaToken = platform.Keys.CreateProtector("IPRO.Web.PublicWebsite.Captcha.v1").Protect($"7|{drawn}|{Guid.NewGuid():N}"),
            CaptchaAnswer = "7"
        });
        db.ChangeTracker.Clear();   // the next request is another one
        return Assert.IsType<LocalRedirectResult>(result).Url;
    }

    // The host lookup, as ArrayContainsQueries596Tests calls it.
    private static async Task<AgentWebsite?> FindWebsiteAsync(IPRODbContext db, string host)
    {
        var controller = new PublicWebsiteController(db, new Lock583.GrantAll(), new TestEmailRecorder(), NullLogger<PublicWebsiteController>.Instance,
            new ConfigurationBuilder().Build(), new EphemeralDataProtectionProvider(), null!, new MemoryCache(new MemoryCacheOptions()), Consent(db));
        var find = typeof(PublicWebsiteController).GetMethod("FindWebsiteForHostRawAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(find);
        db.ChangeTracker.Clear();
        return await (Task<AgentWebsite?>)find!.Invoke(controller, new object[] { host, true })!;
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
