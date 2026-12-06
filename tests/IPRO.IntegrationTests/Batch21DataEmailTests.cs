using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 21, group E: data, storage, email events and AI usage counts.
//   DAT-5   a formula after a ';' (Excel with a ';' list separator) was not neutralized
//   DAT-7   a draft that crossed the account's midnight was finished on the next day
//   DAT-8   SuperAdmin's "Today" AI column showed yesterday's count
//   U01-10  the connect-time guard let Azure's platform address 168.63.129.16 through
//   U01-11  control characters, trailing dots and very long names reached blob names
//   U01-15  any *.blob.core.windows.net picture was taken for iPro's own storage
//   D01-14  seeding a number sequence saved the caller's pending changes
//   D02-08  a count left at 5 with no lock refused every later sign-in for good
//   D02-11  the PromotionCodes ALTER ran at every start of both apps
//   D03-10  an accented host went into the frame-ancestors header as it is
//   W06-15  a client with no email (or bounced, or a spam report) was reported as unsubscribed
//   W06-16  the Email Activity list counted a spam complaint as a failed send
//   L01-23  the hourly lead-notification counts could not use an index
public class Batch21DataEmailTests
{
    // ---- DAT-5 ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Pat;=HYPERLINK(\"https://x.example\",\"Open\")", "Pat;'=HYPERLINK(\"https://x.example\",\"Open\")")]
    [InlineData("Pat;-2+3", "Pat;'-2+3")]
    [InlineData("Pat;@SUM(A1);Lee", "Pat;'@SUM(A1);Lee")]
    [InlineData("=1;=2", "'=1;'=2")]
    [InlineData("10;-5", "10;-5")]
    [InlineData("Pat; =x", "Pat; =x")]
    [InlineData("Pat;Lee", "Pat;Lee")]
    [InlineData("Pat;", "Pat;")]
    public void A_formula_after_a_semicolon_is_kept_as_text_for_a_semicolon_spreadsheet(string value, string expected)
    {
        Assert.Equal(expected, CsvCell.Neutralize(value));
    }

    // ---- DAT-7 ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_draft_that_crosses_the_accounts_midnight_is_finished_on_the_day_it_was_taken()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        const string zone = "America/Toronto";
        var agentId = await AiAgentAsync(db, zone);
        var start = AgentLocalTime.ToUtc(new DateTime(2026, 11, 25, 23, 59, 0), zone);
        var end = start.AddMinutes(2);   // 00:01 the next day in Toronto
        var day = new DateTime(2026, 11, 25);
        Assert.Equal(day.AddDays(1), await AiDraftAllowance.DayAsync(db, agentId, end));

        // Nothing came back: the draft is given back on the day it was taken.
        var first = await AiDraftAllowance.TryTakeAsync(db, agentId, start);
        Assert.True(first.Allowed);
        Assert.Equal((DateTime?)day, first.Day);
        await AiDraftAllowance.FinishAsync(db, agentId, 0, 0, end, first.Day);
        Assert.Equal(0, await CallsAsync(db, agentId, day));

        // A request that never ran: given back on that day too, and its failure counted there.
        var second = await AiDraftAllowance.TryTakeAsync(db, agentId, start);
        Assert.False(await AiDraftAllowance.FailedAsync(db, agentId, AiFailure.NotRun, 0, 0, end, second.Day));
        Assert.Equal(0, await CallsAsync(db, agentId, day));
        Assert.Equal(1, await db.AiAdviserDailyUsages.AsNoTracking().Where(u => u.AgentUserId == agentId && u.Date == day).Select(u => u.FailedCount).SingleAsync());

        // An answer: its tokens land on the day the draft was counted, and the next day has no row.
        var third = await AiDraftAllowance.TryTakeAsync(db, agentId, start);
        await AiDraftAllowance.FinishAsync(db, agentId, 900, 300, end, third.Day);
        var row = await db.AiAdviserDailyUsages.AsNoTracking().SingleAsync(u => u.AgentUserId == agentId && u.Date == day);
        Assert.Equal((1, 900L, 300L), (row.CallCount, row.InputTokens, row.OutputTokens));
        Assert.False(await db.AiAdviserDailyUsages.AnyAsync(u => u.AgentUserId == agentId && u.Date == day.AddDays(1)));
    }

    [Fact]
    public void The_three_drafting_pages_finish_a_draft_on_the_day_it_was_taken()
    {
        foreach (var file in new[] { "NewsletterController", "ArticlesController", "SocialPostsController" })
        {
            var source = Read($@"src\IPRO.Web\Controllers\{file}.cs");
            Assert.Contains("AiDraftAllowance.FinishAsync(_db, AgentId, result.InputTokens, result.OutputTokens, DateTime.UtcNow, allowance.Day)", source);
            Assert.Contains("AiDraftAllowance.FailedAsync(_db, AgentId, result.Failure, result.InputTokens, result.OutputTokens, DateTime.UtcNow, allowance.Day)", source);
        }
    }

    // ---- DAT-8 ----------------------------------------------------------------------------------------------

    [Fact]
    public void SuperAdmins_today_column_is_the_accounts_own_date_today()
    {
        const string zone = "America/Toronto";
        var morning = new DateTime(2026, 11, 26, 15, 0, 0, DateTimeKind.Utc);   // 10 a.m. on the 26th in Toronto
        var yesterdayOnly = new[] { Usage(new DateTime(2026, 11, 25), 40) };
        Assert.Equal(0, IPRO.Admin.Controllers.AiUsageController.TodayCount(yesterdayOnly, zone, morning));

        var both = new[] { Usage(new DateTime(2026, 11, 25), 40), Usage(new DateTime(2026, 11, 26), 7) };
        Assert.Equal(7, IPRO.Admin.Controllers.AiUsageController.TodayCount(both, zone, morning));

        // 03:00 UTC on the 26th is still the evening of the 25th in Toronto: the 25th is today there.
        var evening = new DateTime(2026, 11, 26, 3, 0, 0, DateTimeKind.Utc);
        Assert.Equal(40, IPRO.Admin.Controllers.AiUsageController.TodayCount(yesterdayOnly, zone, evening));
    }

    // ---- U01-10 ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("168.63.129.16", true)]
    [InlineData("::ffff:168.63.129.16", true)]
    [InlineData("168.63.129.17", false)]
    [InlineData("168.62.129.16", false)]
    public void Azures_platform_address_is_never_fetched(string ip, bool blocked)
    {
        Assert.Equal(blocked, PublicHostGuard.IsBlockedAddress(IPAddress.Parse(ip)));
    }

    // ---- U01-11 ---------------------------------------------------------------------------------------------

    [Fact]
    public void An_uploaded_file_name_is_stored_under_a_name_storage_keeps()
    {
        Assert.Equal("tax.pdf", AzureBlobStorageService.StoredFileName("C:\\docs\\tax.pdf"));
        Assert.Equal("tax.pdf", AzureBlobStorageService.StoredFileName("scans/2026/tax.pdf"));
        Assert.Equal("rep_ort.pdf", AzureBlobStorageService.StoredFileName("rep" + (char)1 + "ort.pdf"));
        Assert.Equal("a_b.txt", AzureBlobStorageService.StoredFileName("a" + (char)0x7F + "b.txt"));
        Assert.Equal("notes", AzureBlobStorageService.StoredFileName("notes. . ."));
        Assert.Equal("file", AzureBlobStorageService.StoredFileName("..."));
        Assert.Equal("file", AzureBlobStorageService.StoredFileName(null));
        Assert.Equal("2026 notes.txt", AzureBlobStorageService.StoredFileName("2026 notes.txt"));

        var long1 = AzureBlobStorageService.StoredFileName(new string('a', 300) + ".pdf");
        Assert.Equal(AzureBlobStorageService.MaxStoredFileNameLength, long1.Length);
        Assert.EndsWith("a.pdf", long1);
    }

    // ---- U01-15 ---------------------------------------------------------------------------------------------

    [Fact]
    public void Only_a_picture_on_iPros_own_storage_account_is_served_from_iPros_address()
    {
        const string app = "https://app.example.test";
        Assert.Equal(app + "/media/website-media/x.png",
            NewsletterMediaProxy.Rewrite("https://iprostore.blob.core.windows.net/website-media/x.png", app, "iprostore"));
        Assert.Equal(app + "/media/website-media/x.png",
            NewsletterMediaProxy.Rewrite("https://IPROSTORE.blob.core.windows.net/website-media/x.png", app, "iprostore"));

        // Someone else's account, a container named like ours: left as it is.
        const string other = "https://other.blob.core.windows.net/website-media/x.png";
        Assert.Equal(other, NewsletterMediaProxy.Rewrite(other, app, "iprostore"));
        const string lookalike = "https://iprostore.blob.core.windows.net.example.test/website-media/x.png";
        Assert.Equal(lookalike, NewsletterMediaProxy.Rewrite(lookalike, app, "iprostore"));
        // No account named (a local run): nothing is rewritten.
        Assert.Equal("https://iprostore.blob.core.windows.net/website-media/x.png",
            NewsletterMediaProxy.Rewrite("https://iprostore.blob.core.windows.net/website-media/x.png", app, null));
        // A private container still never is.
        const string privateFile = "https://iprostore.blob.core.windows.net/agent-documents/x.pdf";
        Assert.Equal(privateFile, NewsletterMediaProxy.Rewrite(privateFile, app, "iprostore"));
    }

    [Fact]
    public void The_portal_names_its_storage_account_to_the_newsletter_picture_rewrite_at_start_up()
    {
        Assert.Contains("IPRO.Utility.NewsletterMediaProxy.UseStorageAccount(builder.Configuration[\"Azure:StorageAccountName\"]);",
            Read(@"src\IPRO.Web\Program.cs"));
    }

    // ---- D01-14 ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Seeding_a_number_sequence_leaves_the_callers_pending_changes_alone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var key = $"b21-seed-{Guid.NewGuid():N}"[..30];
        var pendingKey = $"b21-pend-{Guid.NewGuid():N}"[..30];
        var pending = new NumberSequence { Key = pendingKey, LastValue = 7, UpdatedAt = DateTime.UtcNow };
        db.NumberSequences.Add(pending);   // the caller's, not saved yet

        Assert.Equal(42L, await NumberSequences.NextAsync(db, key, () => Task.FromResult(41L)));
        Assert.Equal(43L, await NumberSequences.NextAsync(db, key, () => Task.FromResult(41L)));

        Assert.Equal(EntityState.Added, db.Entry(pending).State);
        await using var fresh = testDb.CreateContext();
        Assert.False(await fresh.NumberSequences.AnyAsync(n => n.Key == pendingKey));
        Assert.Equal(43L, (await fresh.NumberSequences.AsNoTracking().SingleAsync(n => n.Key == key)).LastValue);
    }

    // ---- D02-08 ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_count_left_at_five_with_no_lock_becomes_an_ordinary_15_minute_lock()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b21stuck", "b21stuck@example.com");
        await Lock583.SetLockAsync(testDb, "AgentUsers", agentId, count: SignInLockout.WrongPasswordsBeforeLock, lockedUntil: null);
        var account = new SignInAccount(SignInAccountKind.Adviser, agentId);
        var now = DateTime.UtcNow;

        await using (var db = testDb.CreateContext())
        {
            var refused = await SignInLockout.TryAsync(db, SignInDoor.Portal, "b21stuck", new[] { new SignInCandidate(account, () => true) }, now);
            Assert.False(refused.Succeeded);
            Assert.True(refused.Locked);
            Assert.Equal(new[] { account }, refused.LockedNow);   // one lock email, as for any lock
        }
        Assert.NotNull(await Lock583.LockedUntilAsync(testDb, "AgentUsers", agentId));   // SuperAdmin now sees it

        // And it runs out like any other.
        await using (var db = testDb.CreateContext())
        {
            var later = await SignInLockout.TryAsync(db, SignInDoor.Portal, "b21stuck", new[] { new SignInCandidate(account, () => true) }, now.AddMinutes(16));
            Assert.True(later.Succeeded);
        }
    }

    [Fact]
    public async Task A_name_that_is_no_account_left_at_five_with_no_lock_is_locked_too()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var name = $"b21-nobody-{Guid.NewGuid():N}"[..24];
        var key = SignInLockout.NameKey(SignInDoor.Portal, name);
        var now = DateTime.UtcNow;
        await using (var db = testDb.CreateContext())
        {
            db.SignInNameLocks.Add(new SignInNameLock { NameKey = key, FailedSignInCount = SignInLockout.WrongPasswordsBeforeLock, SignInLockedUntil = null, LastFailedAt = now });
            await db.SaveChangesAsync();
        }

        await using (var db = testDb.CreateContext())
        {
            var refused = await SignInLockout.TryAsync(db, SignInDoor.Portal, name, Array.Empty<SignInCandidate>(), now);
            Assert.True(refused.Locked);
            Assert.True(refused.UnknownNameLockedNow);
            Assert.NotNull((await db.SignInNameLocks.AsNoTracking().SingleAsync(l => l.NameKey == key)).SignInLockedUntil);
        }

        await using (var db = testDb.CreateContext())
        {
            var later = await SignInLockout.TryAsync(db, SignInDoor.Portal, name, Array.Empty<SignInCandidate>(), now.AddMinutes(16));
            Assert.False(later.Locked);   // a new run of five: this wrong password is the first
        }
    }

    // ---- D02-11 ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_promotion_code_columns_are_altered_only_while_one_is_still_not_null()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        Assert.False(await StartupSchemaRepair.MakePromotionCodeTextsNullableAsync(db));   // already nullable: no ALTER

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE `PromotionCodes` MODIFY COLUMN `Description` varchar(300) CHARACTER SET utf8mb4 NOT NULL");
        Assert.Equal("NO", await IsNullableAsync(db, "Description"));
        Assert.True(await StartupSchemaRepair.MakePromotionCodeTextsNullableAsync(db));
        Assert.Equal("YES", await IsNullableAsync(db, "Description"));
        Assert.False(await StartupSchemaRepair.MakePromotionCodeTextsNullableAsync(db));

        await StartupSchemaRepair.EnsurePromotionCodeSchemaAsync(db);   // the start-up step itself still runs clean
        Assert.Contains("await MakePromotionCodeTextsNullableAsync(db);", Read(@"src\IPRO.DataAccess\StartupSchemaRepair.cs"));
    }

    // ---- D03-10 ---------------------------------------------------------------------------------------------

    [Fact]
    public void An_accented_domain_goes_into_the_frame_header_in_its_ascii_spelling()
    {
        var accented = "www.caf" + (char)0xE9 + ".ca";
        var ascii = new System.Globalization.IdnMapping().GetAscii(accented);
        var origins = AgentOwnWebsite.FrameOrigins("https://" + accented + "/");
        Assert.Contains("https://" + ascii, origins);
        Assert.All(origins, o => Assert.True(o.All(c => c < 128), o));
        Assert.Equal(new[] { "https://www.yourfirm.ca", "https://yourfirm.ca", "http://www.yourfirm.ca", "http://yourfirm.ca" },
            AgentOwnWebsite.FrameOrigins("https://www.yourfirm.ca/"));
    }

    // ---- W06-15 ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_skipped_recipients_reason_says_what_stopped_the_email()
    {
        Assert.Equal(SkippedRecipientReasons.ClientGone, SkippedRecipientReasons.For(null, suppressed: true));
        Assert.Equal(SkippedRecipientReasons.NoEmail, SkippedRecipientReasons.For(new Client { Email = " " }, suppressed: true));
        Assert.Equal(SkippedRecipientReasons.Unsubscribed, SkippedRecipientReasons.For(OptedOut("link:newsletter-footer-link"), suppressed: true));
        Assert.Equal(SkippedRecipientReasons.Bounced, SkippedRecipientReasons.For(OptedOut("ses:bounced:hard"), suppressed: true));
        Assert.Equal(SkippedRecipientReasons.Complaint, SkippedRecipientReasons.For(OptedOut("ses:spamreport:abuse"), suppressed: true));
        Assert.Null(SkippedRecipientReasons.For(new Client { Email = "pat@example.com" }, suppressed: false));
        Assert.Equal("Recipient has unsubscribed from these emails.", SkippedRecipientReasons.Unsubscribed);   // the 544 wording stays
    }

    [Fact]
    public async Task A_card_to_a_client_with_no_email_or_a_bounced_address_says_so_not_unsubscribed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await MailAgentAsync(db);
        var noEmail = new Client { AgentUserId = agentId, FirstName = "Nora", LastName = "Blank", Email = string.Empty };
        var bounced = new Client
        {
            AgentUserId = agentId, FirstName = "Ben", LastName = "Bounce", Email = "ben-b21@example.com",
            EmailOptOutAt = DateTime.UtcNow.AddDays(-1), EmailOptOutSource = "ses:bounced:hard"
        };
        db.AddRange(noEmail, bounced);
        var design = new ECardDesign
        {
            Key = ($"b21-{Guid.NewGuid():N}")[..20], Occasion = "Birthday", Name = "Simple birthday",
            ImageUrl = "/images/ecard-art/simple-birthday.jpg", Width = 540, Height = 396, IsActive = true
        };
        db.Add(design);
        var card = new ECard
        {
            AgentUserId = agentId, Occasion = design.Key, Subject = "Happy Birthday", Message = "Many happy returns.",
            Status = ECardStatuses.Scheduled, ScheduledAt = DateTime.UtcNow.AddMinutes(-1), TotalRecipients = 2
        };
        db.Add(card);
        await db.SaveChangesAsync();
        db.AddRange(
            new ECardRecipient { ECardId = card.Id, ClientId = noEmail.Id, Email = "nora-old@example.com", RecipientName = "Nora Blank" },
            new ECardRecipient { ECardId = card.Id, ClientId = bounced.Id, Email = "ben-b21@example.com", RecipientName = "Ben Bounce" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var transport = new RecordingEmail();
        await new ECardDispatcher(db, transport, NewConsent(db), new ConfigurationBuilder().AddInMemoryCollection().Build(),
            NullLogger<ECardDispatcher>.Instance).DispatchAsync(card.Id);
        db.ChangeTracker.Clear();

        Assert.Empty(transport.Sent);
        var rows = await db.ECardRecipients.AsNoTracking().Where(r => r.ECardId == card.Id).ToDictionaryAsync(r => r.ClientId);
        Assert.Equal(ECardRecipientStatuses.Failed, rows[noEmail.Id].Status);
        Assert.Equal(SkippedRecipientReasons.NoEmail, rows[noEmail.Id].FailureReason);
        Assert.Equal(ECardRecipientStatuses.Failed, rows[bounced.Id].Status);
        Assert.Equal(SkippedRecipientReasons.Bounced, rows[bounced.Id].FailureReason);
    }

    // ---- W06-16 ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_list_does_not_count_a_spam_complaint_as_a_failed_send()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await MailAgentAsync(db);
        var sentAt = DateTime.UtcNow.AddDays(-2);
        var spam = new Client { AgentUserId = agentId, FirstName = "Sam", LastName = "Spam", Email = $"{Guid.NewGuid():N}@example.com" };
        var gone = new Client { AgentUserId = agentId, FirstName = "Gil", LastName = "Gone", Email = $"{Guid.NewGuid():N}@example.com" };
        var card = new ECard
        {
            AgentUserId = agentId, Occasion = "simple-birthday", Subject = "A card", Status = ECardStatuses.Sent,
            ScheduledAt = sentAt, SentAt = sentAt, TotalRecipients = 2, TotalSent = 2
        };
        var letter = new ELetter
        {
            AgentUserId = agentId, TemplateKey = "welcome", Subject = "A letter", Status = ELetterStatuses.Sent,
            ScheduledAt = sentAt, SentAt = sentAt, TotalRecipients = 1, TotalSent = 1
        };
        var article = new Article { AgentUserId = agentId, Title = "An article", Content = "<p>x</p>" };
        db.AddRange(spam, gone, card, letter, article);
        await db.SaveChangesAsync();
        db.AddRange(
            new ECardRecipient
            {
                ECardId = card.Id, ClientId = spam.Id, Email = spam.Email, RecipientName = "Sam Spam",
                Status = ECardRecipientStatuses.Failed, SentAt = sentAt, DeliveredAt = sentAt, FailureReason = "complaint: abuse"
            },
            new ECardRecipient
            {
                ECardId = card.Id, ClientId = gone.Id, Email = gone.Email, RecipientName = "Gil Gone",
                Status = ECardRecipientStatuses.Failed, SentAt = sentAt, FailureReason = "Mailbox does not exist"
            },
            new ELetterRecipient
            {
                ELetterId = letter.Id, ClientId = spam.Id, Email = spam.Email, RecipientName = "Sam Spam",
                Status = ELetterRecipientStatuses.Failed, SentAt = sentAt, DeliveredAt = sentAt, FailureReason = "complaint"
            },
            new DidYouKnowEmailQueueItem
            {
                ArticleId = article.Id, ClientId = spam.Id, ScheduledForUtc = sentAt, SentAtUtc = sentAt,
                Status = DidYouKnowQueueStatuses.Failed, FailureReason = "complaint: abuse"
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(1, await FailedShownAsync(db, agentId, "ecard", card.Id));          // the bounce only
        Assert.Equal(0, await FailedShownAsync(db, agentId, "eletter", letter.Id));
        Assert.Equal(0, await FailedShownAsync(db, agentId, "didyouknow", article.Id));
    }

    // ---- L01-23 ---------------------------------------------------------------------------------------------

    [Fact]
    public void The_hourly_lead_count_counts_the_same_notifications_as_before()
    {
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        var since = now.AddHours(-1);
        var sent = WebsiteLeadNotifications.SentSince(since).Compile();

        Assert.True(sent(Lead(true, sentAt: now.AddMinutes(-5), createdAt: now.AddMinutes(-5))));
        Assert.True(sent(Lead(true, sentAt: now.AddMinutes(-10), createdAt: now.AddHours(-3))));   // held, sent later: counts now
        Assert.True(sent(Lead(true, sentAt: null, createdAt: now.AddMinutes(-20))));              // a row from before 632
        Assert.False(sent(Lead(true, sentAt: null, createdAt: now.AddHours(-2))));
        Assert.False(sent(Lead(true, sentAt: now.AddHours(-2), createdAt: now.AddMinutes(-5))));
        Assert.False(sent(Lead(false, sentAt: null, createdAt: now.AddMinutes(-5))));             // not emailed

        Assert.DoesNotContain("NotificationSentAt ?? l.CreatedAt", Read(@"src\IPRO.Business\Services\WebsiteLeadNotifications.cs"));
    }

    [Fact]
    public async Task The_start_up_step_gives_the_lead_counts_their_index()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        if ((await IndexColumnsAsync(db, StartupSchemaRepair.WebsiteLeadNotificationIndex)).Length > 0)
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE `WebsiteLeads` DROP INDEX `{StartupSchemaRepair.WebsiteLeadNotificationIndex}`");
        Assert.Equal(string.Empty, await IndexColumnsAsync(db, StartupSchemaRepair.WebsiteLeadNotificationIndex));

        await StartupSchemaRepair.EnsureWebsiteLeadSchemaAsync(db);
        Assert.Equal("NotificationSent,NotificationSentAt,CreatedAt", await IndexColumnsAsync(db, StartupSchemaRepair.WebsiteLeadNotificationIndex));
        await StartupSchemaRepair.EnsureWebsiteLeadSchemaAsync(db);   // a second start changes nothing
        Assert.Equal("NotificationSent,NotificationSentAt,CreatedAt", await IndexColumnsAsync(db, StartupSchemaRepair.WebsiteLeadNotificationIndex));
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }

    private static AiAdviserDailyUsage Usage(DateTime date, int calls) => new() { AgentUserId = 1, Date = date, CallCount = calls };

    private static Task<int> CallsAsync(IPRODbContext db, int agentId, DateTime day) =>
        db.AiAdviserDailyUsages.AsNoTracking().Where(u => u.AgentUserId == agentId && u.Date == day).Select(u => u.CallCount).SingleAsync();

    private static async Task<int> AiAgentAsync(IPRODbContext db, string timeZone)
    {
        var agent = new AgentUser
        {
            UserName = $"b21ai-{Guid.NewGuid():N}"[..20], Email = $"b21ai-{Guid.NewGuid():N}"[..14] + "@example.test",
            FirstName = "Ai", LastName = "Midnight", CompanyName = "Midnight Co", DomainName = $"b21ai-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario", TimeZone = timeZone, TrialEndsAt = DateTime.UtcNow.AddDays(10), IsActive = true
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<int> MailAgentAsync(IPRODbContext db)
    {
        var rule = new BillingRule { PackageName = ($"B21-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"b21m-{Guid.NewGuid():N}")[..20], Email = $"{Guid.NewGuid():N}"[..12] + "@example.test",
            FirstName = "Mail", LastName = "Reader", CompanyName = "Example Advisory",
            DomainName = ($"b21m-{Guid.NewGuid():N}")[..24], PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static Client OptedOut(string source) => new()
    {
        Email = "pat@example.com", EmailOptOutAt = DateTime.UtcNow.AddDays(-1), EmailOptOutSource = source
    };

    private static EmailConsentService NewConsent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().AddInMemoryCollection().Build(),
            NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static async Task<int> FailedShownAsync(IPRODbContext db, int agentId, string type, int id)
    {
        var controller = new EmailActivityController(db, Options.Create(new EmailSettings()));
        var ctx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        Assert.IsType<ViewResult>(await controller.Details(type, id));
        return Assert.IsType<EmailActivityRow>((object)controller.ViewBag.Send).Failed;
    }

    private static WebsiteLead Lead(bool notified, DateTime? sentAt, DateTime createdAt) => new()
    {
        FirstName = "Lead", Email = "lead@example.com", NotificationSent = notified, NotificationSentAt = sentAt, CreatedAt = createdAt
    };

    private static Task<string> IndexColumnsAsync(IPRODbContext db, string indexName) =>
        db.Database.SqlQueryRaw<string>(
            "SELECT COALESCE(GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX SEPARATOR ','), '') AS `Value` FROM INFORMATION_SCHEMA.STATISTICS " +
            "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'WebsiteLeads' AND INDEX_NAME = {0}", indexName).SingleAsync();

    private static Task<string> IsNullableAsync(IPRODbContext db, string column) =>
        db.Database.SqlQueryRaw<string>(
            "SELECT IS_NULLABLE AS `Value` FROM INFORMATION_SCHEMA.COLUMNS " +
            "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'PromotionCodes' AND COLUMN_NAME = {0}", column).SingleAsync();

    private sealed class RecordingEmail : IEmailService
    {
        public List<string> Sent { get; } = new();

        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody,
            string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null,
            string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            Sent.Add(toEmail);
            return Task.FromResult(EmailSendResult.Sent($"msg-{Sent.Count}"));
        }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody,
            string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null,
            string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) =>
            throw new NotSupportedException();

        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) =>
            throw new NotSupportedException();
    }
}
