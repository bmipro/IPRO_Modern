using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Scheduler;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;
using EBilling = IPRO.Entities.Billing;

namespace IPRO.IntegrationTests;

// TODO 689 (the owner's decision no. 24 of 2026-12-01): a sign-up that never pays is removed automatically after 30
// days (UnpaidSignupRemovalJob). The job deletes accounts with nobody looking, so most of this file is about the
// accounts it must LEAVE: one test for each guard, then the account it does remove (with its audit entry), the cap
// of 20 a run, and a failed erasure stopping the run.
//
// "No invoice" had two readings, built behind UnpaidSignupRemovalJob.AbandonedCheckoutCountsAsNeverPaid: sign-up starts
// the PayPal checkout at once, which writes an unpaid invoice, so to the letter only a sign-up whose checkout never
// started would be removed. The owner was asked and said on 2026-12-01: "yes, cover the abandoned PayPal checkout",
// so the job ships with the switch ON. Both readings stay tested. The guard tests run the job BOTH ways: as it
// ships (where each guard has to hold on its own, and the log says why), then to the letter.
//
// The guard tests share one database (made once for the class): each test makes its own account, runs the job and
// looks at its own account only, so the order of the tests does not matter. The cap and the failed erasure count
// accounts, so each has a database of its own.
public class TwelfthBatch683ADataTests : IClassFixture<TwelfthBatch683ADataTests.SharedDatabase>
{
    // Any moment more than 30 days after 2026-11-30 serves: the job takes "now" as an argument.
    private static readonly DateTime Now = new(2027, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SharedDatabase _shared;

    public TwelfthBatch683ADataTests(SharedDatabase shared) => _shared = shared;

    public sealed class SharedDatabase : IAsyncLifetime
    {
        public TestDatabase Db { get; private set; } = null!;
        // With the ledger guard, as production: an erasure keeps the financial rows.
        public async Task InitializeAsync() => Db = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        public async Task DisposeAsync() => await Db.DisposeAsync();
    }

    // ================================================================ the account that IS removed ==

    [Fact]
    public async Task T689_a_sign_up_that_never_paid_is_removed_after_thirty_days_with_an_audit_entry_and_its_user_name_is_free_again()
    {
        int agentId;
        string userName;
        await using (var db = _shared.Db.CreateContext())
        {
            agentId = await SignupAsync(db);
            userName = await db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.UserName).SingleAsync();
            // What sign-up writes for every account: a website with a page, and a starter article.
            var template = new WebsiteTemplate { TemplateKey = $"t-{Guid.NewGuid():N}"[..16], Name = "T" };
            db.Add(template);
            await db.SaveChangesAsync();
            var website = new AgentWebsite { AgentUserId = agentId, TemplateId = template.Id, IsPublished = true };
            db.Add(website);
            await db.SaveChangesAsync();
            db.Add(new WebsitePage { AgentWebsiteId = website.Id, Title = "Home", Slug = "home", IsPublished = true, IsHomePage = true, SortOrder = 0 });
            db.Add(new Article { AgentUserId = agentId, Title = "Starter article", Summary = "Summary", Content = "<p>Body</p>", IsPublished = true });
            await db.SaveChangesAsync();
        }

        var (removed, log) = await RunJobAsync(_shared.Db);   // as it ships
        Assert.True(removed >= 1);

        await using (var db = _shared.Db.CreateContext())
        {
            Assert.False(await db.AgentUsers.AsNoTracking().AnyAsync(a => a.Id == agentId));
            Assert.False(await db.PendingSignupWelcomes.AsNoTracking().AnyAsync(w => w.AgentUserId == agentId));
            Assert.False(await db.AgentWebsites.AsNoTracking().AnyAsync(w => w.AgentUserId == agentId));
            Assert.False(await db.Articles.AsNoTracking().AnyAsync(a => a.AgentUserId == agentId));

            var entry = Assert.Single(await db.AdminAuditLogEntries.AsNoTracking().Where(e => e.Details.Contains($"(id {agentId},")).ToListAsync());
            Assert.Equal(("UnpaidSignupRemoved", UnpaidSignupRemovalJob.AuditUser, 0), (entry.Action, entry.AdminUsername, entry.AdminUserId));
            Assert.Equal("system (unpaid sign-ups)", entry.AdminUsername);
            Assert.Contains($"Sign-up '{userName}' (id {agentId}, created 2027-01-20) removed automatically: no payment in 30 days", entry.Details);
            // The lead's own details are not kept in the log: the user name and the id are all it says of them.
            Assert.DoesNotContain("@example.test", entry.Details);
            Assert.DoesNotContain("Never Paid", entry.Details);

            // The user name is free: a new sign-up can take it.
            db.Add(new AgentUser
            {
                UserName = userName, Email = $"again-{Guid.NewGuid():N}"[..18] + "@example.test", FirstName = "Came", LastName = "Back",
                DomainName = $"again-{Guid.NewGuid():N}"[..24], CreatedAt = Now, LastLoginAt = Now
            });
            await db.SaveChangesAsync();
        }
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains($"account {agentId} ({userName}), created 2027-01-20, was removed after 30 days without a payment"));
    }

    // The owner, 2026-12-01: "yes, cover the abandoned PayPal checkout". A checkout that was started and never
    // finished leaves an UNPAID invoice, a billing row and a Subscribe change. To the letter ("no invoice") the account
    // would stay; as the job ships it counts as never having paid, and goes after 30 days. Its financial rows are kept.
    [Fact]
    public async Task T689_an_abandoned_paypal_checkout_does_not_keep_the_account_and_to_the_letter_it_would()
    {
        int agentId;
        Checkout checkout;
        await using (var db = _shared.Db.CreateContext())
        {
            agentId = await SignupAsync(db);
            checkout = await CheckoutAsync(db, agentId);   // voided by the 48-hour sweep: billing and change Cancelled, the invoice unpaid
        }
        Assert.True(UnpaidSignupRemovalJob.AbandonedCheckoutCountsAsNeverPaid);   // the owner's answer

        // To the letter: left alone, and not looked at one by one (the run says how many there are).
        var (_, toTheLetter) = await RunJobAsync(_shared.Db, abandonedCheckoutCounts: false);
        await using (var db = _shared.Db.CreateContext())
        {
            Assert.True(await db.AgentUsers.AsNoTracking().AnyAsync(a => a.Id == agentId && a.IsActive));
            Assert.True(await db.PendingSignupWelcomes.AsNoTracking().AnyAsync(w => w.AgentUserId == agentId));
        }
        Assert.Contains(toTheLetter.Lines, l => l.Text.Contains("have an invoice on record") && l.Text.Contains("AbandonedCheckoutCountsAsNeverPaid is off"));
        Assert.DoesNotContain(toTheLetter.Lines, l => l.Text.Contains($"account {agentId} "));

        // As it ships: removed.
        var (removed, _) = await RunJobAsync(_shared.Db);
        Assert.True(removed >= 1);
        await AssertRemovedWithItsFinancialRowsKeptAsync(agentId, checkout);
    }

    // PayPal's EXPIRED notice for a checkout nobody approved ends its billing row as Expired, not Cancelled. Nothing
    // on it ever ran or was paid: it is an abandoned checkout like the other, and must not keep the account for ever.
    [Fact]
    public async Task T689_a_checkout_that_expired_without_ever_running_or_being_paid_does_not_keep_the_account()
    {
        int agentId;
        Checkout checkout;
        await using (var db = _shared.Db.CreateContext())
        {
            agentId = await SignupAsync(db);
            checkout = await CheckoutAsync(db, agentId, BillingStatus.Expired);   // its Subscribe change cancelled, never applied; the invoice unpaid
        }

        var (removed, _) = await RunJobAsync(_shared.Db);
        Assert.True(removed >= 1);
        await AssertRemovedWithItsFinancialRowsKeptAsync(agentId, checkout);
    }

    // A checkout PayPal could not start (the billing row Failed), and one the person began twice: both never ran.
    [Fact]
    public async Task T689_a_failed_checkout_and_a_second_attempt_do_not_keep_the_account()
    {
        int agentId;
        Checkout failed, second;
        await using (var db = _shared.Db.CreateContext())
        {
            agentId = await SignupAsync(db);
            failed = await CheckoutAsync(db, agentId, BillingStatus.Failed);
            second = await CheckoutAsync(db, agentId);
        }

        var (removed, _) = await RunJobAsync(_shared.Db);
        Assert.True(removed >= 1);
        await using var check = _shared.Db.CreateContext();
        Assert.False(await check.AgentUsers.AsNoTracking().AnyAsync(a => a.Id == agentId));
        Assert.True(await check.Invoices.AsNoTracking().AnyAsync(i => i.Id == failed.InvoiceId));
        Assert.True(await check.Invoices.AsNoTracking().AnyAsync(i => i.Id == second.InvoiceId));
    }

    // ================================================================ the accounts that are LEFT ALONE: one guard each ==

    [Fact]
    public Task T689_left_alone_a_paid_invoice() =>
        LeftAloneAsync("it has a paid invoice", (db, id) => CheckoutAsync(db, id, paid: true));

    // A payment PayPal reported that settled nothing here: the invoice carries its sale id beside the subscription's.
    [Fact]
    public Task T689_left_alone_a_payment_on_record() =>
        LeftAloneAsync("it has an invoice that carries a payment reference from PayPal", (db, id) => CheckoutAsync(db, id, saleRecorded: true));

    // A paying customer whose welcome was never taken (the subscription PayPal's own message started).
    [Fact]
    public Task T689_left_alone_an_active_subscription() =>
        LeftAloneAsync("it has a subscription or a checkout that is active or under way",
            (db, id) => CheckoutAsync(db, id, BillingStatus.Active, SubscriptionChangeStatus.Applied, applied: true, paid: true));

    // After 48 hours a checkout that is STILL pending is one the sweep would not void: PayPal said it was approved
    // or active (an activation was lost), or could not be asked. Even unpaid on our books, it is never removed.
    [Fact]
    public Task T689_left_alone_a_checkout_under_way() =>
        LeftAloneAsync("it has a subscription or a checkout that is active or under way",
            (db, id) => CheckoutAsync(db, id, BillingStatus.Pending, SubscriptionChangeStatus.Pending));

    // Expired is also what a REAL subscription becomes when it runs out. Each thing that shows it once ran or was
    // paid keeps the account, on its own.
    [Fact]
    public Task T689_left_alone_a_subscription_that_once_ran_and_then_expired() =>
        LeftAloneAsync("it has a change of subscription that is not a first checkout left unfinished",
            (db, id) => CheckoutAsync(db, id, BillingStatus.Expired, SubscriptionChangeStatus.Applied, applied: true));

    [Fact]
    public Task T689_left_alone_an_expired_row_with_a_paid_invoice() =>
        LeftAloneAsync("it has a paid invoice", (db, id) => CheckoutAsync(db, id, BillingStatus.Expired, paid: true));

    [Fact]
    public Task T689_left_alone_an_expired_row_with_a_payment_on_record() =>
        LeftAloneAsync("it has an invoice that carries a payment reference from PayPal", (db, id) => CheckoutAsync(db, id, BillingStatus.Expired, saleRecorded: true));

    [Fact]
    public Task T689_left_alone_an_expired_row_with_time_paid_through() =>
        LeftAloneAsync("it has a subscription that was paid through a date", (db, id) => CheckoutAsync(db, id, BillingStatus.Expired, paidThrough: Now.AddDays(-10)));

    [Fact]
    public Task T689_left_alone_an_expired_row_with_a_refund_on_record() =>
        LeftAloneAsync("it has a refund on record", (db, id) => CheckoutAsync(db, id, BillingStatus.Expired, refund: RefundStatus.Pending));

    // How a real subscription ends through PayPal or the adviser: a Cancel change is written beside it.
    [Fact]
    public Task T689_left_alone_an_expired_row_with_its_cancellation_on_record() =>
        LeftAloneAsync("it has a change of subscription that is not a first checkout left unfinished",
            async (db, id) =>
            {
                var checkout = await CheckoutAsync(db, id, BillingStatus.Expired);
                db.Add(new SubscriptionChange
                {
                    AgentUserId = id, RequestedBillingRuleId = checkout.BillingRuleId, BillingId = checkout.BillingId, ChangeType = SubscriptionChangeType.Cancel,
                    Status = SubscriptionChangeStatus.Applied, EffectiveDate = Now.AddDays(-35), AppliedAt = Now.AddDays(-35)
                });
                await db.SaveChangesAsync();
            });

    // An expired row with no checkout behind it at all: the rows cannot say it never ran, so the account stays.
    [Fact]
    public Task T689_left_alone_an_expired_row_the_records_cannot_speak_for() =>
        LeftAloneAsync("it has a billing row with no checkout behind it",
            async (db, id) =>
            {
                var rule = await RuleAsync(db);
                db.Add(new EBilling
                {
                    AgentUserId = id, BillingRuleId = rule.Id, PayPalSubscriptionId = $"I-{Guid.NewGuid():N}"[..14].ToUpperInvariant(), Amount = 60m,
                    Status = BillingStatus.Expired, Period = BillingPeriod.Monthly, StartDate = Now.AddDays(-40), CreatedAt = Now.AddDays(-40)
                });
                await db.SaveChangesAsync();
            });

    // A subscription that started and was cancelled since: the change that started it was applied.
    [Fact]
    public Task T689_left_alone_a_past_subscription() =>
        LeftAloneAsync("it has a change of subscription that is not a first checkout left unfinished",
            (db, id) => CheckoutAsync(db, id, BillingStatus.Cancelled, SubscriptionChangeStatus.Applied, applied: true));

    [Fact]
    public Task T689_left_alone_a_cancellation_on_record() =>
        LeftAloneAsync("it has a change of subscription that is not a first checkout left unfinished",
            async (db, id) =>
            {
                var checkout = await CheckoutAsync(db, id);
                db.Add(new SubscriptionChange
                {
                    AgentUserId = id, RequestedBillingRuleId = checkout.BillingRuleId, BillingId = checkout.BillingId, ChangeType = SubscriptionChangeType.Cancel,
                    Status = SubscriptionChangeStatus.Applied, EffectiveDate = Now.AddDays(-35), AppliedAt = Now.AddDays(-35)
                });
                await db.SaveChangesAsync();
            });

    [Fact]
    public Task T689_left_alone_time_paid_through() =>
        LeftAloneAsync("it has a subscription that was paid through a date",
            (db, id) => CheckoutAsync(db, id, paidThrough: Now.AddDays(-10)));

    [Fact]
    public Task T689_left_alone_a_refund_on_record() =>
        LeftAloneAsync("it has a refund on record", (db, id) => CheckoutAsync(db, id, refund: RefundStatus.Pending));

    [Fact]
    public Task T689_left_alone_a_trial() =>
        LeftAloneAsync("it has or had a trial", shape: a => a.TrialEndsAt = Now.AddDays(-20));

    [Fact]
    public Task T689_left_alone_a_trial_invitation() =>
        LeftAloneAsync("it used a trial invitation", async (db, id) =>
        {
            var rule = await RuleAsync(db);
            var code = new TrialInviteCode { Code = $"TRY{Guid.NewGuid():N}"[..14].ToUpperInvariant(), BillingRuleId = rule.Id };
            db.Add(code);
            await db.SaveChangesAsync();
            db.Add(new TrialInviteCodeRedemption { TrialInviteCodeId = code.Id, AgentUserId = id, RedeemedAt = Now.AddDays(-40) });
            await db.SaveChangesAsync();
        });

    [Fact]
    public Task T689_left_alone_a_promotion_redeemed() =>
        LeftAloneAsync("it redeemed a promotion code (a subscription started)", async (db, id) =>
        {
            var rule = await RuleAsync(db);
            var promo = new PromotionCode { Code = $"PR{Guid.NewGuid():N}"[..14].ToUpperInvariant() };
            db.Add(promo);
            await db.SaveChangesAsync();
            db.Add(new PromotionCodeRedemption { PromotionCodeId = promo.Id, AgentUserId = id, BillingRuleId = rule.Id, RedeemedAt = Now.AddDays(-40) });
            await db.SaveChangesAsync();
        });

    // Accounts from before 2026-11-30 have no owed welcome, so the job cannot reach them; the date is checked as well.
    [Fact]
    public async Task T689_left_alone_an_account_created_before_2026_11_30_and_the_first_moment_after_is_not()
    {
        Assert.Equal(new DateTime(2026, 11, 30, 5, 0, 0, DateTimeKind.Utc), UnpaidSignupRemovalJob.NeverBefore);   // midnight Eastern
        int before, onTheDay;
        await using (var db = _shared.Db.CreateContext())
        {
            before = await SignupAsync(db, shape: a => { a.CreatedAt = UnpaidSignupRemovalJob.NeverBefore.AddMinutes(-1); a.LastLoginAt = a.CreatedAt; });
            onTheDay = await SignupAsync(db, shape: a => { a.CreatedAt = UnpaidSignupRemovalJob.NeverBefore; a.LastLoginAt = a.CreatedAt; });
        }
        await AssertLeftAloneAsync(before, "it was created before 2026-11-30");
        await using var check = _shared.Db.CreateContext();
        Assert.False(await check.AgentUsers.AsNoTracking().AnyAsync(a => a.Id == onTheDay));
    }

    [Fact]
    public Task T689_left_alone_a_welcome_owed_for_less_than_thirty_days() =>
        LeftAloneAsync(null, ageDays: 29);   // not yet the job's to look at: no line about it at all

    [Fact]
    public Task T689_left_alone_an_account_younger_than_thirty_days() =>
        LeftAloneAsync("the account is not yet 30 days old", ageDays: 29, welcomeAgeDays: 31);

    [Fact]
    public Task T689_left_alone_someone_signed_in_lately() =>
        LeftAloneAsync("someone signed in to it in the last 30 days", shape: a => a.LastLoginAt = Now.AddDays(-2));

    // An account SuperAdmin made, or any account with no owed welcome: never the job's, however old and unpaid.
    [Fact]
    public Task T689_left_alone_an_account_with_no_owed_welcome() =>
        LeftAloneAsync(null, ageDays: 90, welcome: false, shape: a => a.CreatedAt = Now.AddDays(-90));

    [Fact]
    public Task T689_left_alone_a_suspended_account() =>
        LeftAloneAsync("it is deactivated or suspended", shape: a => { a.IsActive = false; a.SuspendedAt = Now.AddDays(-5); });

    [Fact]
    public Task T689_left_alone_clients() =>
        LeftAloneAsync("it has clients", async (db, id) =>
        {
            db.Add(new Client { AgentUserId = id, FirstName = "Real", LastName = "Client", Email = $"{Guid.NewGuid():N}"[..12] + "@example.test" });
            await db.SaveChangesAsync();
        });

    [Fact]
    public Task T689_left_alone_a_referral_of_its_own() =>
        LeftAloneAsync("it has referred someone (Refer a Friend)", async (db, id) =>
        {
            db.Add(new Referral { AgentUserId = id, FriendAgentUserId = 900000 + id, Code = "OWN-CODE", FriendName = "A Friend", SignedUpAt = Now.AddDays(-35), UpdatedAt = Now.AddDays(-35) });
            await db.SaveChangesAsync();
        });

    [Fact]
    public Task T689_left_alone_a_support_ticket() =>
        LeftAloneAsync("it has written to support", async (db, id) =>
        {
            db.Add(new SupportTicket { AgentUserId = id, Subject = "I could not pay" });
            await db.SaveChangesAsync();
        });

    [Fact]
    public Task T689_left_alone_a_website_setup_fee_payment_under_way() =>
        LeftAloneAsync("it has a website setup-fee payment under way", async (db, id) =>
        {
            db.Add(new AgentOwnWebsite { AgentUserId = id, SetupFeeWaived = 200m, SetupFeeOrderId = "ORDER-689", SetupFeeOrderTotal = 226m });
            await db.SaveChangesAsync();
        });

    [Fact]
    public Task T689_left_alone_a_custom_domain() =>
        LeftAloneAsync("it has a custom domain", async (db, id) =>
        {
            var template = new WebsiteTemplate { TemplateKey = $"t-{Guid.NewGuid():N}"[..16], Name = "T" };
            db.Add(template);
            await db.SaveChangesAsync();
            var website = new AgentWebsite { AgentUserId = id, TemplateId = template.Id };
            db.Add(website);
            await db.SaveChangesAsync();
            var host = $"www.u689-{Guid.NewGuid():N}"[..20] + ".example.test";
            db.Add(new AgentDomain { AgentUserId = id, AgentWebsiteId = website.Id, DomainName = host, WwwDomain = host, RootDomain = host, IsPrimary = true });
            await db.SaveChangesAsync();
        });

    [Fact]
    public Task T689_left_alone_a_payment_connection() =>
        LeftAloneAsync("it has a payment connection", async (db, id) =>
        {
            db.Add(new AgentPaymentConnection { AgentUserId = id, Provider = PaymentProviders.Stripe, ExternalAccountId = $"acct_{id}", IsActive = false });
            await db.SaveChangesAsync();
        });

    [Fact]
    public Task T689_left_alone_an_uploaded_file() =>
        LeftAloneAsync("it has 1 uploaded file(s)", shape: a => a.PhotoUrl = $"https://blob.example.test/agent-photos/{Guid.NewGuid():N}.png");

    // ================================================================ the cap, and a failed erasure ==

    [Fact]
    public async Task T689_at_most_twenty_accounts_are_removed_in_a_run_the_oldest_first()
    {
        Assert.Equal(20, UnpaidSignupRemovalJob.MaxPerRun);
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        var ids = new List<int>();
        await using (var db = testDb.CreateContext())
            for (var i = 0; i < 25; i++) ids.Add(await SignupAsync(db, ageDays: 40 + i));   // ids[24] waited longest

        var (first, _) = await RunJobAsync(testDb);
        Assert.Equal(20, first);
        await using (var db = testDb.CreateContext())
        {
            var left = await db.AgentUsers.AsNoTracking().OrderBy(a => a.Id).Select(a => a.Id).ToListAsync();
            Assert.Equal(ids.Take(5), left);   // the five newest wait for the next run
            Assert.Equal(20, await db.AdminAuditLogEntries.AsNoTracking().CountAsync(e => e.Action == "UnpaidSignupRemoved"));
        }

        var (second, _) = await RunJobAsync(testDb);
        Assert.Equal(5, second);
        await using (var db = testDb.CreateContext())
        {
            Assert.False(await db.AgentUsers.AsNoTracking().AnyAsync());
            Assert.Equal(25, await db.AdminAuditLogEntries.AsNoTracking().CountAsync(e => e.Action == "UnpaidSignupRemoved"));
        }
        Assert.Equal(0, (await RunJobAsync(testDb)).Removed);
    }

    // No ledger guard on this database: the erasure of an account with financial rows is vetoed and rolled back
    // (the eraser's own retention check), which is a failed erasure as the job meets it. The eraser locks an account
    // out BEFORE its transaction; left like that, the account stayed deactivated for good, no later run tried it
    // again, and its owner could not sign in to pay. The job puts it back as it was.
    [Fact]
    public async Task T689_a_failed_erasure_stops_the_run_leaves_the_account_active_and_is_written_to_the_audit_log()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int fails, next;
        string failsName;
        Checkout checkout;
        await using (var db = testDb.CreateContext())
        {
            fails = await SignupAsync(db, ageDays: 45);          // looked at first: it has waited longest
            checkout = await CheckoutAsync(db, fails);
            next = await SignupAsync(db, ageDays: 40);
            failsName = await db.AgentUsers.AsNoTracking().Where(a => a.Id == fails).Select(a => a.UserName).SingleAsync();
        }

        var (removed, log) = await RunJobAsync(testDb);
        Assert.Equal(0, removed);
        await using (var db = testDb.CreateContext())
        {
            // Nothing of the first account was deleted, and it can still sign in: active, as it was.
            var kept = await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == fails);
            Assert.True(kept.IsActive);
            Assert.Equal(failsName, kept.UserName);
            Assert.True(await db.Billings.AsNoTracking().AnyAsync(b => b.Id == checkout.BillingId));
            Assert.True(await db.Invoices.AsNoTracking().AnyAsync(i => i.Id == checkout.InvoiceId));
            Assert.True(await db.SubscriptionChanges.AsNoTracking().AnyAsync(c => c.Id == checkout.ChangeId));
            Assert.True(await db.PendingSignupWelcomes.AsNoTracking().AnyAsync(w => w.AgentUserId == fails));
            // The run stopped: the next account, which nothing was wrong with, was not touched.
            Assert.True((await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == next)).IsActive);

            var entry = Assert.Single(await db.AdminAuditLogEntries.AsNoTracking().ToListAsync());
            Assert.Equal(("UnpaidSignupRemovalFailed", UnpaidSignupRemovalJob.AuditUser), (entry.Action, entry.AdminUsername));
            Assert.Contains($"Sign-up '{failsName}' (id {fails},", entry.Details);
            Assert.Contains("was NOT removed", entry.Details);
            Assert.Contains("nothing was deleted, and the account is active again, as it was", entry.Details);
        }
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Error && l.Text.Contains("RETENTION VIOLATION") && l.Text.Contains("The run stops here."));

        // The account is not passed by as "deactivated" from now on: the next run tries it again. While the fault
        // lasts it fails again, is written down again, and the run stops again.
        var (again, secondLog) = await RunJobAsync(testDb);
        Assert.Equal(0, again);
        Assert.DoesNotContain(secondLog.Lines, l => l.Text.Contains($"account {fails} was NOT removed"));
        await using (var db = testDb.CreateContext())
        {
            Assert.True((await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == fails)).IsActive);
            Assert.True((await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == next)).IsActive);
            Assert.Equal(2, await db.AdminAuditLogEntries.AsNoTracking().CountAsync(e => e.Action == "UnpaidSignupRemovalFailed"));
        }

        // The fault mended (here: the ledger guard that production has is put on): the same account goes at the next run.
        await using (var db = testDb.CreateContext())
            await FinancialLedgerSchemaGuard.EnsureAsync(db);
        var (mended, _) = await RunJobAsync(testDb);
        Assert.Equal(2, mended);
        await using (var db = testDb.CreateContext())
        {
            Assert.False(await db.AgentUsers.AsNoTracking().AnyAsync());
            Assert.True(await db.Invoices.AsNoTracking().AnyAsync(i => i.Id == checkout.InvoiceId));
        }
    }

    [Fact]
    public void T689_thirty_days_twenty_a_run_and_abandoned_checkouts_are_covered()
    {
        Assert.Equal(30, UnpaidSignupRemovalJob.RemoveAfterDays);
        Assert.Equal(20, UnpaidSignupRemovalJob.MaxPerRun);
        Assert.True(UnpaidSignupRemovalJob.AbandonedCheckoutCountsAsNeverPaid);   // the owner, 2026-12-01
        // The production path reads the constant: nothing sets the seam but a test.
        var source = TwoStep593.Read(@"src\IPRO.Scheduler\UnpaidSignupRemovalJob.cs");
        Assert.Contains("internal bool CountAbandonedCheckout { get; init; } = AbandonedCheckoutCountsAsNeverPaid;", source);
        Assert.Contains("public static readonly bool AbandonedCheckoutCountsAsNeverPaid = true;", source);
        Assert.Contains("AgentDataEraser.EraseAsync(_db, agentId, eraseFinancialRecords: false)", source);
        // The lock-out is put back by one statement on that account, and only when it is still locked out.
        Assert.Contains("\"UPDATE `AgentUsers` SET `IsActive` = 1 WHERE `Id` = {0} AND `IsActive` = 0\"", source);
    }

    // ================================================================ helpers ==

    private sealed record Checkout(int BillingId, int InvoiceId, int ChangeId, int BillingRuleId);

    // A self sign-up as AccountController.Register leaves it: the account, and the welcome it is owed.
    private static async Task<int> SignupAsync(IPRODbContext db, int ageDays = 40, int? welcomeAgeDays = null, bool welcome = true, Action<AgentUser>? shape = null)
    {
        var created = Now.AddDays(-ageDays);
        var agent = new AgentUser
        {
            UserName = $"u689-{Guid.NewGuid():N}"[..20],
            Email = $"u689-{Guid.NewGuid():N}"[..18] + "@example.test",
            FirstName = "Never", LastName = "Paid",
            DomainName = $"u689-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario",
            IsActive = true, CreatedAt = created, LastLoginAt = created
        };
        shape?.Invoke(agent);
        db.Add(agent);
        await db.SaveChangesAsync();
        if (welcome)
        {
            db.Add(new PendingSignupWelcome { AgentUserId = agent.Id, QueuedAt = Now.AddDays(-(welcomeAgeDays ?? ageDays)) });
            await db.SaveChangesAsync();
        }
        db.ChangeTracker.Clear();
        return agent.Id;
    }

    private static async Task<BillingRule> RuleAsync(IPRODbContext db)
    {
        var rule = new BillingRule { PackageName = $"U-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m, AnnualPrice = 600m };
        db.Add(rule);
        await db.SaveChangesAsync();
        return rule;
    }

    // The rows a checkout writes before anything is approved (BeginPaidChangeAsync): a billing, an invoice and a
    // Subscribe change. As given: the checkout nobody finished, after the 48-hour sweep voided it.
    private static async Task<Checkout> CheckoutAsync(IPRODbContext db, int agentId,
        BillingStatus billingStatus = BillingStatus.Cancelled, SubscriptionChangeStatus changeStatus = SubscriptionChangeStatus.Cancelled,
        bool applied = false, bool paid = false, bool saleRecorded = false, DateTime? paidThrough = null, RefundStatus refund = RefundStatus.None)
    {
        var rule = await RuleAsync(db);
        var at = Now.AddDays(-40);
        var subscriptionId = $"I-{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        var billing = new EBilling
        {
            AgentUserId = agentId, BillingRuleId = rule.Id, PayPalSubscriptionId = subscriptionId, Amount = 60m, Status = billingStatus,
            Period = BillingPeriod.Monthly, StartDate = at, CreatedAt = at, PaidThroughAt = paidThrough
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        var invoice = new Invoice
        {
            BillingId = billing.Id, AgentUserId = agentId, InvoiceNumber = $"U-{Guid.NewGuid():N}"[..20], SubTotal = 60m, TaxRate = 0.13m,
            TaxAmount = 7.80m, TaxRegion = "ON HST", Total = 67.80m, IssuedAt = at, IsPaid = paid,
            PayPalTransactionId = saleRecorded ? $"{subscriptionId}, 9SALE689" : subscriptionId
        };
        var change = new SubscriptionChange
        {
            AgentUserId = agentId, RequestedBillingRuleId = rule.Id, BillingId = billing.Id, ChangeType = SubscriptionChangeType.Subscribe,
            Status = changeStatus, EffectiveDate = at, CreatedAt = at, AppliedAt = applied ? at : null, AmountDue = 67.80m,
            RefundStatus = refund, RefundGrossAmount = refund == RefundStatus.None ? 0m : 67.80m
        };
        db.AddRange(invoice, change);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new Checkout(billing.Id, invoice.Id, change.Id, rule.Id);
    }

    // abandonedCheckoutCounts: null runs the job as it ships (the constant decides); false is the reading to the letter.
    private static async Task<(int Removed, RecordingLogger Log)> RunJobAsync(TestDatabase testDb, bool? abandonedCheckoutCounts = null)
    {
        var log = new RecordingLogger();
        await using var db = testDb.CreateContext();
        var job = abandonedCheckoutCounts == null
            ? new UnpaidSignupRemovalJob(db, log.For<UnpaidSignupRemovalJob>())
            : new UnpaidSignupRemovalJob(db, log.For<UnpaidSignupRemovalJob>()) { CountAbandonedCheckout = abandonedCheckoutCounts.Value };
        return (await job.RunAsync(Now), log);
    }

    private async Task AssertRemovedWithItsFinancialRowsKeptAsync(int agentId, Checkout checkout)
    {
        await using var db = _shared.Db.CreateContext();
        Assert.False(await db.AgentUsers.AsNoTracking().AnyAsync(a => a.Id == agentId));
        Assert.False(await db.PendingSignupWelcomes.AsNoTracking().AnyAsync(w => w.AgentUserId == agentId));
        // The financial rows are kept, as SuperAdmin's Delete keeps them: the unpaid invoice stays in the records.
        Assert.True(await db.Billings.AsNoTracking().AnyAsync(b => b.Id == checkout.BillingId));
        Assert.True(await db.Invoices.AsNoTracking().AnyAsync(i => i.Id == checkout.InvoiceId && !i.IsPaid));
        Assert.True(await db.SubscriptionChanges.AsNoTracking().AnyAsync(c => c.Id == checkout.ChangeId));
        var entry = Assert.Single(await db.AdminAuditLogEntries.AsNoTracking().Where(e => e.Details.Contains($"(id {agentId},")).ToListAsync());
        Assert.Equal("UnpaidSignupRemoved", entry.Action);
        Assert.Contains("financial rows retained: 3.", entry.Details);
    }

    // Makes one sign-up in the shared database, gives it the thing the guard is about, and checks it is left alone.
    private async Task LeftAloneAsync(string? reason, Func<IPRODbContext, int, Task>? arrange = null, Action<AgentUser>? shape = null,
        int ageDays = 40, int? welcomeAgeDays = null, bool welcome = true)
    {
        int agentId;
        await using (var db = _shared.Db.CreateContext())
        {
            agentId = await SignupAsync(db, ageDays, welcomeAgeDays, welcome, shape);
            if (arrange != null) await arrange(db, agentId);
        }
        await AssertLeftAloneAsync(agentId, reason);
    }

    // The job is run both ways. As it ships (abandoned checkouts covered), the account must be refused for the reason
    // given (null: the job must not look at it at all); to the letter, it must still be there. Nothing of it may be
    // changed either time.
    private async Task AssertLeftAloneAsync(int agentId, string? reason)
    {
        AgentUser before;
        await using (var db = _shared.Db.CreateContext())
            before = await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId);

        var (_, asShipped) = await RunJobAsync(_shared.Db);
        if (reason == null)
            Assert.DoesNotContain(asShipped.Lines, l => l.Text.Contains($"account {agentId} "));
        else
            Assert.Contains(asShipped.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains($"account {agentId} was NOT removed: {reason}"));
        await AssertUntouchedAsync(agentId, before);

        await RunJobAsync(_shared.Db, abandonedCheckoutCounts: false);
        await AssertUntouchedAsync(agentId, before);
    }

    private async Task AssertUntouchedAsync(int agentId, AgentUser before)
    {
        await using var db = _shared.Db.CreateContext();
        var after = await db.AgentUsers.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId);
        Assert.True(after != null, $"account {agentId} was removed");
        Assert.Equal((before.IsActive, before.UserName), (after!.IsActive, after.UserName));
        Assert.False(await db.AdminAuditLogEntries.AsNoTracking().AnyAsync(e => e.Details.Contains($"(id {agentId},")));
    }
}
