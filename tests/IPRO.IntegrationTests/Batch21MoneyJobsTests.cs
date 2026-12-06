using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using IPRO.Scheduler;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using EmailSendResult = IPRO.Email.EmailSendResult;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 21, group D: the adviser's own billing, client invoices and scheduled jobs.
// B01-14 the next charge of a referred friend's gift plan; B01-18 a checkout PayPal never started is closed, not
// announced as a failed payment; B01-20 a capped code's slot comes back on any failure before the checkout; B01-26
// Cancel at PayPal finds a subscription checkout; W04-16 the Billing page's Upgrade/Downgrade follows the service;
// W04-21 the reminder button claims its day before it sends; S01-17 the certificate handshake has a time limit;
// S01-18 trial notices are due at their exact time; S01-20 queued Did You Know mail of a deleted article is retired;
// S01-22 a follow-up reminder day is handed back after an error. Run against a real MySQL database.
public class Batch21MoneyJobsTests
{
    private static readonly DateTime Start = new(2026, 9, 20, 16, 48, 0, DateTimeKind.Utc);

    // ---- B01-14: a gift plan's next charge ---------------------------------------------------------------

    [Fact]
    public async Task A_referred_friends_free_month_is_followed_by_the_gift_plans_second_price_then_the_regular_one()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, ruleId) = await SeedAgentAsync(db, "b21g");
        var planId = $"P-B21G-{Guid.NewGuid():N}"[..20];
        db.ReferralPayPalPlans.Add(new ReferralPayPalPlan
        {
            BillingRuleId = ruleId, Period = BillingPeriod.Monthly, Cycle1Price = 0m, Cycle2Price = 30m, RegularPrice = 40m, PayPalPlanId = planId
        });
        await db.SaveChangesAsync();

        // Just signed up: month one was free, the next billing date is month two.
        var billing = await SeedBillingAsync(db, agentId, ruleId, amount: 0m, planId, Start.AddMonths(1));
        var next = await NextCharge.ForAsync(db, billing, Start.AddHours(2));
        Assert.Equal(30m, next.Amount);
        Assert.Equal(1, next.DiscountedCyclesLeft);
        Assert.Equal(40m, next.RegularAmount);

        // A month later (the stored amount caught up with the $30 sale): the regular price is next.
        billing.Amount = 30m;
        billing.NextBillingDate = Start.AddMonths(2);
        var later = await NextCharge.ForAsync(db, billing, Start.AddMonths(1).AddHours(2));
        Assert.Equal(40m, later.Amount);
        Assert.True(later.PromotionEnded);

        // Control: once the stored amount is the regular price, nothing is explained.
        billing.Amount = 40m;
        billing.NextBillingDate = Start.AddMonths(3);
        var caughtUp = await NextCharge.ForAsync(db, billing, Start.AddMonths(2).AddHours(2));
        Assert.Equal(40m, caughtUp.Amount);
        Assert.False(caughtUp.PromotionEnded);
    }

    [Fact]
    public void A_one_cycle_gift_shows_the_regular_price_next()
    {
        var next = NextCharge.ComputeGift(10m, Start, Start.AddMonths(1), BillingPeriod.Monthly, 10m, null, 40m, Start.AddHours(1));
        Assert.Equal(40m, next.Amount);
        Assert.True(next.PromotionEnded);
    }

    // ---- B01-18: a checkout PayPal never started ---------------------------------------------------------

    [Fact]
    public async Task A_checkout_PayPal_never_started_is_closed_and_raises_no_payment_failed_banner()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, ruleId) = await SeedAgentWithPlanAsync(db);
        var service = RefusedService(db);

        var result = await service.CreateSubscriptionAsync(agentId, ruleId, BillingPeriod.Monthly, "https://x/r", "https://x/c");

        Assert.False(result.Success);
        var row = await db.Billings.AsNoTracking().SingleAsync(b => b.AgentUserId == agentId);
        Assert.Equal(BillingStatus.Cancelled, row.Status);
        Assert.Null(await service.GetBillingIssueAsync(agentId));
    }

    [Fact]
    public async Task An_older_failed_row_that_never_reached_PayPal_is_not_announced_and_a_real_failure_still_is()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (neverId, ruleId) = await SeedAgentAsync(db, "b21n");
        var never = await SeedBillingAsync(db, neverId, ruleId, 40m, "P-B21-PLAN", Start.AddMonths(1), BillingStatus.Failed);
        await SeedInvoiceAsync(db, never, payPalTransactionId: string.Empty);

        var email = new RecordingEmail();
        var service = Service(db, email, new StubHttpClientFactory());
        Assert.Null(await service.GetBillingIssueAsync(neverId));
        Assert.Equal(0, await service.NotifyBillingIssuesAsync());
        Assert.Empty(email.Sent);

        // A one-time order whose capture failed: PayPal was asked for money. Banner and email, but no "suspended".
        var (orderId, orderRuleId) = await SeedAgentAsync(db, "b21o");
        var order = await SeedBillingAsync(db, orderId, orderRuleId, 40m, "P-B21-PLAN", Start.AddMonths(1), BillingStatus.Failed);
        await SeedInvoiceAsync(db, order, payPalTransactionId: "ORDER-B21-1");
        db.ChangeTracker.Clear();

        Assert.NotNull(await service.GetBillingIssueAsync(orderId));
        Assert.Equal(1, await service.NotifyBillingIssuesAsync());
        var mail = Assert.Single(email.Sent);
        Assert.DoesNotContain("suspended at PayPal", mail.Html);
    }

    // ---- B01-20: a capped code's slot ---------------------------------------------------------------------

    [Fact]
    public async Task PayPal_unreachable_while_a_capped_codes_plan_is_made_gives_the_slot_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, ruleId) = await SeedAgentWithPlanAsync(db);
        var promoId = await SeedCappedPromotionAsync(db, agentId, ruleId);

        var result = await RefusedService(db).CreateSubscriptionAsync(agentId, ruleId, BillingPeriod.Monthly, "https://x/r", "https://x/c");

        Assert.False(result.Success);
        Assert.Contains("no payment has been taken", result.Message);
        Assert.Equal(0, await db.PromotionCodes.AsNoTracking().Where(p => p.Id == promoId).Select(p => p.RedemptionCount).SingleAsync());
    }

    [Fact]
    public async Task A_database_error_between_the_claim_and_the_checkout_gives_the_slot_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, ruleId) = await SeedAgentWithPlanAsync(db);
        var promoId = await SeedCappedPromotionAsync(db, agentId, ruleId);
        // The first read after the claim is the adviser's own-website choice: without its table that read fails.
        await db.Database.ExecuteSqlRawAsync("DROP TABLE `AgentOwnWebsites`");

        await Assert.ThrowsAnyAsync<Exception>(() =>
            RefusedService(db).CreateSubscriptionAsync(agentId, ruleId, BillingPeriod.Monthly, "https://x/r", "https://x/c"));

        Assert.Equal(0, await db.PromotionCodes.AsNoTracking().Where(p => p.Id == promoId).Select(p => p.RedemptionCount).SingleAsync());
    }

    [Fact]
    public void An_error_inside_the_checkout_start_gives_the_slot_back_unless_a_pending_change_holds_it()
    {
        var source = System.IO.File.ReadAllText(System.IO.Path.Combine(PublicSitePages.RepoRoot(), "src", "IPRO.Billing", "PayPalBillingService.cs"));
        Assert.Contains("if (!slotHandedOver || !await PendingChangeHoldsPromoAsync(userId, promo)) await ReleasePromoSlotAsync(promo);", source);
        Assert.Contains(".AnyAsync(c => c.AgentUserId == userId && c.Status == SubscriptionChangeStatus.Pending && c.PromotionCodeId == promo.Id);", source);
        Assert.DoesNotContain("catch (Exception) when (!slotHandedOver)", source);
    }

    // ---- B01-26: Cancel at PayPal ---------------------------------------------------------------------------

    [Fact]
    public async Task Cancelling_at_PayPal_closes_the_subscription_checkout_found_by_its_subscription_id()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, ruleId) = await SeedAgentAsync(db, "b21c");
        var subscriptionId = $"I-B21{Guid.NewGuid():N}"[..17];
        var billing = await SeedBillingAsync(db, agentId, ruleId, 40m, "P-B21-PLAN", Start.AddMonths(1), BillingStatus.Pending);
        billing.PayPalSubscriptionId = subscriptionId;
        await db.SaveChangesAsync();
        await SeedInvoiceAsync(db, billing, payPalTransactionId: subscriptionId);
        db.ChangeTracker.Clear();

        var controller = Wire(new BillingController(Service(db, new RecordingEmail(), new StubHttpClientFactory()), new UnitOfWork(db),
            new ConfigurationBuilder().Build(), new GrantAll(), db, NullLogger<BillingController>.Instance), agentId);
        Assert.IsType<RedirectToActionResult>(await controller.Cancel("EC-B21TOKEN", subscriptionId));

        Assert.Equal(BillingStatus.Cancelled, (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == billing.Id)).Status);
        Assert.NotNull(controller.TempData["Warning"]);
        Assert.Null(controller.TempData["Error"]);
    }

    // ---- W04-16: Upgrade or Downgrade on the Billing page ---------------------------------------------------

    [Fact]
    public async Task From_a_Contact_Us_package_a_priced_package_is_offered_as_a_downgrade_as_the_service_treats_it()
    {
        var broker = new BillingRule { Id = 4, PackageName = "Broker Package", MonthlyPrice = 0m, IsActive = true };
        var silver = new BillingRule { Id = 1, PackageName = "IPro Silver", MonthlyPrice = 29m, IsActive = true };
        Assert.False(PayPalBillingService.IsUpgrade(broker, silver));
        var data = new Dictionary<string, object?>
        {
            ["Packages"] = new List<BillingRule> { silver, broker },
            ["AllPackages"] = new List<BillingRule> { silver, broker },
            ["PackageFeatures"] = new List<PackageFeature>(),
            ["Invoices"] = new List<Invoice>(),
            ["IsAccessGated"] = false,
            ["Subscription"] = new IPRO.Entities.Billing
            {
                Id = 10, BillingRuleId = broker.Id, Status = BillingStatus.Active, Amount = 500m, Currency = "CAD", PayPalSubscriptionId = "I-TESTB2116",
                Period = BillingPeriod.Monthly, StartDate = new DateTime(2029, 12, 1), NextBillingDate = new DateTime(2030, 1, 1)
            }
        };

        var page = await PortalScreens637Tests.RenderAsync<object?>("/Views/Billing/Index.cshtml", "/portal/Billing", null, data);

        Assert.Contains("Downgrade Monthly", page);
        Assert.DoesNotContain("Upgrade Monthly", page);
    }

    // ---- W04-21: the reminder button ------------------------------------------------------------------------

    [Fact]
    public async Task A_second_press_while_the_first_reminder_is_still_sending_sends_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await using var db2 = testDb.CreateContext();
        var agentId = await SeedInvoicingAgentAsync(db);
        var invoiceId = await SeedOverdueInvoiceAsync(db, agentId);

        var email = new RecordingEmail();
        var second = Invoices(db2, email, agentId);
        email.DuringFirstSend = () => second.Remind(invoiceId, "aging");

        Assert.IsType<RedirectToActionResult>(await Invoices(db, email, agentId).Remind(invoiceId, "aging"));

        Assert.Single(email.Sent);
        Assert.NotNull(second.TempData["Error"]);
    }

    [Fact]
    public async Task Two_presses_that_both_read_the_invoice_before_either_sent_mail_the_client_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await using var db2 = testDb.CreateContext();
        var agentId = await SeedInvoicingAgentAsync(db);
        var invoiceId = await SeedOverdueInvoiceAsync(db, agentId);
        // The second press read the invoice before the first claimed the day (its copy says no reminder yet).
        await db2.ClientInvoices.Include(i => i.Client).Include(i => i.AgentUser).SingleAsync(i => i.Id == invoiceId);

        var email = new RecordingEmail();
        var second = Invoices(db2, email, agentId);
        email.DuringFirstSend = () => second.Remind(invoiceId, "aging");

        Assert.IsType<RedirectToActionResult>(await Invoices(db, email, agentId).Remind(invoiceId, "aging"));

        Assert.Single(email.Sent);
        Assert.Contains("has just been sent", (string)second.TempData["Error"]!);
    }

    [Fact]
    public async Task A_reminder_that_did_not_go_hands_its_day_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedInvoicingAgentAsync(db);
        var invoiceId = await SeedOverdueInvoiceAsync(db, agentId);

        var email = new RecordingEmail { Refuse = true };
        var controller = Invoices(db, email, agentId);
        Assert.IsType<RedirectToActionResult>(await controller.Remind(invoiceId, "aging"));

        Assert.Contains("could not be sent", (string)controller.TempData["Error"]!);
        Assert.Null((await db.ClientInvoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId)).LastReminderSentAt);
    }

    // ---- S01-17: the certificate handshake ------------------------------------------------------------------

    [Fact]
    public async Task A_host_that_takes_the_connection_and_never_answers_the_handshake_is_given_up_on()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accepting = listener.AcceptTcpClientAsync();

            var probe = CertificateExpiryJob.GetCertificateAsync("127.0.0.1", port, TimeSpan.FromSeconds(1));
            var finished = await Task.WhenAny(probe, Task.Delay(TimeSpan.FromSeconds(20)));

            Assert.Same(probe, finished);
            Assert.Null(await probe);
            using var accepted = await accepting;
        }
        finally
        {
            listener.Stop();
        }
        Assert.Equal(TimeSpan.FromSeconds(15), CertificateExpiryJob.StepTimeout);
    }

    // ---- S01-18 (and B01-18's abandoned checkouts): trial notices ---------------------------------------------

    [Fact]
    public async Task Trial_notices_wait_for_the_exact_end_of_the_trial_and_of_the_grace()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var today = DateTime.UtcNow.Date;
        // Ends late tonight: every reminder has gone, "your trial has ended" is not true yet.
        var endsTonight = await TrialAdviserAsync(db, today.AddDays(1).AddSeconds(-1), noticesSent: 3);
        // Ended late last night: "ended" has gone, one day of grace runs to late tonight.
        var graceEndsTonight = await TrialAdviserAsync(db, today.AddSeconds(-1), noticesSent: 4);
        // Control: ended five minutes ago, so "ended" is owed now.
        var endedNow = await TrialAdviserAsync(db, DateTime.UtcNow.AddMinutes(-5), noticesSent: 3);
        var email = new RecordingEmail();

        await TrialJob(db, email).RunAsync();

        var mail = Assert.Single(email.Sent);
        Assert.Equal(await AddressAsync(db, endedNow), mail.To);
        Assert.Equal("Your IPRO trial has ended", mail.Subject);
        await using var fresh = testDb.CreateContext();
        Assert.Equal(3, await fresh.AgentUsers.Where(a => a.Id == endsTonight).Select(a => a.TrialRemindersSentCount).SingleAsync());
        Assert.Equal(4, await fresh.AgentUsers.Where(a => a.Id == graceEndsTonight).Select(a => a.TrialRemindersSentCount).SingleAsync());
    }

    [Fact]
    public async Task An_abandoned_checkout_does_not_end_the_trial_notices_but_a_paid_subscription_does()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var abandoned = await TrialAdviserAsync(db, DateTime.UtcNow.AddDays(2.5), noticesSent: 0);
        var paid = await TrialAdviserAsync(db, DateTime.UtcNow.AddDays(2.5), noticesSent: 0);
        foreach (var (id, paidThrough) in new[] { (abandoned, (DateTime?)null), (paid, (DateTime?)DateTime.UtcNow.AddDays(20)) })
        {
            var ruleId = await db.AgentUsers.Where(a => a.Id == id).Select(a => a.PackageId).SingleAsync();
            db.Billings.Add(new IPRO.Entities.Billing
            {
                AgentUserId = id, BillingRuleId = ruleId, Amount = 40m, Status = BillingStatus.Cancelled, Period = BillingPeriod.Monthly,
                StartDate = DateTime.UtcNow.AddDays(-1), CancelledAt = DateTime.UtcNow.AddHours(-1), PaidThroughAt = paidThrough
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var email = new RecordingEmail();

        await TrialJob(db, email).RunAsync();

        var mail = Assert.Single(email.Sent);
        Assert.Equal(await AddressAsync(db, abandoned), mail.To);
        Assert.Equal("Your IPRO trial ends in 3 days", mail.Subject);
    }

    // ---- S01-20: Did You Know mail of a deleted article -------------------------------------------------------

    [Fact]
    public async Task Queued_did_you_know_mail_of_a_deleted_article_is_retired_and_the_rest_still_goes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await SeedAgentAsync(db, "b21d", trialEndsAt: DateTime.UtcNow.AddDays(30));
        var kept = new Article { AgentUserId = agentId, Title = "Kept article", Content = "<p>kept</p>", IsPublished = true };
        var deleted = new Article { AgentUserId = agentId, Title = "Deleted article", Content = "<p>gone</p>", IsPublished = true };
        var client = new Client { AgentUserId = agentId, FirstName = "Ava", LastName = "Example", Email = $"{Guid.NewGuid():N}"[..12] + "@example.test" };
        db.AddRange(kept, deleted, client);
        await db.SaveChangesAsync();
        var keptItem = new DidYouKnowEmailQueueItem { ArticleId = kept.Id, ClientId = client.Id, ScheduledForUtc = DateTime.UtcNow.AddMinutes(-5) };
        var orphan = new DidYouKnowEmailQueueItem { ArticleId = deleted.Id, ClientId = client.Id, ScheduledForUtc = DateTime.UtcNow.AddMinutes(-5) };
        db.AddRange(keptItem, orphan);
        await db.SaveChangesAsync();
        db.Articles.Remove(deleted);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var email = new RecordingEmail();
        await new DidYouKnowEmailDispatchJob(db, email, new StubConsent(), new ConfigurationBuilder().Build(),
            NullLogger<DidYouKnowEmailDispatchJob>.Instance).RunAsync();

        var retired = await db.DidYouKnowEmailQueueItems.AsNoTracking().SingleAsync(q => q.Id == orphan.Id);
        Assert.NotNull(retired.SentAtUtc);
        Assert.Equal(DidYouKnowQueueStatuses.Failed, retired.Status);
        Assert.Equal(DidYouKnowEmailDispatchJob.ArticleDeletedReason, retired.FailureReason);
        Assert.Single(email.Sent);
        Assert.Equal(DidYouKnowQueueStatuses.Sent, (await db.DidYouKnowEmailQueueItems.AsNoTracking().SingleAsync(q => q.Id == keptItem.Id)).Status);
    }

    // ---- S01-22: the follow-up reminder day after an error ----------------------------------------------------

    [Fact]
    public async Task An_error_after_the_follow_up_day_is_claimed_hands_the_day_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await SeedAgentAsync(db, "b21f", timeZone: AgentLocalTime.DefaultTimeZone);
        var client = new Client { AgentUserId = agentId, FirstName = "Dana", LastName = "Example", Email = $"{Guid.NewGuid():N}"[..12] + "@example.test" };
        db.Add(client);
        await db.SaveChangesAsync();
        db.Add(new ClientFollowUp { ClientId = client.Id, Title = "Call about the renewal", DueAt = new DateTime(2026, 9, 21) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var job = new FollowUpReminderJob(db, new GrantAll(), new RecordingEmail { Throw = true },
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "https://app.example.test" }).Build(),
            NullLogger<FollowUpReminderJob>.Instance)
        {
            // Monday 2026-09-21, 11:30 UTC: 07:30 in Toronto.
            Clock = () => new DateTime(2026, 9, 21, 11, 30, 0, DateTimeKind.Utc)
        };
        await job.RunAsync();

        var row = await db.AgentFollowUpReminders.AsNoTracking().SingleAsync(r => r.AgentUserId == agentId);
        Assert.Null(row.LastDecidedOn);
    }

    // ---- set-up -------------------------------------------------------------------------------------------------

    private static PayPalBillingService Service(IPRODbContext db, IEmailService email, IHttpClientFactory http, bool withCredentials = false) => new(
        new UnitOfWork(db), db, http, email,
        Options.Create(withCredentials ? new PayPalSettings { ClientId = "test-client", ClientSecret = "test-secret" } : new PayPalSettings()),
        new ConfigurationBuilder().Build(), NullLogger<PayPalBillingService>.Instance);

    private static PayPalBillingService RefusedService(IPRODbContext db) => Service(db, new RecordingEmail(), new RefusingHttpClientFactory(), withCredentials: true);

    private static async Task<(int AgentId, int RuleId)> SeedAgentAsync(IPRODbContext db, string prefix, string? timeZone = null, DateTime? trialEndsAt = null)
    {
        var rule = new BillingRule { PackageName = $"{prefix}-{Guid.NewGuid():N}"[..20], MonthlyPrice = 40m, IsActive = true };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"{prefix}-{Guid.NewGuid():N}"[..20],
            Email = $"{prefix}-{Guid.NewGuid():N}"[..14] + "@example.test",
            FirstName = "Pat", LastName = "Sample",
            DomainName = $"{prefix}-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario",
            PackageId = rule.Id, IsActive = true,
            TimeZone = timeZone ?? string.Empty,
            TrialEndsAt = trialEndsAt
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return (agent.Id, rule.Id);
    }

    // The shape Batch16BillingKeysTests reaches PayPal with: Ontario, a package with synced plans, a finished convert.
    private static async Task<(int AgentId, int RuleId)> SeedAgentWithPlanAsync(IPRODbContext db)
    {
        if (!await db.ProvinceTaxRates.AnyAsync(t => t.ProvinceCode == "ON"))
            db.Add(new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "Ontario", Rate = 0.13m, TaxLabel = "ON 13% HST", IsActive = true });
        var rule = new BillingRule
        {
            PackageName = $"B21-{Guid.NewGuid():N}"[..20],
            MonthlyPrice = 40m, AnnualPrice = 400m, SetupFee = 150m, IsActive = true,
            PayPalMonthlyPlanId = "P-B21-M", PayPalAnnualPlanId = "P-B21-A"
        };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"b21-{Guid.NewGuid():N}"[..20],
            Email = $"b21-{Guid.NewGuid():N}"[..12] + "@example.test",
            FirstName = "Pat", LastName = "Sample",
            DomainName = $"b21-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario",
            PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.Add(new SubscriptionChange
        {
            AgentUserId = agent.Id, RequestedBillingRuleId = rule.Id,
            ChangeType = SubscriptionChangeType.Downgrade, Status = SubscriptionChangeStatus.Applied,
            ProratedCredit = 250m, EffectiveDate = DateTime.UtcNow.AddDays(-1), AppliedAt = DateTime.UtcNow.AddDays(-1), CreatedAt = DateTime.UtcNow.AddDays(-2)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (agent.Id, rule.Id);
    }

    // A capped code (one slot of five used by nobody yet), half off for three months, typed at sign-up.
    private static async Task<int> SeedCappedPromotionAsync(IPRODbContext db, int agentId, int ruleId)
    {
        var promo = new PromotionCode
        {
            Code = $"B21{Guid.NewGuid():N}"[..14].ToUpperInvariant(),
            RestrictedBillingRuleId = ruleId, MaxRedemptions = 5, RedemptionCount = 0, IsActive = true,
            RecurringDiscountType = PromoDiscountType.PercentOff, RecurringDiscountValue = 50m, RecurringDurationCycles = 3
        };
        db.Add(promo);
        await db.SaveChangesAsync();
        var agent = await db.AgentUsers.SingleAsync(a => a.Id == agentId);
        agent.PromotionCode = promo.Code;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return promo.Id;
    }

    private static async Task<IPRO.Entities.Billing> SeedBillingAsync(IPRODbContext db, int agentId, int ruleId, decimal amount, string planId,
        DateTime nextBilling, BillingStatus status = BillingStatus.Active)
    {
        var billing = new IPRO.Entities.Billing
        {
            AgentUserId = agentId, BillingRuleId = ruleId, Amount = amount, Currency = "CAD", Status = status,
            Period = BillingPeriod.Monthly, StartDate = Start, NextBillingDate = nextBilling, PayPalPlanId = planId
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        return billing;
    }

    private static async Task SeedInvoiceAsync(IPRODbContext db, IPRO.Entities.Billing billing, string payPalTransactionId)
    {
        db.Add(new Invoice
        {
            BillingId = billing.Id, AgentUserId = billing.AgentUserId, InvoiceNumber = $"B21-{Guid.NewGuid():N}"[..20],
            SubTotal = 40m, Total = 45.20m, TaxAmount = 5.20m, TaxRate = 0.13m, Currency = "CAD",
            PayPalTransactionId = payPalTransactionId, IssuedAt = DateTime.UtcNow.AddHours(-30), IsPaid = false
        });
        await db.SaveChangesAsync();
    }

    private static ClientInvoicesController Invoices(IPRODbContext db, IEmailService email, int agentId) =>
        Wire(new ClientInvoicesController(db, new GrantAll(), new ClientInvoiceService(new UnitOfWork(db)), email,
            new ConfigurationBuilder().Build()), agentId);

    private static async Task<int> SeedInvoicingAgentAsync(IPRODbContext db)
    {
        var (agentId, _) = await SeedAgentAsync(db, "b21i");
        return agentId;
    }

    private static async Task<int> SeedOverdueInvoiceAsync(IPRODbContext db, int agentId)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Ava", LastName = "Example", Email = $"{Guid.NewGuid():N}"[..12] + "@example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var invoice = new ClientInvoice
        {
            AgentUserId = agentId, ClientId = client.Id,
            DocumentType = ClientInvoiceDocumentType.Invoice, Status = ClientInvoiceStatus.Sent,
            DocumentNumber = $"B21-{Guid.NewGuid():N}"[..20], Total = 120m, Currency = "CAD",
            ViewToken = Guid.NewGuid().ToString("N"),
            IssueDate = DateTime.UtcNow.Date.AddDays(-15), DueDate = DateTime.UtcNow.Date.AddDays(-5),
            SentAt = DateTime.UtcNow.AddDays(-15)
        };
        db.ClientInvoices.Add(invoice);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return invoice.Id;
    }

    private static async Task<int> TrialAdviserAsync(IPRODbContext db, DateTime trialEndsAt, int noticesSent)
    {
        var rule = new BillingRule { PackageName = $"b21t-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m, AnnualPrice = 600m, TrialReminderDayOffsets = "7,3,1" };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"b21t-{Guid.NewGuid():N}"[..20], Email = $"b21t-{Guid.NewGuid():N}"[..14] + "@example.test",
            FirstName = "Trial", LastName = "Check", DomainName = $"b21t-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario", PackageId = rule.Id, TrialEndsAt = trialEndsAt, IsActive = true,
            TimeZone = string.Empty, TrialRemindersSentCount = noticesSent
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return agent.Id;
    }

    private static Task<string> AddressAsync(IPRODbContext db, int agentId) =>
        db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.Email).SingleAsync();

    private static TrialReminderJob TrialJob(IPRODbContext db, IEmailService email) =>
        new(db, email, new ConfigurationBuilder().Build(), NullLogger<TrialReminderJob>.Instance);

    private static T Wire<T>(T controller, int agentId) where T : Controller
    {
        var ctx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        controller.TempData = new TempDataDictionary(ctx, new NoTempData());
        return controller;
    }

    private sealed record SentMail(string To, string Subject, string Html);

    private sealed class RecordingEmail : IEmailService
    {
        public List<SentMail> Sent { get; } = new();
        public bool Refuse { get; init; }
        public bool Throw { get; init; }
        // Runs once, inside the first send, before it is recorded: a second press arriving mid-send.
        public Func<Task<IActionResult>>? DuringFirstSend { get; set; }

        public async Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            if (Throw) throw new InvalidOperationException("The mail service fell over.");
            if (Refuse) return EmailSendResult.Failed("Recipient address rejected.");
            var during = DuringFirstSend;
            DuringFirstSend = null;
            if (during != null) await during();
            Sent.Add(new SentMail(toEmail, subject, htmlBody));
            return EmailSendResult.Sent($"msg-{Sent.Count}");
        }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }

    private sealed class GrantAll : IPRO.Business.Interfaces.IPackageEntitlementService
    {
        public Task<IPRO.Business.Interfaces.PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new IPRO.Business.Interfaces.PackageFeatureAccess { FeatureCode = featureCode, IsIncluded = true });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(true);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.Distinct().ToDictionary(a => a, _ => true));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    private sealed class StubConsent : IEmailConsentService
    {
        public bool IsSuppressed(Client client, EmailChannel channel, bool designSurvivesOptOut = false) => false;
        public Task<SuppressionResult> SuppressAllAsync(Client client, string source) => throw new NotSupportedException();
        public Task ResubscribeAsync(Client client) => throw new NotSupportedException();
        public bool LiftBounceSuppression(Client client) => throw new NotSupportedException();
        public Task<int> CancelSuppressedDripEnrollmentsAsync(int batchLimit = 500) => Task.FromResult(0);
        public Task<string> GetOrCreateTokenAsync(Client client) => Task.FromResult("tok");
        public string BuildPreferencesUrl(string token) => $"https://example.test/prefs/{token}";
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    // PayPal unreachable: every request fails the way a network error does.
    private sealed class RefusingHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new RefuseHandler());

        private sealed class RefuseHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => throw new HttpRequestException("PayPal could not be reached (test).");
        }
    }
}
