using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Utility;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using EBilling = IPRO.Entities.Billing;

namespace IPRO.IntegrationTests;

// 683 batch 12, group A (the owner's decisions of 2026-12-01):
//   PAY-6  (no. 1)  a referred friend who changes plan still earns the referrer's reward, and nothing the
//                   2026-11-24 protection kept out counts (an upgrade's prorated charge, a setup fee);
//   DAT-4  (no. 21) the first three failed AI drafts of a day are given back, then one that may have been billed counts;
//   L01-06 (no. 5)  the nightly digest no longer sends a follow-up's title, and SuperAdmin can switch AI off for one account;
//   D01-02 (no. 6)  deleting an adviser disconnects iPro at Stripe too, and Disconnect says what Stripe answered.
// TODO 689 (no. 24), the sign-ups that never pay, is in TwelfthBatch683ADataTests.
public class TwelfthBatch683ATests
{
    private static readonly DateTime Now = new(2026, 10, 5, 15, 0, 0, DateTimeKind.Utc);

    private const string Recurring = "IPro Gold monthly recurring subscription";
    private const string UpgradeLine = "Upgrade to IPro Gold - one-time prorated difference through November 5, 2026";

    // ================================================================ PAY-6: a friend who changes plan ==

    [Fact]
    public async Task PAY6_an_upgraded_friends_first_full_payment_on_the_new_plan_earns_and_the_prorated_charge_never_does()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var silver = await PackageAsync(db, "IPro Silver");
        var gold = await PackageAsync(db, "IPro Gold");
        var (bob, referral) = await ReferredFriendAsync(db, "Bob", "Moore", "Jane", "Doe");
        var first = await BillingAsync(db, bob.Id, silver.Id, "I-BOB-1", Now.AddHours(-1));
        await InvoiceAsync(db, bob.Id, first.Id, 169.50m, "I-BOB-1, 1SETUP, 2CYCLE", Now.AddMinutes(-50));
        // The checkout that carried the gift: before the fix only this subscription's invoices counted.
        await db.Referrals.Where(r => r.Id == referral.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.GiftBillingId, (int?)first.Id));
        var email = new TestEmailRecorder();
        var payers = new Payers();

        Assert.Equal(1, (await AdvanceAsync(db, email, payers, Now)).Joined);

        // Day 12: an upgrade. A new subscription, the old one cancelled, and a one-time prorated charge.
        var second = await UpgradeAsync(db, bob.Id, first.Id, gold.Id, "I-BOB-2", Now.AddDays(12));
        await InvoiceAsync(db, bob.Id, second.Id, 20.30m, "I-BOB-2, 3TOPUP", Now.AddDays(12), (UpgradeLine, 17.96m));
        var afterUpgrade = await AdvanceAsync(db, email, payers, Now.AddDays(12).AddHours(1));
        Assert.Equal((0, 0), (afterUpgrade.Earned, afterUpgrade.NotEarned));
        Assert.Equal(ReferralStages.Joined, await StageAsync(db, bob.Id));

        // Day 30: the new plan's first full payment is the friend's second regular payment.
        await InvoiceAsync(db, bob.Id, second.Id, 67.80m, "4GOLD1", Now.AddDays(30), (Recurring, 60m));
        var afterPayment = await AdvanceAsync(db, email, payers, Now.AddDays(30).AddHours(1));
        Assert.Equal(1, afterPayment.Earned);
        Assert.Equal(ReferralStages.Earned, await StageAsync(db, bob.Id));
    }

    // The cases the protection of 2026-11-24 (678, C-4) exists for: one month paid must never earn a reward.
    [Fact]
    public async Task PAY6_an_upgrades_prorated_charge_and_the_website_setup_fee_still_never_count_as_the_second_payment()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var silver = await PackageAsync(db, "IPro Silver");
        var gold = await PackageAsync(db, "IPro Gold");
        var email = new TestEmailRecorder();
        var payers = new Payers();

        // Three friends, each a month in with ONE real payment. None has a recorded gift checkout: that was the
        // case the protection did not reach (any two paid invoices counted).
        var (byStructure, _) = await ReferredFriendAsync(db, "Uma", "Byrow", "Ann", "Kerr");
        var (byText, _) = await ReferredFriendAsync(db, "Tess", "Byline", "Ben", "Hale");
        var (setupFee, _) = await ReferredFriendAsync(db, "Wes", "Website", "Cy", "Lund");
        var firstOf = new Dictionary<int, EBilling>();
        foreach (var friend in new[] { byStructure, byText, setupFee })
        {
            firstOf[friend.Id] = await BillingAsync(db, friend.Id, silver.Id, $"I-{friend.FirstName.ToUpperInvariant()}-1", Now.AddHours(-1));
            await InvoiceAsync(db, friend.Id, firstOf[friend.Id].Id, 45.20m, $"1{friend.FirstName.ToUpperInvariant()}", Now.AddMinutes(-50));
        }
        Assert.Equal(3, (await AdvanceAsync(db, email, payers, Now)).Joined);

        // Day 26, late in the first month.
        // (1) An upgrade whose charge carries no words at all: known by what it is, the first invoice of the
        //     subscription the upgrade started.
        var upgraded = await UpgradeAsync(db, byStructure.Id, firstOf[byStructure.Id].Id, gold.Id, "I-UMA-2", Now.AddDays(26));
        await InvoiceAsync(db, byStructure.Id, upgraded.Id, 20.30m, "I-UMA-2, 2UMA", Now.AddDays(26));
        // (2) The same charge with no Upgrade change on record: known by its own line.
        await db.Billings.Where(b => b.Id == firstOf[byText.Id].Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, BillingStatus.Cancelled));
        var textOnly = await BillingAsync(db, byText.Id, gold.Id, "I-TESS-2", Now.AddDays(26));
        await InvoiceAsync(db, byText.Id, textOnly.Id, 20.30m, "I-TESS-2, 2TESS", Now.AddDays(26), (UpgradeLine, 17.96m));
        // (3) The website setup fee paid at a switch to an iPro website, on the subscription they already have.
        await InvoiceAsync(db, setupFee.Id, firstOf[setupFee.Id].Id, 226m, "2WES", Now.AddDays(26), (PayPalBillingService.WebsiteSetupFeeLine, 200m));

        var run = await AdvanceAsync(db, email, payers, Now.AddDays(27));
        Assert.Equal(0, run.Earned);
        foreach (var friend in new[] { byStructure, byText, setupFee })
            Assert.Equal(ReferralStages.Joined, await StageAsync(db, friend.Id));

        // And a real second payment still earns: the upgraded friend's first full month on the new plan.
        await InvoiceAsync(db, byStructure.Id, upgraded.Id, 67.80m, "3UMA", Now.AddDays(30), (Recurring, 60m));
        Assert.Equal(1, (await AdvanceAsync(db, email, payers, Now.AddDays(30).AddHours(1))).Earned);
        Assert.Equal(ReferralStages.Earned, await StageAsync(db, byStructure.Id));
        Assert.Equal(ReferralStages.Joined, await StageAsync(db, byText.Id));
        Assert.Equal(ReferralStages.Joined, await StageAsync(db, setupFee.Id));
    }

    // A re-subscription inside time already paid for starts later: PayPal takes the setup fee at approval, and that one
    // sale settles the whole checkout invoice. The period is a payment only once its own sale is there too.
    [Fact]
    public async Task PAY6_a_later_checkout_invoice_with_a_setup_fee_counts_only_when_both_of_paypals_sales_are_on_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var gold = await PackageAsync(db, "IPro Gold");
        var email = new TestEmailRecorder();
        var payers = new Payers();
        var (feeOnly, feeOnlyReferral) = await ReferredFriendAsync(db, "Finn", "Feeonly", "Dee", "Marsh");
        var (both, bothReferral) = await ReferredFriendAsync(db, "Gia", "Bothsales", "Eli", "Noor");
        var firstOf = new Dictionary<int, EBilling>();
        foreach (var (friend, referral) in new[] { (feeOnly, feeOnlyReferral), (both, bothReferral) })
        {
            firstOf[friend.Id] = await BillingAsync(db, friend.Id, gold.Id, $"I-{friend.FirstName.ToUpperInvariant()}-1", Now.AddHours(-1));
            await InvoiceAsync(db, friend.Id, firstOf[friend.Id].Id, 67.80m, $"1{friend.FirstName.ToUpperInvariant()}", Now.AddMinutes(-50));
            await db.Referrals.Where(r => r.Id == referral.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.GiftBillingId, (int?)firstOf[friend.Id].Id));
        }
        Assert.Equal(2, (await AdvanceAsync(db, email, payers, Now)).Joined);

        // Day 26: each has a second subscription whose checkout invoice is the first period and a setup fee, paid.
        var checkoutLines = new[] { (Recurring, 60m), ("IPro Gold one-time setup fee", 200m) };
        var later = new Dictionary<int, EBilling>();
        foreach (var friend in new[] { feeOnly, both })
        {
            await db.Billings.Where(b => b.Id == firstOf[friend.Id].Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, BillingStatus.Cancelled));
            later[friend.Id] = await BillingAsync(db, friend.Id, gold.Id, $"I-{friend.FirstName.ToUpperInvariant()}-2", Now.AddDays(26));
        }
        await InvoiceAsync(db, feeOnly.Id, later[feeOnly.Id].Id, 293.80m, "I-FINN-2, 7FEE", Now.AddDays(26), checkoutLines);          // the fee's sale alone
        await InvoiceAsync(db, both.Id, later[both.Id].Id, 293.80m, "I-GIA-2, 7FEE, 8CYCLE", Now.AddDays(26), checkoutLines);        // the fee and the period

        var run = await AdvanceAsync(db, email, payers, Now.AddDays(27));
        Assert.Equal(1, run.Earned);
        Assert.Equal(ReferralStages.Joined, await StageAsync(db, feeOnly.Id));
        Assert.Equal(ReferralStages.Earned, await StageAsync(db, both.Id));

        // The period's own invoice, when PayPal takes it, is the payment.
        await InvoiceAsync(db, feeOnly.Id, later[feeOnly.Id].Id, 67.80m, "9CYCLE", Now.AddDays(30), (Recurring, 60m));
        Assert.Equal(1, (await AdvanceAsync(db, email, payers, Now.AddDays(30).AddHours(1))).Earned);
        Assert.Equal(ReferralStages.Earned, await StageAsync(db, feeOnly.Id));
    }

    [Fact]
    public async Task PAY6_a_referral_stays_open_while_the_friend_finishes_a_scheduled_change_and_closes_when_they_leave()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var gold = await PackageAsync(db, "IPro Gold");
        var silver = await PackageAsync(db, "IPro Silver");
        var email = new TestEmailRecorder();
        var payers = new Payers();
        var (finishes, _) = await ReferredFriendAsync(db, "Hal", "Finishes", "Fay", "Ochoa");
        var (neverBack, _) = await ReferredFriendAsync(db, "Ida", "Neverback", "Gus", "Pratt");
        var (leaves, _) = await ReferredFriendAsync(db, "Jon", "Leaves", "Hope", "Quinn");
        var firstOf = new Dictionary<int, EBilling>();
        foreach (var friend in new[] { finishes, neverBack, leaves })
        {
            firstOf[friend.Id] = await BillingAsync(db, friend.Id, gold.Id, $"I-{friend.FirstName.ToUpperInvariant()}-1", Now.AddHours(-1));
            await InvoiceAsync(db, friend.Id, firstOf[friend.Id].Id, 67.80m, $"1{friend.FirstName.ToUpperInvariant()}", Now.AddMinutes(-50));
        }
        Assert.Equal(3, (await AdvanceAsync(db, email, payers, Now)).Joined);

        // Day 5: one friend cancels by their own choice. That still closes the referral, as before.
        await db.Billings.Where(b => b.Id == firstOf[leaves.Id].Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, BillingStatus.Cancelled));
        await ChangeAsync(db, leaves.Id, gold.Id, firstOf[leaves.Id].Id, SubscriptionChangeType.Cancel, Now.AddDays(5));
        Assert.Equal(1, (await AdvanceAsync(db, email, payers, Now.AddDays(5).AddHours(1))).NotEarned);
        Assert.Equal(ReferralStages.NotEarned, await StageAsync(db, leaves.Id));

        // Day 29, six hours before the period ends: the scheduled downgrade is applied. The old subscription is
        // cancelled and the friend has none until they approve the new one at PayPal.
        var applied = Now.AddDays(29).AddHours(18);
        foreach (var friend in new[] { finishes, neverBack })
        {
            await db.Billings.Where(b => b.Id == firstOf[friend.Id].Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, BillingStatus.Cancelled));
            await ChangeAsync(db, friend.Id, silver.Id, firstOf[friend.Id].Id, SubscriptionChangeType.Downgrade, applied);   // ProratedCredit 0: scheduled
        }
        var inTheGap = await AdvanceAsync(db, email, payers, applied.AddHours(1));
        Assert.Equal(0, inTheGap.NotEarned);
        Assert.Equal(ReferralStages.Joined, await StageAsync(db, finishes.Id));
        Assert.Equal(ReferralStages.Joined, await StageAsync(db, neverBack.Id));

        // Day 30: one approves the new plan and pays its first month: the second payment, on the later subscription.
        var second = await BillingAsync(db, finishes.Id, silver.Id, "I-HAL-2", Now.AddDays(30));
        await ChangeAsync(db, finishes.Id, silver.Id, second.Id, SubscriptionChangeType.Subscribe, Now.AddDays(30));
        await InvoiceAsync(db, finishes.Id, second.Id, 45.20m, "I-HAL-2, 2HAL", Now.AddDays(30), ("IPro Silver monthly recurring subscription", 40m));
        Assert.Equal(1, (await AdvanceAsync(db, email, payers, Now.AddDays(30).AddHours(1))).Earned);
        Assert.Equal(ReferralStages.Earned, await StageAsync(db, finishes.Id));
        Assert.Equal(ReferralStages.Joined, await StageAsync(db, neverBack.Id));

        // The other never comes back: after the grace period the referral closes as it always did.
        var afterGrace = await AdvanceAsync(db, email, payers, applied.AddDays(ReferralProgram.PlanChangeGraceDays).AddHours(2));
        Assert.Equal(1, afterGrace.NotEarned);
        var closed = await db.Referrals.AsNoTracking().SingleAsync(r => r.FriendAgentUserId == neverBack.Id);
        Assert.Equal((ReferralStages.NotEarned, "The friend's subscription ended before the reward was earned."), (closed.Stage, closed.ClosedReason));
    }

    [Fact]
    public async Task PAY6_a_friend_who_moves_to_an_annual_plan_earns_thirty_days_after_the_annual_payment_if_still_subscribed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var gold = await PackageAsync(db, "IPro Gold");
        var email = new TestEmailRecorder();
        var payers = new Payers();
        var (stays, _) = await ReferredFriendAsync(db, "Kay", "Stays", "Ira", "Reyes");
        var (goes, _) = await ReferredFriendAsync(db, "Lou", "Goes", "Jo", "Stone");
        var annual = new Dictionary<int, EBilling>();
        foreach (var friend in new[] { stays, goes })
        {
            var monthly = await BillingAsync(db, friend.Id, gold.Id, $"I-{friend.FirstName.ToUpperInvariant()}-1", Now.AddHours(-1));
            await InvoiceAsync(db, friend.Id, monthly.Id, 67.80m, $"1{friend.FirstName.ToUpperInvariant()}", Now.AddMinutes(-50));
            annual[friend.Id] = monthly;
        }
        Assert.Equal(2, (await AdvanceAsync(db, email, payers, Now)).Joined);

        // Day 30: both are on an annual subscription and have paid the year.
        foreach (var friend in new[] { stays, goes })
        {
            await db.Billings.Where(b => b.Id == annual[friend.Id].Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, BillingStatus.Cancelled));
            annual[friend.Id] = await BillingAsync(db, friend.Id, gold.Id, $"I-{friend.FirstName.ToUpperInvariant()}-2", Now.AddDays(30), BillingPeriod.Annually);
            await InvoiceAsync(db, friend.Id, annual[friend.Id].Id, 678m, $"2{friend.FirstName.ToUpperInvariant()}", Now.AddDays(30), ("IPro Gold annual recurring subscription", 600m));
        }
        // The annual payment is not "the second monthly payment": nothing is earned the day it is made.
        Assert.Equal(0, (await AdvanceAsync(db, email, payers, Now.AddDays(31))).Earned);

        // One leaves on day 40; the other is still subscribed.
        await db.Billings.Where(b => b.Id == annual[goes.Id].Id).ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, BillingStatus.Cancelled));
        var day59 = await AdvanceAsync(db, email, payers, Now.AddDays(59));
        Assert.Equal((0, 1), (day59.Earned, day59.NotEarned));
        Assert.Equal(ReferralStages.Joined, await StageAsync(db, stays.Id));

        // Thirty days after the annual payment, still subscribed: earned.
        Assert.Equal(1, (await AdvanceAsync(db, email, payers, Now.AddDays(30 + ReferralProgram.AnnualEarnDays).AddHours(1))).Earned);
        Assert.Equal(ReferralStages.Earned, await StageAsync(db, stays.Id));
        Assert.Equal(ReferralStages.NotEarned, await StageAsync(db, goes.Id));
    }

    // The same-payer block was asked once, of the subscription the friend joined with. A payment on a later
    // subscription now counts, so the payer of that one is asked before anything is earned.
    [Fact]
    public async Task PAY6_the_same_payer_block_is_asked_again_of_the_subscription_the_friend_pays_on_now()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var silver = await PackageAsync(db, "IPro Silver");
        var gold = await PackageAsync(db, "IPro Gold");
        var email = new TestEmailRecorder();
        var (moved, movedReferral) = await ReferredFriendAsync(db, "Max", "Moved", "Jane", "Doe");
        var (honest, honestReferral) = await ReferredFriendAsync(db, "Nia", "Honest", "Ann", "Kerr");
        await BillingAsync(db, movedReferral.AgentUserId, silver.Id, "I-JANE", Now.AddMonths(-3));
        await BillingAsync(db, honestReferral.AgentUserId, silver.Id, "I-ANN", Now.AddMonths(-3));
        var firstOf = new Dictionary<int, EBilling>();
        foreach (var friend in new[] { moved, honest })
        {
            firstOf[friend.Id] = await BillingAsync(db, friend.Id, silver.Id, $"I-{friend.FirstName.ToUpperInvariant()}-1", Now.AddHours(-1));
            await InvoiceAsync(db, friend.Id, firstOf[friend.Id].Id, 45.20m, $"1{friend.FirstName.ToUpperInvariant()}", Now.AddMinutes(-50));
        }
        var atJoining = new Payers { ["I-JANE"] = "PAYER-JANE", ["I-ANN"] = "PAYER-ANN", ["I-MAX-1"] = "PAYER-MAX", ["I-NIA-1"] = "PAYER-NIA" };
        var joined = await AdvanceAsync(db, email, atJoining, Now);
        Assert.Equal((2, 0), (joined.Joined, joined.Blocked));

        // Both upgrade on day 12 and make the new plan's first full payment on day 30.
        foreach (var friend in new[] { moved, honest })
        {
            var name = friend.FirstName.ToUpperInvariant();
            var second = await UpgradeAsync(db, friend.Id, firstOf[friend.Id].Id, gold.Id, $"I-{name}-2", Now.AddDays(12));
            await InvoiceAsync(db, friend.Id, second.Id, 20.30m, $"I-{name}-2, 2{name}", Now.AddDays(12), (UpgradeLine, 17.96m));
            await InvoiceAsync(db, friend.Id, second.Id, 67.80m, $"3{name}", Now.AddDays(30), (Recurring, 60m));
        }

        // PayPal cannot be asked: nothing is earned this hour, and nothing is closed.
        var unreachable = await AdvanceAsync(db, email, new Payers { Unreachable = true }, Now.AddDays(30).AddHours(1));
        Assert.Equal((0, 0), (unreachable.Earned, unreachable.Blocked));
        Assert.Equal(ReferralStages.Joined, await StageAsync(db, moved.Id));
        Assert.Equal(ReferralStages.Joined, await StageAsync(db, honest.Id));

        // The new subscription of one friend is paid from the referrer's own PayPal account.
        var afterTheMove = new Payers { ["I-JANE"] = "PAYER-JANE", ["I-ANN"] = "PAYER-ANN", ["I-MAX-2"] = "payer-jane", ["I-NIA-2"] = "PAYER-NIA" };
        var run = await AdvanceAsync(db, email, afterTheMove, Now.AddDays(30).AddHours(2));
        Assert.Equal((1, 1), (run.Earned, run.Blocked));
        var blocked = await db.Referrals.AsNoTracking().SingleAsync(r => r.FriendAgentUserId == moved.Id);
        Assert.Equal((ReferralStages.Voided, "Blocked: the friend pays iPro from the referrer's own PayPal account.", "automatic"),
            (blocked.Stage, blocked.ClosedReason, blocked.VoidedBy));
        Assert.Equal(ReferralStages.Earned, await StageAsync(db, honest.Id));
    }

    // What the rules above read on an invoice is what the billing code writes there.
    [Fact]
    public void PAY6_the_words_the_referral_rules_read_are_the_words_billing_writes()
    {
        Assert.Contains(ReferralProgram.UpgradeChargeLineMark,
            PayPalBillingService.ChangeInvoiceRecurringLabel(SubscriptionChangeType.Upgrade, "IPro Gold", BillingPeriod.Monthly, new DateTime(2026, 11, 5)));
        Assert.DoesNotContain(ReferralProgram.UpgradeChargeLineMark,
            PayPalBillingService.ChangeInvoiceRecurringLabel(SubscriptionChangeType.Subscribe, "IPro Gold", BillingPeriod.Monthly, new DateTime(2026, 11, 5)));

        var gift = ReferralProgram.Split(50m, 200m, 60m);
        Assert.Contains(ReferralProgram.SetupFeeLineMark, ReferralProgram.SetupLabel("IPro Gold", gift, 200m, "Jane Doe"));
        var promo = new PromotionCode { Code = "HALF", SetupFeeDiscountType = PromoDiscountType.PercentOff, SetupFeeDiscountValue = 50m };
        Assert.Contains(ReferralProgram.SetupFeeLineMark, PromotionInvoiceText.Setup("IPro Gold", promo, 200m, 100m));
        Assert.Contains("$\"{package.PackageName} one-time setup fee\"", TwoStep593.Read(@"src\IPRO.Billing\PayPalBillingService.cs"));
        Assert.DoesNotContain(ReferralProgram.SetupFeeLineMark, PayPalBillingService.WebsiteSetupFeeLine);   // that one has its own rule

        Assert.Equal(25, ReferralProgram.RenewalMinDays);
        Assert.Equal(30, ReferralProgram.AnnualEarnDays);
        Assert.Equal(30, ReferralProgram.PlanChangeGraceDays);
    }

    // ================================================================ DAT-4: failed AI drafts ==

    [Fact]
    public async Task DAT4_the_first_three_failed_drafts_of_a_day_are_given_back_then_one_that_may_have_been_billed_is_counted()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await AgentAsync(db);
        var now = new DateTime(2026, 12, 2, 15, 0, 0, DateTimeKind.Utc);
        var day = await AiDraftAllowance.DayAsync(db, agentId, now);
        Assert.Equal(3, AiDraftAllowance.FreeFailuresPerDay);

        for (var failure = 1; failure <= 3; failure++)
        {
            Assert.True((await AiDraftAllowance.TryTakeAsync(db, agentId, now)).Allowed);
            Assert.False(await AiDraftAllowance.FailedAsync(db, agentId, AiFailure.MayBeBilled, 0, 0, now));
        }
        var afterThree = await db.AiAdviserDailyUsages.AsNoTracking().SingleAsync(u => u.AgentUserId == agentId && u.Date == day);
        Assert.Equal((0, 3), (afterThree.CallCount, afterThree.FailedCount));

        // The fourth: the request reached the AI service and may have been billed, so it uses a draft.
        Assert.True((await AiDraftAllowance.TryTakeAsync(db, agentId, now)).Allowed);
        Assert.True(await AiDraftAllowance.FailedAsync(db, agentId, AiFailure.MayBeBilled, 0, 0, now));
        var afterFour = await db.AiAdviserDailyUsages.AsNoTracking().SingleAsync(u => u.AgentUserId == agentId && u.Date == day);
        Assert.Equal((1, 4), (afterFour.CallCount, afterFour.FailedCount));

        // A request that never ran is given back, however many failures came before it.
        Assert.True((await AiDraftAllowance.TryTakeAsync(db, agentId, now)).Allowed);
        Assert.False(await AiDraftAllowance.FailedAsync(db, agentId, AiFailure.NotRun, 0, 0, now));
        // So is a failure nobody could put a kind to (a stand-in that says nothing).
        Assert.True((await AiDraftAllowance.TryTakeAsync(db, agentId, now)).Allowed);
        Assert.False(await AiDraftAllowance.FailedAsync(db, agentId, AiFailure.None, 0, 0, now));
        var afterSix = await db.AiAdviserDailyUsages.AsNoTracking().SingleAsync(u => u.AgentUserId == agentId && u.Date == day);
        Assert.Equal((1, 6), (afterSix.CallCount, afterSix.FailedCount));

        // The next day starts again.
        Assert.True((await AiDraftAllowance.TryTakeAsync(db, agentId, now.AddDays(1))).Allowed);
        Assert.False(await AiDraftAllowance.FailedAsync(db, agentId, AiFailure.MayBeBilled, 0, 0, now.AddDays(1)));
    }

    [Fact]
    public async Task DAT4_the_worst_an_account_can_cost_in_a_day_is_its_limit_plus_three()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        db.AiBillingSettings.Add(new AiBillingSettings { Id = 1, DraftsPerAccountPerDay = 2 });   // as SuperAdmin's AI Usage page writes it
        await db.SaveChangesAsync();
        Assert.Equal(2, await AiDraftAllowance.LimitAsync(db));
        var agentId = await AgentAsync(db);
        var now = new DateTime(2026, 12, 2, 15, 0, 0, DateTimeKind.Utc);

        // Every request reaches the AI service and none comes back in time.
        var reachedTheService = 0;
        for (var press = 0; press < 20; press++)
        {
            if (!(await AiDraftAllowance.TryTakeAsync(db, agentId, now)).Allowed) break;
            reachedTheService++;
            await AiDraftAllowance.FailedAsync(db, agentId, AiFailure.MayBeBilled, 0, 0, now);
        }
        Assert.Equal(2 + AiDraftAllowance.FreeFailuresPerDay, reachedTheService);
        Assert.False((await AiDraftAllowance.TryTakeAsync(db, agentId, now)).Allowed);
    }

    [Fact]
    public async Task DAT4_what_a_failed_draft_is_known_to_have_used_is_recorded_even_when_the_draft_is_given_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await AgentAsync(db);
        var now = new DateTime(2026, 12, 2, 15, 0, 0, DateTimeKind.Utc);
        var day = await AiDraftAllowance.DayAsync(db, agentId, now);

        Assert.True((await AiDraftAllowance.TryTakeAsync(db, agentId, now)).Allowed);
        Assert.False(await AiDraftAllowance.FailedAsync(db, agentId, AiFailure.MayBeBilled, 900, 300, now));   // an answer that could not be read
        var row = await db.AiAdviserDailyUsages.AsNoTracking().SingleAsync(u => u.AgentUserId == agentId && u.Date == day);
        Assert.Equal((0, 1, 900L, 300L), (row.CallCount, row.FailedCount, row.InputTokens, row.OutputTokens));
        Assert.True(await db.AiUsageDailyLogs.AsNoTracking().AnyAsync(l => l.InputTokens == 900 && l.OutputTokens == 300));
    }

    [Fact]
    public async Task DAT4_the_article_and_social_post_pages_say_when_a_failed_draft_was_counted_and_why()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var articles = await AgentAsync(db);
        var posts = await AgentAsync(db);
        var neverRan = await AgentAsync(db);

        var timedOut = new ScriptedAi { Failure = AiFailure.MayBeBilled };
        for (var press = 1; press <= 4; press++)
        {
            var article = Error(await Articles(db, articles, timedOut).DraftWithAi("Year-end tax tips"));
            var post = Error(await SocialPosts(db, posts, timedOut).DraftWithAi("Year-end tax tips"));
            if (press <= 3)
            {
                Assert.StartsWith("AI drafting isn't available right now", article);
                Assert.StartsWith("AI drafting isn't available right now", post);
            }
            else
            {
                Assert.Equal(AiDraftAllowance.CountedFailureMessage("article"), article);
                Assert.Equal(AiDraftAllowance.CountedFailureMessage("post"), post);
            }
        }
        Assert.Equal(8, timedOut.Calls);
        foreach (var agentId in new[] { articles, posts })
        {
            var counted = await db.AiAdviserDailyUsages.AsNoTracking().Where(u => u.AgentUserId == agentId).ToListAsync();
            Assert.Equal(1, counted.Sum(u => u.CallCount));     // only the fourth used a draft
            Assert.Equal(4, counted.Sum(u => u.FailedCount));
        }

        // A service that never ran the request: never counted, and the old message every time.
        var down = new ScriptedAi { Failure = AiFailure.NotRun };
        for (var press = 1; press <= 5; press++)
            Assert.StartsWith("AI drafting isn't available right now", Error(await Articles(db, neverRan, down).DraftWithAi("Year-end tax tips")));
        Assert.Equal(0, (await db.AiAdviserDailyUsages.AsNoTracking().Where(u => u.AgentUserId == neverRan).ToListAsync()).Sum(u => u.CallCount));

        // A draft that came back is still recorded as before.
        var works = new ScriptedAi { Body = "<p>Drafted body</p>" };
        Assert.True(Succeeded(await Articles(db, neverRan, works).DraftWithAi("Year-end tax tips")));
        Assert.Equal(1, (await db.AiAdviserDailyUsages.AsNoTracking().Where(u => u.AgentUserId == neverRan).ToListAsync()).Sum(u => u.CallCount));

        var message = AiDraftAllowance.CountedFailureMessage("article");
        Assert.Contains("It was counted as one of today's AI drafts", message);
        Assert.Contains("iPro may be charged for it", message);
        Assert.Contains("the first 3 failed drafts in a day are not counted", message);

        // The newsletter page does the same (its controller needs the whole newsletter set-up to build: pinned as text).
        var newsletter = TwoStep593.Read(@"src\IPRO.Web\Controllers\NewsletterController.cs");
        Assert.Contains("if (failedDraft && await IPRO.Business.Services.AiDraftAllowance.FailedAsync(_db, AgentId, result.Failure, result.InputTokens, result.OutputTokens, DateTime.UtcNow, allowance.Day))", newsletter);
        Assert.Contains("IPRO.Business.Services.AiDraftAllowance.CountedFailureMessage(\"newsletter\")", newsletter);
    }

    [Fact]
    public async Task DAT4_a_service_with_no_key_never_ran_the_request_and_a_result_says_nothing_until_told()
    {
        Assert.Equal(AiFailure.None, AiActionReasonResult.Empty.Failure);
        Assert.Equal(AiFailure.None, AiNewsletterDraftResult.Empty.Failure);
        Assert.Equal(AiFailure.None, AiBlogPostDraftResult.Empty.Failure);

        // No key: nothing is sent anywhere, and every kind of request says it never ran.
        var service = new AnthropicAiSuggestionService(Options.Create(new AiSettings()), NullLogger<AnthropicAiSuggestionService>.Instance);
        Assert.Equal(AiFailure.NotRun, (await service.GenerateActionReasonAsync("A client follow-up is 2 days overdue.")).Failure);
        Assert.Equal(AiFailure.NotRun, (await service.DraftSocialPostAsync("topic")).Failure);
        Assert.Equal(AiFailure.NotRun, (await service.DraftNewsletterAsync("topic")).Failure);
        Assert.Equal(AiFailure.NotRun, (await service.DraftBlogPostAsync("topic")).Failure);
    }

    // ================================================================ L01-06: the digest, and "AI off" ==

    [Fact]
    public async Task L0106_the_nightly_digest_sends_how_late_a_follow_up_is_and_never_its_title()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var ruleId = await AiRuleAsync(db);
        var agentId = await AiAdviserAsync(db, ruleId);
        await OverdueFollowUpAsync(db, agentId, "Ivy", "Stone", "Birthday: Ivy Stone", daysOverdue: 5);

        var ai = new ScriptedAi { Reason = "It has waited longest." };
        await new AiDailyDigestJob(db, new PackageEntitlementService(new UnitOfWork(db), db), ai, NullLogger<AiDailyDigestJob>.Instance).RunAsync();
        db.ChangeTracker.Clear();

        var sent = Assert.Single(ai.Situations);
        Assert.Equal("A client follow-up is 5 days overdue.", sent);
        Assert.DoesNotContain("Ivy", sent);
        Assert.DoesNotContain("Stone", sent);
        Assert.DoesNotContain("Birthday", sent);

        // The Dashboard's own line still names the client and the follow-up: it never leaves iPro.
        var insight = await db.AgentDailyInsights.AsNoTracking().SingleAsync(i => i.AgentUserId == agentId);
        Assert.Contains("Call Ivy Stone first", insight.SuggestedActionText);
        Assert.Contains("\"Birthday: Ivy Stone\" is 5 days overdue", insight.SuggestedActionText);
        Assert.Equal("It has waited longest.", insight.SuggestedActionReason);
    }

    [Fact]
    public async Task L0106_an_account_with_ai_switched_off_gets_its_suggestion_with_no_ai_call()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var ruleId = await AiRuleAsync(db);
        var aiOn = await AiAdviserAsync(db, ruleId);
        var aiOff = await AiAdviserAsync(db, ruleId);
        await OverdueFollowUpAsync(db, aiOn, "Ben", "Two", "Call back about the renewal", daysOverdue: 2);
        await OverdueFollowUpAsync(db, aiOff, "Cara", "Three", "Review the policy", daysOverdue: 3);
        await db.Database.ExecuteSqlRawAsync("UPDATE `AgentUsers` SET `AiDisabled` = 1 WHERE `Id` = {0}", aiOff);

        var ai = new ScriptedAi { Reason = "It has waited longest." };
        await new AiDailyDigestJob(db, new PackageEntitlementService(new UnitOfWork(db), db), ai, NullLogger<AiDailyDigestJob>.Instance).RunAsync();
        db.ChangeTracker.Clear();

        // One call, for the account that has AI on.
        Assert.Equal("A client follow-up is 2 days overdue.", Assert.Single(ai.Situations));
        Assert.Equal("It has waited longest.", (await db.AgentDailyInsights.AsNoTracking().SingleAsync(i => i.AgentUserId == aiOn)).SuggestedActionReason);

        // The other still has its suggestion, in the words built here, with no AI sentence.
        var insight = await db.AgentDailyInsights.AsNoTracking().SingleAsync(i => i.AgentUserId == aiOff);
        Assert.Equal(AgentDailyInsightActionTypes.OverdueFollowUp, insight.SuggestedActionType);
        Assert.Contains("\"Review the policy\" is 3 days overdue", insight.SuggestedActionText);
        Assert.Null(insight.SuggestedActionReason);
    }

    [Fact]
    public async Task L0106_draft_with_ai_is_refused_for_an_account_with_ai_off_and_nothing_is_sent()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await AgentAsync(db);
        var other = await AgentAsync(db);
        await db.Database.ExecuteSqlRawAsync("UPDATE `AgentUsers` SET `AiDisabled` = 1 WHERE `Id` = {0}", agentId);
        var now = DateTime.UtcNow;

        Assert.Equal("AI features are switched off for this account. Contact iPro to turn them back on.", AiDraftAllowance.AiOffMessage);
        Assert.True(await AiDraftAllowance.IsAiOffAsync(db, agentId));
        var refused = await AiDraftAllowance.TryTakeAsync(db, agentId, now);
        Assert.Equal((false, 0, true), (refused.Allowed, refused.Limit, refused.AiOff));
        Assert.Equal(AiDraftAllowance.AiOffMessage, AiDraftAllowance.UsedUpMessage(refused.Limit));
        Assert.False(await db.AiAdviserDailyUsages.AsNoTracking().AnyAsync(u => u.AgentUserId == agentId));   // no draft was taken

        // The pages: the adviser reads the sentence, and the AI service is never called.
        var ai = new ScriptedAi { Body = "<p>Drafted body</p>", Reason = "Drafted post" };
        Assert.Equal(AiDraftAllowance.AiOffMessage, Error(await Articles(db, agentId, ai).DraftWithAi("Year-end tax tips")));
        Assert.Equal(AiDraftAllowance.AiOffMessage, Error(await SocialPosts(db, agentId, ai).DraftWithAi("Year-end tax tips")));
        Assert.Equal(0, ai.Calls);

        // Another account is not touched by it, and the limit's own message is unchanged.
        var allowed = await AiDraftAllowance.TryTakeAsync(db, other, now);
        Assert.Equal((true, false), (allowed.Allowed, allowed.AiOff));
        Assert.Contains("today's 40 AI drafts", AiDraftAllowance.UsedUpMessage(40));

        // Switched back on: drafting works again.
        await db.Database.ExecuteSqlRawAsync("UPDATE `AgentUsers` SET `AiDisabled` = 0 WHERE `Id` = {0}", agentId);
        Assert.True(Succeeded(await Articles(db, agentId, ai).DraftWithAi("Year-end tax tips")));
        Assert.Equal(1, ai.Calls);
    }

    [Fact]
    public async Task L0106_superadmin_switches_ai_off_for_one_account_with_an_audit_entry_each_time_it_changes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "ai-off-adviser", "ai-off@example.com");
        var otherId = await Lock583.SeedAgentAsync(testDb, "ai-on-adviser", "ai-on@example.com");
        var adminId = await Lock583.SeedAdminAsync(testDb, "owner-admin");
        var email = new TwoStep593.RecordingEmail();

        await using (var db = testDb.CreateContext())
        {
            var result = Assert.IsType<RedirectToActionResult>(await TwoStep593.Agents(db, adminId, email).SetAiOff(agentId, true));
            Assert.Equal("Details", result.ActionName);
        }
        await using (var db = testDb.CreateContext())
        {
            Assert.True((await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId)).AiDisabled);
            Assert.False((await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == otherId)).AiDisabled);
            var entry = Assert.Single(await db.AdminAuditLogEntries.AsNoTracking().ToListAsync());
            Assert.Equal(("AgentAiOff", "owner-admin", adminId), (entry.Action, entry.AdminUsername, entry.AdminUserId));
            Assert.Contains("ai-off-adviser", entry.Details);
        }

        // Saved again without a change: nothing is written to the audit log.
        await using (var db = testDb.CreateContext())
            Assert.IsType<RedirectToActionResult>(await TwoStep593.Agents(db, adminId, email).SetAiOff(agentId, true));
        await using (var db = testDb.CreateContext())
            Assert.Single(await db.AdminAuditLogEntries.AsNoTracking().ToListAsync());

        // The box unticked posts nothing: off is false.
        await using (var db = testDb.CreateContext())
            Assert.IsType<RedirectToActionResult>(await TwoStep593.Agents(db, adminId, email).SetAiOff(agentId));
        await using (var db = testDb.CreateContext())
        {
            Assert.False((await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId)).AiDisabled);
            var actions = (await db.AdminAuditLogEntries.AsNoTracking().OrderBy(e => e.Id).ToListAsync()).Select(e => e.Action).ToList();
            Assert.Equal(new[] { "AgentAiOff", "AgentAiOn" }, actions);
        }

        await using (var db = testDb.CreateContext())
            Assert.IsType<NotFoundResult>(await TwoStep593.Agents(db, adminId, email).SetAiOff(987654, true));

        // SuperAdmin only, a POST with the anti-forgery token.
        var action = typeof(IPRO.Admin.Controllers.AgentsController).GetMethod(nameof(IPRO.Admin.Controllers.AgentsController.SetAiOff))!;
        Assert.Equal("SuperAdmin", action.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()!.Policy);
        Assert.NotNull(action.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
    }

    // A save of the whole row, from a copy loaded before the switch was set, must not turn AI back on.
    [Fact]
    public async Task L0106_a_whole_row_save_of_an_adviser_loaded_earlier_does_not_undo_the_switch()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int agentId;
        await using (var seed = testDb.CreateContext())
            agentId = await AgentAsync(seed);

        await using var first = testDb.CreateContext();
        var loaded = await first.AgentUsers.SingleAsync(a => a.Id == agentId);
        Assert.False(loaded.AiDisabled);
        await using (var admin = testDb.CreateContext())
            await admin.Database.ExecuteSqlRawAsync("UPDATE `AgentUsers` SET `AiDisabled` = 1 WHERE `Id` = {0}", agentId);

        loaded.FirstName = "Changed";
        first.AgentUsers.Update(loaded);
        await first.SaveChangesAsync();

        await using var check = testDb.CreateContext();
        var row = await check.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId);
        Assert.Equal("Changed", row.FirstName);
        Assert.True(row.AiDisabled);
    }

    [Fact]
    public async Task L0106_the_advisers_page_in_superadmin_has_the_ai_off_box()
    {
        var agent = new AgentUser { Id = 42, UserName = "patlee", FirstName = "Pat", LastName = "Lee", Email = "pat@lee.example.com", IsActive = true, AiDisabled = true };
        var off = await TwoStep593.RenderAdminAsync("~/Views/Agents/Details.cshtml", agent, _ => { });
        Assert.Contains("action=\"/Agents/SetAiOff/42\"", off);
        Assert.Contains("<label class=\"form-check-label small\" for=\"aiOff\">AI off for this account</label>", off);
        Assert.Matches("<input type=\"checkbox\"[^>]*id=\"aiOff\" name=\"off\" value=\"true\" checked", off);
        Assert.Contains("Off for this account. Nothing of theirs is sent to the AI service.", off);

        agent.AiDisabled = false;
        var on = await TwoStep593.RenderAdminAsync("~/Views/Agents/Details.cshtml", agent, _ => { });
        Assert.Matches("<input type=\"checkbox\"[^>]*id=\"aiOff\" name=\"off\" value=\"true\"", on);
        Assert.DoesNotMatch("<input type=\"checkbox\"[^>]*id=\"aiOff\"[^>]*checked", on);
        Assert.Contains("On, as their package allows.", on);
    }

    // ================================================================ D01-02: Stripe ==

    [Fact]
    public async Task D0102_deleting_an_adviser_queues_a_stripe_disconnect_for_an_active_connection_and_the_job_makes_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        await using var db = testDb.CreateContext();
        var connected = await AgentAsync(db);
        var disconnectedBefore = await AgentAsync(db);
        var noStripe = await AgentAsync(db);
        await ConnectionAsync(db, connected, "acct_erased_1", active: true);
        await ConnectionAsync(db, disconnectedBefore, "acct_closed_2", active: false);
        db.ChangeTracker.Clear();

        foreach (var agentId in new[] { connected, disconnectedBefore, noStripe })
        {
            await AgentDataEraser.EraseAsync(db, agentId);
            db.ChangeTracker.Clear();
        }
        Assert.False(await db.AgentPaymentConnections.AsNoTracking().AnyAsync());
        var owed = Assert.Single(await db.StripeDeauthorizations.AsNoTracking().ToListAsync());
        Assert.Equal(("acct_erased_1", 0), (owed.ExternalAccountId, owed.Attempts));
        Assert.Null(owed.LastAttemptAt);

        var stripe = new ScriptedStripe();
        Assert.Equal(1, await StripeJob(db, stripe).RunAsync());
        db.ChangeTracker.Clear();
        Assert.Equal(new[] { "acct_erased_1" }, stripe.Asked);
        Assert.False(await db.StripeDeauthorizations.AsNoTracking().AnyAsync());
    }

    [Fact]
    public async Task D0102_the_disconnect_is_skipped_while_another_adviser_still_uses_the_same_stripe_account()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var stillUsing = await AgentAsync(db);
        var usedToUse = await AgentAsync(db);
        await ConnectionAsync(db, stillUsing, "acct_shared", active: true);
        await ConnectionAsync(db, usedToUse, "acct_once_shared", active: false);
        db.StripeDeauthorizations.AddRange(
            new StripeDeauthorization { ExternalAccountId = "acct_shared" },
            new StripeDeauthorization { ExternalAccountId = "acct_once_shared" },
            new StripeDeauthorization { ExternalAccountId = "acct_alone" },
            new StripeDeauthorization { ExternalAccountId = "acct_gone_already" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stripe = new ScriptedStripe { Answers = { ["acct_gone_already"] = StripeDeauthorizeOutcome.AlreadyDisconnected } };
        Assert.Equal(3, await StripeJob(db, stripe).RunAsync());
        db.ChangeTracker.Clear();

        // The shared account was never asked about, and its request is dropped: the other adviser's payments go on.
        Assert.DoesNotContain("acct_shared", stripe.Asked);
        Assert.Equal(new[] { "acct_alone", "acct_gone_already", "acct_once_shared" }, stripe.Asked.OrderBy(a => a, StringComparer.Ordinal));
        Assert.False(await db.StripeDeauthorizations.AsNoTracking().AnyAsync());
        Assert.True((await db.AgentPaymentConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == stillUsing)).IsActive);
    }

    [Fact]
    public async Task D0102_stripe_is_asked_again_until_it_confirms_and_the_request_is_given_up_after_a_day_of_refusals()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        db.StripeDeauthorizations.AddRange(
            new StripeDeauthorization { ExternalAccountId = "acct_refused" },
            new StripeDeauthorization { ExternalAccountId = "acct_no_answer" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // No keys on the app: nothing is asked, nothing is dropped, nothing is counted.
        var noKeys = new ScriptedStripe { IsConfigured = false };
        Assert.Equal(0, await StripeJob(db, noKeys).RunAsync());
        db.ChangeTracker.Clear();
        Assert.Empty(noKeys.Asked);
        Assert.All(await db.StripeDeauthorizations.AsNoTracking().ToListAsync(), r => Assert.Equal(0, r.Attempts));

        // A refusal and no answer at all: both wait for the next run.
        var failing = new ScriptedStripe { Answers = { ["acct_refused"] = StripeDeauthorizeOutcome.Refused }, Throws = { "acct_no_answer" } };
        Assert.Equal(0, await StripeJob(db, failing).RunAsync());
        db.ChangeTracker.Clear();
        var waiting = await db.StripeDeauthorizations.AsNoTracking().OrderBy(r => r.ExternalAccountId).ToListAsync();
        Assert.Equal(2, waiting.Count);
        Assert.All(waiting, r => { Assert.Equal(1, r.Attempts); Assert.NotNull(r.LastAttemptAt); });

        // The last attempt of the day: the refused one is given up; the other is confirmed at last.
        Assert.Equal(48, StripeDeauthorizationJob.MaxAttempts);
        await db.StripeDeauthorizations.ExecuteUpdateAsync(s => s.SetProperty(r => r.Attempts, StripeDeauthorizationJob.MaxAttempts - 1));
        var lastDay = new ScriptedStripe { Answers = { ["acct_refused"] = StripeDeauthorizeOutcome.Refused } };
        Assert.Equal(1, await StripeJob(db, lastDay).RunAsync());
        db.ChangeTracker.Clear();
        Assert.False(await db.StripeDeauthorizations.AsNoTracking().AnyAsync());
    }

    // "Already disconnected" is read from Stripe's error text. The wording ("... is not connected to stripe account ...")
    // is from memory and NOT verified against Stripe: its reference gives the code (invalid_client) and no description.
    // If Stripe words it differently, the last row here is what changes.
    [Theory]
    [InlineData(true, "{\"stripe_user_id\":\"acct_1\"}", StripeDeauthorizeOutcome.Disconnected)]
    [InlineData(true, "{\"stripe_user_id\":\"acct_other\"}", StripeDeauthorizeOutcome.Refused)]
    [InlineData(true, "{}", StripeDeauthorizeOutcome.Refused)]
    [InlineData(true, "", StripeDeauthorizeOutcome.Refused)]
    [InlineData(true, "not json", StripeDeauthorizeOutcome.Refused)]
    [InlineData(false, "{\"error\":\"invalid_client\",\"error_description\":\"No such application: 'ca_wrong'\"}", StripeDeauthorizeOutcome.Refused)]
    [InlineData(false, "{\"error\":\"invalid_request\",\"error_description\":\"Missing stripe_user_id; the account is not connected\"}", StripeDeauthorizeOutcome.Refused)]
    [InlineData(false, "<html>502</html>", StripeDeauthorizeOutcome.Refused)]
    [InlineData(false, "{\"error\":\"invalid_client\",\"error_description\":\"This application is not connected to stripe account acct_1, or that account does not exist.\"}", StripeDeauthorizeOutcome.AlreadyDisconnected)]
    public void D0102_what_stripes_answer_to_a_disconnect_means(bool successStatus, string body, StripeDeauthorizeOutcome expected) =>
        Assert.Equal(expected, StripeConnectService.ReadDeauthorizeAnswer(successStatus, body, "acct_1"));

    // 709 (2): two advisers on one Stripe account. The first to disconnect closes only their own connection; Stripe is
    // asked when the last one leaves.
    [Fact]
    public async Task T709_an_advisers_own_disconnect_leaves_another_advisers_card_payments_on_the_same_stripe_account()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var first = await AgentAsync(db);
        var second = await AgentAsync(db);
        await ConnectionAsync(db, first, "acct_1", active: true);
        await ConnectionAsync(db, second, "acct_1", active: true);
        db.ChangeTracker.Clear();
        var protection = new EphemeralDataProtectionProvider();
        var stripe = new ScriptedStripe { Answers = { ["acct_1"] = StripeDeauthorizeOutcome.Disconnected } };

        var leaving = Payments(db, stripe, protection, first);
        await leaving.StripeDisconnect();
        db.ChangeTracker.Clear();
        Assert.Empty(stripe.Asked);
        Assert.Contains("Another iPro account still uses the same Stripe account", (string)leaving.TempData["Success"]!);
        Assert.False((await db.AgentPaymentConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == first)).IsActive);
        Assert.True((await db.AgentPaymentConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == second)).IsActive);

        var last = Payments(db, stripe, protection, second);
        await last.StripeDisconnect();
        db.ChangeTracker.Clear();
        Assert.Equal(new[] { "acct_1" }, stripe.Asked);
        Assert.DoesNotContain("Another iPro account", (string)last.TempData["Success"]!);
        Assert.False((await db.AgentPaymentConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == second)).IsActive);
    }

    [Fact]
    public async Task D0102_disconnect_changes_nothing_and_says_so_when_stripe_refuses_or_does_not_answer()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await AgentAsync(db);
        await ConnectionAsync(db, agentId, "acct_1", active: true);
        db.ChangeTracker.Clear();
        var protection = new EphemeralDataProtectionProvider();

        // Stripe refuses.
        var refusing = new ScriptedStripe { Answers = { ["acct_1"] = StripeDeauthorizeOutcome.Refused } };
        var refused = Payments(db, refusing, protection, agentId);
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await refused.StripeDisconnect()).ActionName);
        Assert.Equal(new[] { "acct_1" }, refusing.Asked);
        Assert.Contains("Stripe did not confirm the disconnection, so nothing was changed", (string)refused.TempData["Error"]!);
        Assert.Contains("try again", (string)refused.TempData["Error"]!);
        Assert.Null(refused.TempData["Success"]);
        db.ChangeTracker.Clear();
        var still = await db.AgentPaymentConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId);
        Assert.True(still.IsActive);
        Assert.Null(still.DisconnectedAt);

        // Stripe cannot be reached (a stand-in that only has the old call, and it throws).
        var unreachable = Payments(db, new OldStripe { Throws = true }, protection, agentId);
        Assert.IsType<RedirectToActionResult>(await unreachable.StripeDisconnect());
        Assert.Contains("Stripe did not confirm the disconnection", (string)unreachable.TempData["Error"]!);
        db.ChangeTracker.Clear();
        Assert.True((await db.AgentPaymentConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId)).IsActive);

        // The page still offers Disconnect, so they can try again; when Stripe says iPro is no longer connected
        // (they removed it in their own Stripe dashboard), the record is closed.
        var already = new ScriptedStripe { Answers = { ["acct_1"] = StripeDeauthorizeOutcome.AlreadyDisconnected } };
        var closing = Payments(db, already, protection, agentId);
        Assert.IsType<RedirectToActionResult>(await closing.StripeDisconnect());
        Assert.Contains("Stripe disconnected", (string)closing.TempData["Success"]!);
        db.ChangeTracker.Clear();
        var closed = await db.AgentPaymentConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId);
        Assert.False(closed.IsActive);
        Assert.NotNull(closed.DisconnectedAt);
    }

    [Fact]
    public async Task D0102_a_stand_in_with_only_the_old_call_counts_as_confirmed_when_it_returns()
    {
        IStripeConnectService old = new OldStripe();
        Assert.Equal(StripeDeauthorizeOutcome.Disconnected, await old.TryDeauthorizeAsync("acct_1"));
        Assert.Equal("acct_1", ((OldStripe)old).Deauthorized);
    }

    [Fact]
    public void D0102_and_689_the_two_jobs_are_scheduled()
    {
        var program = TwoStep593.Read(@"src\IPRO.Web\Program.cs");
        Assert.Contains("RecurringJob.AddOrUpdate<StripeDeauthorizationJob>(\"stripe-deauthorizations\", job => job.RunAsync(), \"10,40 * * * *\");", program);
        Assert.Contains("RecurringJob.AddOrUpdate<UnpaidSignupRemovalJob>(\"unpaid-signup-removal\", job => job.RunAsync(), \"45 8 * * *\");", program);
        // The eraser's request and the job's table are made at start-up by both apps (an existing step).
        Assert.Contains("CREATE TABLE IF NOT EXISTS `StripeDeauthorizations`", TwoStep593.Read(@"src\IPRO.DataAccess\StartupSchemaRepair.cs"));
        Assert.Null(typeof(StripeDeauthorization).GetProperty("AgentUserId"));   // it outlives the account it came from
    }

    // ================================================================ helpers ==

    private static int _adviserNumber;

    private static async Task<AgentUser> AdviserAsync(IPRODbContext db, string first, string last, string promotionCode = "")
    {
        // Distinct phones and network addresses, or a test could flag a "possible self-referral" by chance.
        var n = Interlocked.Increment(ref _adviserNumber);
        var agent = new AgentUser
        {
            UserName = $"b12-{Guid.NewGuid():N}"[..20], DomainName = $"b12-{Guid.NewGuid():N}"[..24],
            FirstName = first, LastName = last, CompanyName = $"{last} Group", Email = $"{first.ToLowerInvariant()}-{Guid.NewGuid():N}"[..18] + "@example.test",
            Phone = $"416-777-{n:D4}", PromotionCode = promotionCode, RegistrationIpAddress = $"203.0.{n / 250}.{n % 250 + 1}",
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent;
    }

    private static async Task<int> AgentAsync(IPRODbContext db) => (await AdviserAsync(db, "Test", "Adviser")).Id;

    // A referrer with a code, the program on, and a friend signed up with it (as ReferAFriend532Tests).
    private static async Task<(AgentUser Friend, Referral Referral)> ReferredFriendAsync(IPRODbContext db, string friendFirst, string friendLast, string referrerFirst, string referrerLast)
    {
        await ReferralProgram.SaveSettingsAsync(db, true, 50m, 50m, Now);
        var referrer = await AdviserAsync(db, referrerFirst, referrerLast);
        var code = await ReferralProgram.GetOrCreateCodeAsync(db, referrer.Id, referrer.FirstName, Now);
        var friend = await AdviserAsync(db, friendFirst, friendLast, promotionCode: code.Code);
        var referral = await ReferralProgram.RecordSignupAsync(db, friend, Now.AddHours(-2));
        Assert.NotNull(referral);
        db.ChangeTracker.Clear();
        return (friend, referral!);
    }

    private static async Task<BillingRule> PackageAsync(IPRODbContext db, string name)
    {
        var slug = name.ToUpperInvariant().Replace(' ', '-');
        var package = new BillingRule
        {
            PackageName = name, SetupFee = 200m, MonthlyPrice = 60m, AnnualPrice = 600m,
            PayPalMonthlyPlanId = $"P-{slug}-M", PayPalAnnualPlanId = $"P-{slug}-A", IsActive = true,
        };
        db.Add(package);
        await db.SaveChangesAsync();
        return package;
    }

    private static async Task<EBilling> BillingAsync(IPRODbContext db, int agentId, int packageId, string subscriptionId, DateTime start, BillingPeriod period = BillingPeriod.Monthly)
    {
        var billing = new EBilling { AgentUserId = agentId, BillingRuleId = packageId, PayPalSubscriptionId = subscriptionId, Amount = 60m, Status = BillingStatus.Active, Period = period, StartDate = start, CreatedAt = start };
        db.Add(billing);
        await db.SaveChangesAsync();
        return billing;
    }

    // An upgrade as BeginPaidChangeAsync and its activation leave it: the old subscription cancelled, a new one
    // active, and an Upgrade change that points at the NEW one.
    private static async Task<EBilling> UpgradeAsync(IPRODbContext db, int agentId, int oldBillingId, int newPackageId, string subscriptionId, DateTime at)
    {
        await db.Billings.Where(b => b.Id == oldBillingId).ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, BillingStatus.Cancelled));
        var billing = await BillingAsync(db, agentId, newPackageId, subscriptionId, at);
        await ChangeAsync(db, agentId, newPackageId, billing.Id, SubscriptionChangeType.Upgrade, at);
        return billing;
    }

    private static async Task ChangeAsync(IPRODbContext db, int agentId, int packageId, int billingId, SubscriptionChangeType type, DateTime appliedAt)
    {
        db.Add(new SubscriptionChange
        {
            AgentUserId = agentId, RequestedBillingRuleId = packageId, BillingId = billingId, ChangeType = type,
            Status = SubscriptionChangeStatus.Applied, EffectiveDate = appliedAt, AppliedAt = appliedAt, CreatedAt = appliedAt
        });
        await db.SaveChangesAsync();
    }

    // A paid invoice, with its lines when the test is about what the invoice says.
    private static async Task InvoiceAsync(IPRODbContext db, int agentId, int billingId, decimal total, string transactions, DateTime issuedAt, params (string Description, decimal Amount)[] lines)
    {
        var net = Math.Round(total / 1.13m, 2);
        var invoice = new Invoice
        {
            BillingId = billingId, AgentUserId = agentId, InvoiceNumber = $"T-{Guid.NewGuid():N}"[..20], SubTotal = net,
            TaxAmount = total - net, TaxRate = 0.13m, TaxRegion = "ON HST", Total = total, PayPalTransactionId = transactions,
            IssuedAt = issuedAt, IsPaid = true,
        };
        var order = 10;
        foreach (var (description, amount) in lines)
        {
            invoice.LineItems.Add(new InvoiceLineItem { Description = description, Amount = amount, SortOrder = order });
            order += 10;
        }
        db.Add(invoice);
        await db.SaveChangesAsync();
    }

    private static Task<ReferralProgram.AdvanceReport> AdvanceAsync(IPRODbContext db, TestEmailRecorder email, Payers payers, DateTime now)
    {
        db.ChangeTracker.Clear();
        return ReferralProgram.AdvanceAsync(db, email, new ConfigurationBuilder().Build(), NullLogger.Instance, payers, now);
    }

    private static async Task<string> StageAsync(IPRODbContext db, int friendId) =>
        (await db.Referrals.AsNoTracking().SingleAsync(r => r.FriendAgentUserId == friendId)).Stage;

    private static async Task<int> AiRuleAsync(IPRODbContext db)
    {
        var rule = new BillingRule { PackageName = $"AI-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m, AnnualPrice = 600m };
        db.Add(rule);
        await db.SaveChangesAsync();
        db.Add(new PackageFeature { BillingRuleId = rule.Id, FeatureCode = PackageFeatureCodes.AiDailyAssistant, FeatureName = "AI", IsIncluded = true });
        await db.SaveChangesAsync();
        return rule.Id;
    }

    // An active adviser whose package has the AI daily assistant (as PollsStorageNightJobs668Tests.AddAgentAsync).
    private static async Task<int> AiAdviserAsync(IPRODbContext db, int ruleId)
    {
        var agent = new AgentUser
        {
            UserName = $"ai-{Guid.NewGuid():N}"[..20], Email = $"ai-{Guid.NewGuid():N}"[..12] + "@example.test",
            FirstName = "Test", LastName = "Digest", DomainName = $"ai-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario", PackageId = ruleId
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.Add(new EBilling
        {
            AgentUserId = agent.Id, BillingRuleId = ruleId, Amount = 40m, Status = BillingStatus.Active, Period = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow.AddDays(-10), NextBillingDate = DateTime.UtcNow.AddDays(20)
        });
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task OverdueFollowUpAsync(IPRODbContext db, int agentId, string first, string last, string title, int daysOverdue)
    {
        var client = new Client { AgentUserId = agentId, FirstName = first, LastName = last, Email = $"{Guid.NewGuid():N}"[..12] + "@example.test", CreatedAt = DateTime.UtcNow.AddDays(-40) };
        db.Add(client);
        await db.SaveChangesAsync();
        db.Add(new ClientFollowUp { ClientId = client.Id, Title = title, DueAt = DateTime.UtcNow.Date.AddDays(-daysOverdue) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task ConnectionAsync(IPRODbContext db, int agentId, string accountId, bool active)
    {
        db.AgentPaymentConnections.Add(new AgentPaymentConnection
        {
            AgentUserId = agentId, Provider = PaymentProviders.Stripe, ExternalAccountId = accountId, DisplayName = "Maple Ridge Planning",
            IsActive = active, DisconnectedAt = active ? null : DateTime.UtcNow.AddDays(-3)
        });
        await db.SaveChangesAsync();
    }

    private static StripeDeauthorizationJob StripeJob(IPRODbContext db, IStripeConnectService stripe) =>
        new(db, stripe, NullLogger<StripeDeauthorizationJob>.Instance);

    private static IPRO.Web.Controllers.ArticlesController Articles(IPRODbContext db, int agentId, IAiSuggestionService ai) =>
        Wire(new IPRO.Web.Controllers.ArticlesController(db, new GrantAll(), new NullBlob(), ai), agentId);

    private static IPRO.Web.Controllers.SocialPostsController SocialPosts(IPRODbContext db, int agentId, IAiSuggestionService ai) =>
        Wire(new IPRO.Web.Controllers.SocialPostsController(db, ai, new GrantAll()), agentId);

    // As StripeConnect527Tests.NewController.
    private static IPRO.Web.Controllers.PaymentsController Payments(IPRODbContext db, IStripeConnectService stripe, IDataProtectionProvider protection, int agentId)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:BaseUrl"] = "https://app.example.test",
                ["App:TemporarySiteRootDomain"] = "247advisers.test"
            })
            .Build();
        var controller = Wire(new IPRO.Web.Controllers.PaymentsController(db, stripe, new GrantAll(), configuration, protection, new TestEmailRecorder(),
            NullLogger<IPRO.Web.Controllers.PaymentsController>.Instance), agentId);
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("app.example.test");
        controller.HttpContext.Request.Path = "/portal/Payments";
        return controller;
    }

    private static T Wire<T>(T controller, int agentId) where T : Controller
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(context, new NoTempData());
        return controller;
    }

    // The "error" of the JSON a Draft with AI page answers with (read from the object: the serializer escapes apostrophes).
    private static string Error(IActionResult result)
    {
        Assert.False(Succeeded(result));
        var value = Assert.IsType<JsonResult>(result).Value!;
        return (string)value.GetType().GetProperty("error")!.GetValue(value)!;
    }

    private static bool Succeeded(IActionResult result)
    {
        var value = Assert.IsType<JsonResult>(result).Value!;
        return (bool)value.GetType().GetProperty("success")!.GetValue(value)!;
    }

    private sealed class Payers : Dictionary<string, string>, IReferralPayerLookup
    {
        public bool Unreachable { get; init; }
        public Task<(bool Reached, string PayerId)> PayerAsync(string subscriptionId) =>
            Task.FromResult(Unreachable ? (false, string.Empty) : (true, TryGetValue(subscriptionId, out var payer) ? payer : string.Empty));
    }

    // An AI service that answers what the test says: a draft (Body, Reason), or nothing with a kind of failure.
    private sealed class ScriptedAi : IAiSuggestionService
    {
        public AiFailure Failure { get; init; } = AiFailure.None;
        public string? Body { get; init; }
        public string? Reason { get; init; }
        public int Calls { get; private set; }
        public List<string> Situations { get; } = new();

        public Task<AiActionReasonResult> GenerateActionReasonAsync(string situation, CancellationToken cancellationToken = default)
        {
            Situations.Add(situation);
            return Task.FromResult(Reason == null ? AiActionReasonResult.Empty with { Failure = Failure } : new AiActionReasonResult(Reason, 10, 5));
        }
        public Task<AiActionReasonResult> DraftSocialPostAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Reason == null ? AiActionReasonResult.Empty with { Failure = Failure } : new AiActionReasonResult(Reason, 300, 90));
        }
        public Task<AiNewsletterDraftResult> DraftNewsletterAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Body == null ? AiNewsletterDraftResult.Empty with { Failure = Failure } : new AiNewsletterDraftResult("Subject", Body, 300, 900));
        }
        public Task<AiBlogPostDraftResult> DraftBlogPostAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Body == null ? AiBlogPostDraftResult.Empty with { Failure = Failure } : new AiBlogPostDraftResult("Drafted title", "Drafted summary", Body, 300, 900));
        }
    }

    // Stripe as the new call sees it: an answer per account (Disconnected unless told), or no answer at all.
    private sealed class ScriptedStripe : IStripeConnectService
    {
        public bool IsConfigured { get; init; } = true;
        public Dictionary<string, StripeDeauthorizeOutcome> Answers { get; } = new();
        public HashSet<string> Throws { get; } = new();
        public List<string> Asked { get; } = new();
        public string BuildAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<StripeConnectedAccount> ExchangeCodeAsync(string code) => throw new NotSupportedException();
        public Task DeauthorizeAsync(string accountId) => TryDeauthorizeAsync(accountId);
        public Task<StripeDeauthorizeOutcome> TryDeauthorizeAsync(string accountId)
        {
            Asked.Add(accountId);
            if (Throws.Contains(accountId)) throw new HttpRequestException("no route to Stripe");
            return Task.FromResult(Answers.TryGetValue(accountId, out var answer) ? answer : StripeDeauthorizeOutcome.Disconnected);
        }
    }

    // A stand-in from before TryDeauthorizeAsync existed: it has only the old call (the interface's default answers for it).
    private sealed class OldStripe : IStripeConnectService
    {
        public bool Throws { get; init; }
        public string? Deauthorized { get; private set; }
        public bool IsConfigured => true;
        public string BuildAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<StripeConnectedAccount> ExchangeCodeAsync(string code) => throw new NotSupportedException();
        public Task DeauthorizeAsync(string accountId)
        {
            if (Throws) throw new HttpRequestException("no route to Stripe");
            Deauthorized = accountId;
            return Task.CompletedTask;
        }
    }

    private sealed class GrantAll : IPackageEntitlementService
    {
        public Task<PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new PackageFeatureAccess { FeatureCode = featureCode, IsIncluded = true });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(true);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.Distinct().ToDictionary(a => a, _ => true));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    private sealed class NullBlob : IBlobStorageService
    {
        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) => Task.FromResult($"https://blob.example.test/{containerName}/{fileName}");
        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(true);
        public Task<Stream?> DownloadAsync(string blobUrl) => Task.FromResult<Stream?>(null);
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://blob.example.test/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    private sealed class NoTempData : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
