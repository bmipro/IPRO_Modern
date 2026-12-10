using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using EBilling = IPRO.Entities.Billing;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 13, group F: iPro's own PayPal billing.
//
// B01-06. PayPal's sale notice could be the first news of a checkout. It turned the Pending checkout Active on its
// own: the pending change was never applied (no promotion redemption, the replaced subscription not cancelled, no
// "Subscription started"), nothing repaired it, and the buyer coming back was told "We could not find a pending
// invoice". Every door now ends in the same activation, the change is applied by one of them, and the return says
// "approved" when the subscription is already Active.
//
// B01-04. (a) Any sale used to mark the oldest unpaid invoice paid, whatever its size. A sale below an invoice's
// total now settles it only when the invoice is a failed-payment marker or was written for that charge. (b) A
// re-subscription inside time already paid for, with a setup fee, was invoiced fee + first period at checkout; the
// fee's sale settled all of it and the period's sale, on the start date, made a second invoice for the same period.
//
// Each "door" below runs on a context of its own, as a request does.
public class ThirteenthBatch683FTests
{
    private const string ReturnUrl = "https://app.example.test/Billing/PayPalReturn";
    private const string CancelUrl = "https://app.example.test/Billing/Cancel";
    private const string OwnerMailbox = "owner@example.test";

    // =========================================================================================== B01-06 ==

    // A new subscription with a promotion code, a setup fee and a first period: S = the setup fee's sale, P = the
    // first period's sale, A = PayPal's ACTIVATED notice, R = the buyer's return. Whatever the order, the end is
    // the same and everything that happens once happens once.
    [Theory]
    [InlineData("S,A,R,P")]
    [InlineData("A,S,R,P")]
    [InlineData("R,S,A,P")]
    [InlineData("R,A,S,P")]
    [InlineData("S,R,A,P")]
    [InlineData("A,R,S,P")]
    [InlineData("S,P,A,R")]
    [InlineData("P,S,R,A")]
    public async Task B0106_a_new_subscription_ends_the_same_whichever_order_the_sale_the_notice_and_the_return_arrive_in(string order)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId, promoId) = await SeedSignUpWithCodeAsync(testDb);
        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);
        var charges = await ChargesAsync(testDb, checkout.InvoiceId);
        Assert.True(charges.Fee > 0m && charges.Period > 0m && charges.Fee != charges.Period);

        foreach (var step in order.Split(','))
        {
            switch (step)
            {
                case "S":
                    Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-FEE", charges.Fee)));
                    break;
                case "P":
                    Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-PERIOD", charges.Period)));
                    break;
                case "A":
                    Assert.True(await On(testDb, w, s => ActivatedAsync(s, checkout.SubscriptionId)));
                    break;
                case "R":
                    var back = await On(testDb, w, s => s.CapturePaymentAsync(agentId, checkout.SubscriptionId));
                    Assert.True(back.Success, $"the return after '{order}' up to here: {back.Message}");
                    break;
                default:
                    throw new InvalidOperationException(step);
            }
        }

        await using var db = testDb.CreateContext();
        Assert.Equal(BillingStatus.Active, (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == checkout.BillingId)).Status);
        Assert.Equal(packageId, (await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId)).PackageId);
        var change = await db.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId);
        Assert.Equal(SubscriptionChangeStatus.Applied, change.Status);
        Assert.NotNull(change.AppliedAt);
        // The promotion: one redemption row, the uncapped code counted once.
        Assert.Equal(1, await db.PromotionCodeRedemptions.AsNoTracking().CountAsync(r => r.PromotionCodeId == promoId && r.AgentUserId == agentId));
        Assert.Equal(1, (await db.PromotionCodes.AsNoTracking().SingleAsync(p => p.Id == promoId)).RedemptionCount);
        // One invoice, paid, with both sales on it.
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);
        Assert.True(invoice.IsPaid);
        Assert.Equal(charges.Total, invoice.Total);
        Assert.Contains(checkout.SubscriptionId, invoice.PayPalTransactionId);
        Assert.Contains("SALE-FEE", invoice.PayPalTransactionId);
        Assert.Contains("SALE-PERIOD", invoice.PayPalTransactionId);
        // "Subscription started" to iPro once, the receipt to the adviser once.
        Assert.Equal(1, w.Email.StartedNotices);
        Assert.Equal(1, w.Email.Receipts);
        Assert.Empty(w.PayPal.Cancelled);
    }

    // An upgrade: the plan it replaces is cancelled at PayPal once and marked cancelled here, whichever door is first.
    [Theory]
    [InlineData("S,A,R")]
    [InlineData("S,R,A")]
    [InlineData("A,S,R")]
    [InlineData("A,R,S")]
    [InlineData("R,S,A")]
    [InlineData("R,A,S")]
    public async Task B0106_an_upgrade_cancels_the_plan_it_replaces_once_whichever_door_is_first(string order)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, goldId, oldBillingId) = await SeedUpgradeAsync(testDb);
        var checkout = await CheckoutAsync(testDb, w, agentId, goldId);
        var charges = await ChargesAsync(testDb, checkout.InvoiceId);
        Assert.True(charges.Total > 0m);

        foreach (var step in order.Split(','))
        {
            switch (step)
            {
                case "S":
                    Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-UPGRADE", charges.Total)));
                    break;
                case "A":
                    Assert.True(await On(testDb, w, s => ActivatedAsync(s, checkout.SubscriptionId)));
                    break;
                case "R":
                    var back = await On(testDb, w, s => s.CapturePaymentAsync(agentId, checkout.SubscriptionId));
                    Assert.True(back.Success, $"the return after '{order}' up to here: {back.Message}");
                    break;
                default:
                    throw new InvalidOperationException(step);
            }
        }

        await using var db = testDb.CreateContext();
        Assert.Equal(BillingStatus.Active, (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == checkout.BillingId)).Status);
        Assert.Equal(BillingStatus.Cancelled, (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == oldBillingId)).Status);
        Assert.Equal(new[] { "I-OLD-PLAN" }, w.PayPal.Cancelled.ToArray());
        var change = await db.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId);
        Assert.Equal(SubscriptionChangeType.Upgrade, change.ChangeType);
        Assert.Equal(SubscriptionChangeStatus.Applied, change.Status);
        Assert.Equal(goldId, (await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId)).PackageId);
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);
        Assert.True(invoice.IsPaid);
        Assert.Contains("SALE-UPGRADE", invoice.PayPalTransactionId);
        Assert.Equal(1, w.Email.Receipts);
        Assert.Equal(0, w.Email.StartedNotices);   // an upgrade is not a subscription starting
    }

    // The return from PayPal when PayPal's notices finished the checkout first: good news, and nothing written.
    [Fact]
    public async Task B0106_the_return_says_approved_when_the_subscription_is_already_active_and_changes_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId, _) = await SeedSignUpWithCodeAsync(testDb);
        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);
        var charges = await ChargesAsync(testDb, checkout.InvoiceId);
        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-FEE", charges.Fee)));

        EBilling before;
        await using (var db = testDb.CreateContext())
        {
            before = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == checkout.BillingId);
            Assert.Equal(BillingStatus.Active, before.Status);
        }

        for (var visit = 1; visit <= 2; visit++)   // the return address opened, and opened again
        {
            var back = await On(testDb, w, s => s.CapturePaymentAsync(agentId, checkout.SubscriptionId));
            Assert.True(back.Success, back.Message);
            Assert.Equal("PayPal subscription approved.", back.Message);
        }

        await using (var db = testDb.CreateContext())
        {
            var after = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == checkout.BillingId);
            Assert.Equal(before.StartDate, after.StartDate);
            Assert.Equal(before.NextBillingDate, after.NextBillingDate);
            Assert.Equal(1, await db.PromotionCodeRedemptions.AsNoTracking().CountAsync(r => r.AgentUserId == agentId));
        }
        Assert.Equal(1, w.Email.StartedNotices);

        // Somebody else's subscription id is not theirs to be told about, and an ended one is not good news.
        int strangerId;
        await using (var db = testDb.CreateContext())
        {
            strangerId = (await AdviserAsync(db, "ON")).Id;
        }
        var stranger = await On(testDb, w, s => s.CapturePaymentAsync(strangerId, checkout.SubscriptionId));
        Assert.False(stranger.Success);
        await using (var db = testDb.CreateContext())
        {
            await db.Billings.Where(b => b.Id == checkout.BillingId).ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, BillingStatus.Cancelled));
        }
        var ended = await On(testDb, w, s => s.CapturePaymentAsync(agentId, checkout.SubscriptionId));
        Assert.False(ended.Success);
    }

    // The guard: a sale on a Pending checkout OLDER than a plan that is already Active is recorded, and the
    // checkout is not activated (activating it would cancel the newer plan at PayPal).
    [Fact]
    public async Task B0106_a_sale_on_a_checkout_older_than_an_active_plan_is_recorded_and_nothing_is_activated()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId, promoId) = await SeedSignUpWithCodeAsync(testDb);
        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);
        var charges = await ChargesAsync(testDb, checkout.InvoiceId);
        int newerId;
        await using (var db = testDb.CreateContext())
        {
            newerId = await AddBillingAsync(db, agentId, packageId, "I-NEWER-PLAN", BillingStatus.Active, 60m, DateTime.UtcNow.AddDays(20));
        }
        Assert.True(newerId > checkout.BillingId);

        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-FEE", charges.Fee)));

        await using var check = testDb.CreateContext();
        Assert.Equal(BillingStatus.Pending, (await check.Billings.AsNoTracking().SingleAsync(b => b.Id == checkout.BillingId)).Status);
        Assert.Equal(BillingStatus.Active, (await check.Billings.AsNoTracking().SingleAsync(b => b.Id == newerId)).Status);
        Assert.Empty(w.PayPal.Cancelled);
        // Two rows on the checkout's billing, no more: its own Subscribe change, still Pending, and the refund-queue row (below).
        Assert.Equal(2, await check.SubscriptionChanges.AsNoTracking().CountAsync(c => c.AgentUserId == agentId));
        Assert.Equal(SubscriptionChangeStatus.Pending, (await check.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.BillingId == checkout.BillingId && c.ChangeType == SubscriptionChangeType.Subscribe)).Status);
        Assert.Equal(0, await check.PromotionCodeRedemptions.AsNoTracking().CountAsync(r => r.PromotionCodeId == promoId));
        Assert.Equal(0, w.Email.StartedNotices);
        // The money is on the ledger all the same.
        var invoice = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);
        Assert.True(invoice.IsPaid);
        Assert.Contains("SALE-FEE", invoice.PayPalTransactionId);
        Assert.Equal(1, w.Email.Receipts);

        // Review L2: money with nothing behind it is in SuperAdmin's refund queue, as a sale on an ended
        // subscription is, and not only in an error line.
        var queued = await check.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId && c.ChangeType == SubscriptionChangeType.Cancel);
        Assert.Equal(checkout.BillingId, queued.BillingId);
        Assert.Equal(RefundStatus.Pending, queued.RefundStatus);
        Assert.Equal(invoice.Total, queued.RefundGrossAmount);
        Assert.Equal("SALE-FEE", queued.RefundPayPalTransactionId);
        Assert.Null(queued.AppliedAt);                                   // a money marker, not something the adviser did
        Assert.Contains(CreditNotes.CapturedAfterEndMarker, queued.RefundResolutionNote);

        // The same notice delivered again, and the period's sale recorded on the same invoice: still one row.
        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-FEE", charges.Fee)));
        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-PERIOD", charges.Period)));
        await using var again = testDb.CreateContext();
        Assert.Equal(1, await again.SubscriptionChanges.AsNoTracking().CountAsync(c => c.AgentUserId == agentId && c.ChangeType == SubscriptionChangeType.Cancel));
        Assert.Equal(BillingStatus.Pending, (await again.Billings.AsNoTracking().SingleAsync(b => b.Id == checkout.BillingId)).Status);
        Assert.Equal(1, await again.Invoices.AsNoTracking().CountAsync(i => i.BillingId == checkout.BillingId));
    }

    // Review L3. Another request cancels the checkout (a new checkout, Cancel Checkout, the stale sweep) in the
    // instant a door is activating it: held here by hand, as that request's uncommitted save of the change and
    // the billing. The door waits, finds the change cancelled, and writes nothing as activated. Before, it wrote
    // Active over the cancelled billing. A sale is still real money: recorded, and queued for refund.
    [Theory]
    [InlineData("sale")]
    [InlineData("notice")]
    [InlineData("return")]
    public async Task B0106_a_checkout_cancelled_by_another_request_at_the_same_moment_is_not_activated(string door)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId, promoId) = await SeedSignUpWithCodeAsync(testDb);
        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);
        var charges = await ChargesAsync(testDb, checkout.InvoiceId);
        int changeId;
        await using (var db = testDb.CreateContext())
        {
            changeId = await db.SubscriptionChanges.AsNoTracking().Where(c => c.BillingId == checkout.BillingId).Select(c => c.Id).SingleAsync();
        }

        await using var holder = testDb.CreateContext();
        Task<bool> arriving;
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            // What CancelPendingChangesAsync saves, in one save: the change and its billing, both cancelled.
            Assert.Equal(1, await holder.Database.ExecuteSqlRawAsync(
                "UPDATE `SubscriptionChanges` SET `Status` = {1}, `CancelledAt` = UTC_TIMESTAMP() WHERE `Id` = {0}", changeId, (int)SubscriptionChangeStatus.Cancelled));
            Assert.Equal(1, await holder.Database.ExecuteSqlRawAsync(
                "UPDATE `Billings` SET `Status` = {1}, `CancelledAt` = UTC_TIMESTAMP() WHERE `Id` = {0}", checkout.BillingId, (int)BillingStatus.Cancelled));
            arriving = door switch
            {
                "sale" => Task.Run(() => On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-FEE", charges.Fee))),
                "notice" => Task.Run(() => On(testDb, w, s => ActivatedAsync(s, checkout.SubscriptionId))),
                "return" => Task.Run(async () => (await On(testDb, w, s => s.CapturePaymentAsync(agentId, checkout.SubscriptionId))).Success),
                _ => throw new InvalidOperationException(door)
            };
            await Task.Delay(1500);
            await held.CommitAsync();
        }
        var answer = await arriving;
        // The notices are acknowledged (there is nothing for PayPal to send again); the buyer is not told "approved".
        Assert.Equal(door != "return", answer);

        await using var check = testDb.CreateContext();
        Assert.Equal(BillingStatus.Cancelled, (await check.Billings.AsNoTracking().SingleAsync(b => b.Id == checkout.BillingId)).Status);   // before: Active
        Assert.Equal(SubscriptionChangeStatus.Cancelled, (await check.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.Id == changeId)).Status);
        Assert.NotEqual(packageId, (await check.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId)).PackageId);
        Assert.Equal(0, await check.PromotionCodeRedemptions.AsNoTracking().CountAsync(r => r.PromotionCodeId == promoId));
        Assert.Equal(0, (await check.PromotionCodes.AsNoTracking().SingleAsync(p => p.Id == promoId)).RedemptionCount);
        Assert.Equal(0, w.Email.StartedNotices);
        Assert.Empty(w.PayPal.Cancelled);

        var invoice = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);
        var refunds = await check.SubscriptionChanges.AsNoTracking().Where(c => c.AgentUserId == agentId && c.ChangeType == SubscriptionChangeType.Cancel).ToListAsync();
        if (door == "sale")
        {
            // The payment is on the ledger and in the refund queue, once, as for any sale on a cancelled checkout.
            Assert.True(invoice.IsPaid);
            Assert.Contains("SALE-FEE", invoice.PayPalTransactionId);
            var queued = Assert.Single(refunds);
            Assert.Equal(RefundStatus.Pending, queued.RefundStatus);
            Assert.Equal("SALE-FEE", queued.RefundPayPalTransactionId);
            Assert.Equal(1, w.Email.Receipts);
        }
        else
        {
            Assert.False(invoice.IsPaid);
            Assert.Empty(refunds);
            Assert.Equal(0, w.Email.Receipts);
        }
    }

    // A checkout whose own invoice is $0 (nothing due at approval) and whose first news is a sale: the sale gets
    // an invoice of its own, the $0 invoice is closed as the ACTIVATED notice would have closed it, and the change
    // is applied.
    [Fact]
    public async Task B0106_a_sale_that_is_first_on_a_checkout_with_a_zero_invoice_activates_it_and_closes_that_invoice()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        int agentId, billingId, zeroInvoiceId;
        await using (var db = testDb.CreateContext())
        {
            await SeedTaxAsync(db, "ON", 0.13m, "HST");
            var package = await PackageAsync(db, "IPro Gold", setupFee: 0m, monthly: 60m);
            agentId = (await AdviserAsync(db, "ON")).Id;
            billingId = await AddBillingAsync(db, agentId, package.Id, "I-ZERO-DUE", BillingStatus.Pending, 60m, DateTime.UtcNow.AddMonths(1));
            db.Add(new SubscriptionChange
            {
                AgentUserId = agentId, BillingId = billingId, RequestedBillingRuleId = package.Id,
                ChangeType = SubscriptionChangeType.Upgrade, Status = SubscriptionChangeStatus.Pending,
                Period = BillingPeriod.Monthly, EffectiveDate = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            zeroInvoiceId = await AddInvoiceAsync(db, billingId, agentId, 0m, "I-ZERO-DUE", DateTime.UtcNow.AddMinutes(-5), paid: false,
                ("IPro Gold subscription adjustment", 0m));
        }

        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync("I-ZERO-DUE", "SALE-FIRST", 67.80m)));

        await using var check = testDb.CreateContext();
        Assert.Equal(BillingStatus.Active, (await check.Billings.AsNoTracking().SingleAsync(b => b.Id == billingId)).Status);
        Assert.Equal(SubscriptionChangeStatus.Applied, (await check.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.BillingId == billingId)).Status);
        var invoices = await check.Invoices.AsNoTracking().Where(i => i.BillingId == billingId).ToListAsync();
        Assert.Equal(2, invoices.Count);
        Assert.All(invoices, i => Assert.True(i.IsPaid));
        var sale = Assert.Single(invoices, i => i.Id != zeroInvoiceId);
        Assert.Equal(67.80m, sale.Total);
        Assert.Contains("SALE-FIRST", sale.PayPalTransactionId);
        Assert.DoesNotContain("SALE-FIRST", invoices.Single(i => i.Id == zeroInvoiceId).PayPalTransactionId);
    }

    // The claim itself. Another door has taken the change and not yet committed (held here by hand): the sale's
    // door waits on that row, finds the change taken, and applies nothing of its own: no redemption, no notice.
    // Without the conditional write it wrote the change again, with a second redemption and a second notice.
    [Fact]
    public async Task B0106_a_door_that_finds_the_change_taken_by_another_door_applies_nothing_itself()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId, promoId) = await SeedSignUpWithCodeAsync(testDb);
        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);
        var charges = await ChargesAsync(testDb, checkout.InvoiceId);
        int changeId;
        await using (var db = testDb.CreateContext())
        {
            changeId = await db.SubscriptionChanges.AsNoTracking().Where(c => c.BillingId == checkout.BillingId).Select(c => c.Id).SingleAsync();
        }

        await using var holder = testDb.CreateContext();
        Task<bool> sale;
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            // What the winning door's conditional write does, left uncommitted for a moment.
            Assert.Equal(1, await holder.Database.ExecuteSqlRawAsync(
                "UPDATE `SubscriptionChanges` SET `Status` = 1, `AppliedAt` = UTC_TIMESTAMP() WHERE `Id` = {0} AND `Status` = 0", changeId));
            sale = Task.Run(() => On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-FEE", charges.Fee)));
            await Task.Delay(1500);
            await held.CommitAsync();
        }
        Assert.True(await sale);

        await using var check = testDb.CreateContext();
        Assert.Equal(SubscriptionChangeStatus.Applied, (await check.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.Id == changeId)).Status);
        // The door that held the row here wrote no redemption and sent no notice; the sale's door must not have either.
        Assert.Equal(0, await check.PromotionCodeRedemptions.AsNoTracking().CountAsync(r => r.PromotionCodeId == promoId));
        Assert.Equal(0, (await check.PromotionCodes.AsNoTracking().SingleAsync(p => p.Id == promoId)).RedemptionCount);
        Assert.Equal(0, w.Email.StartedNotices);
        // Its own facts are saved: the subscription is Active and the invoice it settled is paid, with its receipt.
        Assert.Equal(BillingStatus.Active, (await check.Billings.AsNoTracking().SingleAsync(b => b.Id == checkout.BillingId)).Status);
        var invoice = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);
        Assert.True(invoice.IsPaid);
        Assert.Contains("SALE-FEE", invoice.PayPalTransactionId);
        Assert.Equal(1, w.Email.Receipts);
    }

    // The sale, the ACTIVATED notice and the buyer's return at the same moment, each on its own context.
    [Fact]
    public async Task B0106_the_sale_the_notice_and_the_return_arriving_together_apply_the_change_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId, promoId) = await SeedSignUpWithCodeAsync(testDb);
        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);
        var charges = await ChargesAsync(testDb, checkout.InvoiceId);

        var sale = Task.Run(() => On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-FEE", charges.Fee)));
        var notice = Task.Run(() => On(testDb, w, s => ActivatedAsync(s, checkout.SubscriptionId)));
        var back = Task.Run(() => On(testDb, w, s => s.CapturePaymentAsync(agentId, checkout.SubscriptionId)));
        await Task.WhenAll(sale, notice, back);

        Assert.True(await sale);
        Assert.True(await notice);
        Assert.True((await back).Success, (await back).Message);
        await using var check = testDb.CreateContext();
        Assert.Equal(BillingStatus.Active, (await check.Billings.AsNoTracking().SingleAsync(b => b.Id == checkout.BillingId)).Status);
        var change = await check.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId);
        Assert.Equal(SubscriptionChangeStatus.Applied, change.Status);
        Assert.Equal(1, await check.PromotionCodeRedemptions.AsNoTracking().CountAsync(r => r.PromotionCodeId == promoId));
        Assert.Equal(1, (await check.PromotionCodes.AsNoTracking().SingleAsync(p => p.Id == promoId)).RedemptionCount);
        Assert.Equal(1, w.Email.StartedNotices);
        var invoice = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);
        Assert.True(invoice.IsPaid);
        Assert.Contains("SALE-FEE", invoice.PayPalTransactionId);
        Assert.Equal(1, w.Email.Receipts);
    }

    // Two doors inside the activation at the same moment, for certain: both are held at PayPal's cancel call for
    // the replaced plan until both are there, so both have read the checkout as Pending. Both finish, neither
    // fails, and the end is the one every other order gives.
    [Fact]
    public async Task B0106_two_doors_inside_the_activation_at_once_both_finish_and_agree()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, goldId, oldBillingId) = await SeedUpgradeAsync(testDb);
        var checkout = await CheckoutAsync(testDb, w, agentId, goldId);
        var charges = await ChargesAsync(testDb, checkout.InvoiceId);
        w.PayPal.HoldCancelsUntil(2);

        var sale = Task.Run(() => On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-UPGRADE", charges.Total)));
        var notice = Task.Run(() => On(testDb, w, s => ActivatedAsync(s, checkout.SubscriptionId)));
        await Task.WhenAll(sale, notice);

        Assert.True(await sale);
        Assert.True(await notice);
        Assert.True(w.PayPal.BothWereAtTheCancel, "the two doors were not inside the activation together");
        await using var check = testDb.CreateContext();
        Assert.Equal(BillingStatus.Active, (await check.Billings.AsNoTracking().SingleAsync(b => b.Id == checkout.BillingId)).Status);
        Assert.Equal(BillingStatus.Cancelled, (await check.Billings.AsNoTracking().SingleAsync(b => b.Id == oldBillingId)).Status);
        // Each door asked PayPal to stop the old plan (asking twice is harmless there); no other plan was touched.
        Assert.Equal(new[] { "I-OLD-PLAN" }, w.PayPal.Cancelled.Distinct().ToArray());
        var change = await check.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId);
        Assert.Equal(SubscriptionChangeStatus.Applied, change.Status);
        Assert.NotNull(change.AppliedAt);
        var invoice = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);
        Assert.True(invoice.IsPaid);
        Assert.Equal(1, w.Email.Receipts);
    }

    // =========================================================================================== B01-04 ==

    // (a) A sale below an invoice's total that the invoice was not written for leaves it unpaid and gets an
    // invoice of its own, whether or not the invoice has lines to read.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task B0104_a_smaller_sale_does_not_mark_an_unrelated_larger_invoice_paid(bool withLines)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, billingId) = await SeedActivePlanAsync(testDb, "I-A-SMALL");
        int largeId;
        await using (var db = testDb.CreateContext())
        {
            largeId = withLines
                ? await AddInvoiceAsync(db, billingId, agentId, 0.13m, "", DateTime.UtcNow.AddDays(-3), false, ("Something owed", 100m))
                : await AddInvoiceAsync(db, billingId, agentId, 0.13m, "", DateTime.UtcNow.AddDays(-3), false, lineless: 100m);
        }

        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync("I-A-SMALL", "SALE-SMALL", 22.60m)));

        await using var check = testDb.CreateContext();
        var large = await check.Invoices.AsNoTracking().SingleAsync(i => i.Id == largeId);
        Assert.False(large.IsPaid);                                     // before: marked paid in full by 22.60
        Assert.DoesNotContain("SALE-SMALL", large.PayPalTransactionId);
        var own = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == billingId && i.Id != largeId);
        Assert.True(own.IsPaid);
        Assert.Equal(22.60m, own.Total);
        Assert.Contains("SALE-SMALL", own.PayPalTransactionId);
    }

    // (a) Not part of the finding, and unchanged: a sale ABOVE the oldest unpaid invoice's total settles it.
    [Fact]
    public async Task B0104_a_sale_above_an_unpaid_invoices_total_settles_it_as_before()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, billingId) = await SeedActivePlanAsync(testDb, "I-A-LARGE");
        int smallId;
        await using (var db = testDb.CreateContext())
        {
            smallId = await AddInvoiceAsync(db, billingId, agentId, 0.13m, "", DateTime.UtcNow.AddDays(-3), false, ("Something owed", 20m));
        }

        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync("I-A-LARGE", "SALE-LARGE", 67.80m)));

        await using var check = testDb.CreateContext();
        var only = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == billingId);
        Assert.Equal(smallId, only.Id);
        Assert.True(only.IsPaid);
        Assert.Contains("SALE-LARGE", only.PayPalTransactionId);
    }

    // (a) Allowed case one: a failed-payment marker is settled by the retry, whatever its size.
    [Fact]
    public async Task B0104_a_failed_payment_marker_is_settled_by_a_smaller_retry()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (_, billingId) = await SeedActivePlanAsync(testDb, "I-A-MARKER");
        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentFailedWebhookAsync("I-A-MARKER", "FAILED-1")));
        await using (var db = testDb.CreateContext())
        {
            var marker = await db.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == billingId);
            Assert.False(marker.IsPaid);
            Assert.Equal(67.80m, marker.Total);
        }

        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync("I-A-MARKER", "RETRY-OK", 63.00m)));

        await using var check = testDb.CreateContext();
        var settled = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == billingId);
        Assert.True(settled.IsPaid);
        Assert.Contains("PAYPAL_FAILED:FAILED-1", settled.PayPalTransactionId);
        Assert.Contains("RETRY-OK", settled.PayPalTransactionId);
    }

    // (a) Allowed case two: the sign-up bundle. One invoice (setup fee + first period), two sales; the first to
    // arrive settles it because it is one of the invoice's charges, the other is recorded on it. Either order.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task B0104_the_sign_up_invoice_is_settled_by_either_of_its_two_charges_and_holds_both_sales(bool feeFirst)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId) = await SeedSignUpAsync(testDb, setupFee: 200m);
        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);
        var charges = await ChargesAsync(testDb, checkout.InvoiceId);
        Assert.Equal((226.00m, 67.80m, 293.80m), (charges.Fee, charges.Period, charges.Total));

        var first = feeFirst ? ("SALE-FEE", charges.Fee) : ("SALE-PERIOD", charges.Period);
        var second = feeFirst ? ("SALE-PERIOD", charges.Period) : ("SALE-FEE", charges.Fee);
        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, first.Item1, first.Item2)));
        await using (var db = testDb.CreateContext())
        {
            Assert.True((await db.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId)).IsPaid);
        }
        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, second.Item1, second.Item2)));

        await using var check = testDb.CreateContext();
        var invoice = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);   // one, not two
        Assert.True(invoice.IsPaid);
        Assert.Equal(293.80m, invoice.Total);
        Assert.Contains("SALE-FEE", invoice.PayPalTransactionId);
        Assert.Contains("SALE-PERIOD", invoice.PayPalTransactionId);
        Assert.Equal(1, w.Email.Receipts);
    }

    // (a) The same two-line invoice and a sale that is neither of its charges: left unpaid, the sale invoiced on
    // its own; the fee's real sale then settles it.
    [Fact]
    public async Task B0104_a_sale_that_is_neither_charge_of_the_sign_up_invoice_does_not_settle_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId) = await SeedSignUpAsync(testDb, setupFee: 200m);
        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);
        Assert.True(await On(testDb, w, s => ActivatedAsync(s, checkout.SubscriptionId)));   // Active, the invoice still unpaid

        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-ODD", 113.00m)));

        await using (var db = testDb.CreateContext())
        {
            var signUp = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == checkout.InvoiceId);
            Assert.False(signUp.IsPaid);                                // before: 113.00 marked 293.80 paid
            Assert.DoesNotContain("SALE-ODD", signUp.PayPalTransactionId);
            var odd = await db.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId && i.Id != checkout.InvoiceId);
            Assert.True(odd.IsPaid);
            Assert.Equal(113.00m, odd.Total);
        }

        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-FEE", 226.00m)));
        await using var check = testDb.CreateContext();
        var paid = await check.Invoices.AsNoTracking().SingleAsync(i => i.Id == checkout.InvoiceId);
        Assert.True(paid.IsPaid);
        Assert.Contains("SALE-FEE", paid.PayPalTransactionId);
    }

    // (a) Quebec: 14.975%. The setup fee's charge is the line plus its own rounded tax (172.46), and PayPal has
    // been seen to take a cent more (172.47); both are "the fee on this invoice".
    [Fact]
    public async Task B0104_a_charge_is_matched_to_its_line_with_the_invoices_tax_to_the_cent_or_two()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId) = await SeedSignUpAsync(testDb, setupFee: 150m, province: "QC", rate: 0.14975m, label: "GST+QST");
        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);
        var charges = await ChargesAsync(testDb, checkout.InvoiceId);
        Assert.Equal((172.46m, 68.99m, 241.45m), (charges.Fee, charges.Period, charges.Total));

        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-FEE", 172.47m)));
        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-PERIOD", 68.99m)));

        await using var check = testDb.CreateContext();
        var invoice = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);
        Assert.True(invoice.IsPaid);
        Assert.Contains("SALE-FEE", invoice.PayPalTransactionId);
        Assert.Contains("SALE-PERIOD", invoice.PayPalTransactionId);
    }

    // (b) Subscribing again inside time already paid for, on a package with a setup fee. PayPal is told what it
    // was always told (the fee now, the plan from the paid-through date). The checkout invoice is the fee alone;
    // the sale on the start date makes the period's invoice, once. Before: 293.80 + 67.80 invoiced for 293.80 taken.
    [Fact]
    public async Task B0104_a_resubscription_inside_paid_time_is_invoiced_the_fee_at_checkout_and_the_period_when_paypal_takes_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId) = await SeedSignUpAsync(testDb, setupFee: 200m);
        await SeedEndedPlanAsync(testDb, agentId, packageId, paidThrough: DateTime.UtcNow.AddDays(20));

        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);

        // PayPal: unchanged.
        var sent = w.PayPal.SubscriptionsCreated.Single();
        Assert.True(sent.TryGetProperty("start_time", out _));
        Assert.Equal("226.00", sent.GetProperty("plan").GetProperty("payment_preferences").GetProperty("setup_fee").GetProperty("value").GetString());
        // The invoice: the setup fee and its tax, nothing else.
        Assert.Equal(226.00m, checkout.Result.AmountDue);
        await using (var db = testDb.CreateContext())
        {
            var atCheckout = await db.Invoices.AsNoTracking().Include(i => i.LineItems).SingleAsync(i => i.BillingId == checkout.BillingId);
            Assert.Equal(226.00m, atCheckout.Total);                    // before: 293.80
            var money = Assert.Single(MoneyLines(atCheckout));
            Assert.Contains("one-time setup fee", money.Description);
            Assert.Equal(200m, money.Amount);
            Assert.Equal(226.00m, (await db.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.BillingId == checkout.BillingId)).AmountDue);
            // The subscription itself is what it was: the period's price, starting on the paid-through date.
            var billing = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == checkout.BillingId);
            Assert.Equal(60m, billing.Amount);
        }

        var back = await On(testDb, w, s => s.CapturePaymentAsync(agentId, checkout.SubscriptionId));
        Assert.True(back.Success, back.Message);
        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-FEE", 226.00m)));
        await using (var db = testDb.CreateContext())
        {
            var fee = await db.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);
            Assert.True(fee.IsPaid);
            Assert.Contains("SALE-FEE", fee.PayPalTransactionId);
            // Twenty days pass before PayPal takes the first period.
            await db.Invoices.Where(i => i.Id == fee.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.IssuedAt, DateTime.UtcNow.AddDays(-20)));
        }

        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-PERIOD", 67.80m)));

        await using var check = testDb.CreateContext();
        var invoices = await check.Invoices.AsNoTracking().Include(i => i.LineItems).Where(i => i.BillingId == checkout.BillingId).ToListAsync();
        Assert.Equal(2, invoices.Count);
        Assert.All(invoices, i => Assert.True(i.IsPaid));
        Assert.Equal(293.80m, invoices.Sum(i => i.Total));              // what PayPal took; before: 361.60
        var period = Assert.Single(invoices, i => i.Id != checkout.InvoiceId);
        Assert.Equal(67.80m, period.Total);
        Assert.Equal(0.13m, period.TaxRate);
        Assert.Equal("SALE-PERIOD", period.PayPalTransactionId);
        var periodLine = Assert.Single(MoneyLines(period));
        Assert.Equal(60m, periodLine.Amount);
        Assert.Contains("recurring subscription", periodLine.Description);
        Assert.DoesNotContain("SALE-PERIOD", invoices.Single(i => i.Id == checkout.InvoiceId).PayPalTransactionId);
        Assert.Equal(2, w.Email.Receipts);

        // Delivered again, the start date's sale changes nothing.
        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-PERIOD", 67.80m)));
        await using var again = testDb.CreateContext();
        Assert.Equal(2, await again.Invoices.AsNoTracking().CountAsync(i => i.BillingId == checkout.BillingId));
    }

    // (b) Inside the sale handler's six hours the old bundle is right and stays: the period PayPal takes within
    // six hours of the checkout invoice is recorded ON it, so it has to be on it.
    [Fact]
    public async Task B0104_a_start_inside_six_hours_keeps_the_fee_and_the_period_on_one_invoice()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId) = await SeedSignUpAsync(testDb, setupFee: 200m);
        await SeedEndedPlanAsync(testDb, agentId, packageId, paidThrough: DateTime.UtcNow.AddHours(3));

        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);

        Assert.True(w.PayPal.SubscriptionsCreated.Single().TryGetProperty("start_time", out _));   // PayPal still starts it later
        var charges = await ChargesAsync(testDb, checkout.InvoiceId);
        Assert.Equal((226.00m, 67.80m, 293.80m), (charges.Fee, charges.Period, charges.Total));

        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-FEE", 226.00m)));
        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-PERIOD", 67.80m)));

        await using var check = testDb.CreateContext();
        var invoice = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);
        Assert.True(invoice.IsPaid);
        Assert.Contains("SALE-FEE", invoice.PayPalTransactionId);
        Assert.Contains("SALE-PERIOD", invoice.PayPalTransactionId);
    }

    // (b) Without a setup fee nothing is taken at approval and nothing changed: the invoice is the period, unpaid
    // until the start date's sale equals it.
    [Fact]
    public async Task B0104_a_resubscription_with_no_setup_fee_keeps_its_one_invoice_for_the_period()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var w = new World();
        var (agentId, packageId) = await SeedSignUpAsync(testDb, setupFee: 0m);
        await SeedEndedPlanAsync(testDb, agentId, packageId, paidThrough: DateTime.UtcNow.AddDays(20));

        var checkout = await CheckoutAsync(testDb, w, agentId, packageId);

        Assert.True(w.PayPal.SubscriptionsCreated.Single().TryGetProperty("start_time", out _));
        await using (var db = testDb.CreateContext())
        {
            var atCheckout = await db.Invoices.AsNoTracking().Include(i => i.LineItems).SingleAsync(i => i.BillingId == checkout.BillingId);
            Assert.Equal(67.80m, atCheckout.Total);
            Assert.Equal(60m, Assert.Single(MoneyLines(atCheckout)).Amount);
        }
        var back = await On(testDb, w, s => s.CapturePaymentAsync(agentId, checkout.SubscriptionId));
        Assert.True(back.Success, back.Message);
        await using (var db = testDb.CreateContext())
        {
            Assert.False((await db.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId)).IsPaid);
            await db.Invoices.Where(i => i.BillingId == checkout.BillingId).ExecuteUpdateAsync(s => s.SetProperty(i => i.IssuedAt, DateTime.UtcNow.AddDays(-20)));
        }

        Assert.True(await On(testDb, w, s => s.HandleSubscriptionPaymentCompletedWebhookAsync(checkout.SubscriptionId, "SALE-PERIOD", 67.80m)));

        await using var check = testDb.CreateContext();
        var invoice = await check.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == checkout.BillingId);
        Assert.True(invoice.IsPaid);
        Assert.Contains("SALE-PERIOD", invoice.PayPalTransactionId);
    }

    // (b) The line between "on the checkout invoice" and "its own invoice" is the sale handler's six hours, seen
    // from the other side. The two numbers must stay the same.
    [Fact]
    public void B0104_the_line_for_invoicing_the_period_later_is_the_sale_handlers_six_hours()
    {
        Assert.Equal(TimeSpan.FromHours(6), PayPalBillingService.PeriodInvoicedAtStartBeyond);
        var source = System.IO.File.ReadAllText(RepoFile(@"src\IPRO.Billing\PayPalBillingService.cs"));
        Assert.Contains(".Where(i => i.IssuedAt > DateTime.UtcNow.AddHours(-6) && amount <= i.Total && !switchFeeInvoices.Contains(i.Id))", source);
    }

    // ========================================================================================= plumbing ==

    private sealed class World
    {
        public readonly ScriptedPayPal PayPal = new();
        public readonly Mailbox Email = new();
    }

    private static PayPalBillingService Service(IPRODbContext db, World w) => new(
        new UnitOfWork(db), db, w.PayPal, w.Email,
        Options.Create(new PayPalSettings { ClientId = "test-client", ClientSecret = "test-secret", WebhookId = "WH-TEST" }),
        new ConfigurationBuilder().AddInMemoryCollection(new[] { new KeyValuePair<string, string?>("Support:NotificationEmail", OwnerMailbox) }).Build(),
        NullLogger<PayPalBillingService>.Instance);

    // One request: its own context, its own service.
    private static async Task<T> On<T>(TestDatabase testDb, World w, Func<PayPalBillingService, Task<T>> door)
    {
        await using var db = testDb.CreateContext();
        return await door(Service(db, w));
    }

    // PayPal's BILLING.SUBSCRIPTION.ACTIVATED through the public door (its handler is private); the scripted
    // PayPal confirms the signature.
    private static Task<bool> ActivatedAsync(PayPalBillingService service, string subscriptionId) => service.HandleWebhookAsync(
        "BILLING.SUBSCRIPTION.ACTIVATED",
        "{\"id\":\"WH-EVENT-1\",\"event_type\":\"BILLING.SUBSCRIPTION.ACTIVATED\",\"resource\":{\"id\":\"" + subscriptionId + "\",\"status\":\"ACTIVE\"}}",
        new PayPalWebhookHeaders
        {
            TransmissionId = "t-1", TransmissionTime = "2026-12-01T00:00:00Z", TransmissionSignature = "sig",
            CertificateUrl = "https://api.sandbox.paypal.com/v1/notifications/certs/CERT-TEST", AuthenticationAlgorithm = "SHA256withRSA"
        },
        0m);

    private sealed record CheckoutMade(string SubscriptionId, int BillingId, int InvoiceId, BillingChangeResult Result);

    private static async Task<CheckoutMade> CheckoutAsync(TestDatabase testDb, World w, int agentId, int packageId)
    {
        await using var db = testDb.CreateContext();
        var result = await Service(db, w).CreateSubscriptionAsync(agentId, packageId, BillingPeriod.Monthly, ReturnUrl, CancelUrl);
        Assert.True(result.Success, result.Message);
        Assert.True(result.RequiresPayment, result.Message);
        Assert.True(result.InvoiceId.HasValue);
        var billing = await db.Billings.AsNoTracking()
            .Where(b => b.AgentUserId == agentId && b.Status == BillingStatus.Pending)
            .OrderByDescending(b => b.Id)
            .FirstAsync();
        Assert.False(string.IsNullOrWhiteSpace(billing.PayPalSubscriptionId));
        return new CheckoutMade(billing.PayPalSubscriptionId, billing.Id, result.InvoiceId!.Value, result);
    }

    private static List<InvoiceLineItem> MoneyLines(Invoice invoice) =>
        invoice.LineItems.Where(l => !l.Description.Contains(" tax (", StringComparison.Ordinal)).OrderBy(l => l.SortOrder).ToList();

    // What PayPal takes for an invoice's setup fee and for its period: each line plus its own tax, as PayPal is told.
    private static async Task<(decimal Fee, decimal Period, decimal Total)> ChargesAsync(TestDatabase testDb, int invoiceId)
    {
        await using var db = testDb.CreateContext();
        var invoice = await db.Invoices.AsNoTracking().Include(i => i.LineItems).SingleAsync(i => i.Id == invoiceId);
        decimal Gross(InvoiceLineItem? line) => line == null ? 0m : line.Amount + PayPalBillingService.RoundTax(line.Amount, invoice.TaxRate);
        var lines = MoneyLines(invoice);
        var fee = lines.FirstOrDefault(l => l.Description.Contains("setup fee", StringComparison.OrdinalIgnoreCase));
        var period = lines.FirstOrDefault(l => l.Description.Contains("recurring subscription", StringComparison.OrdinalIgnoreCase));
        return (Gross(fee), Gross(period), invoice.Total);
    }

    private static async Task SeedTaxAsync(IPRODbContext db, string code, decimal rate, string label)
    {
        db.Add(new ProvinceTaxRate { ProvinceCode = code, ProvinceName = code, TaxLabel = label, Rate = rate, IsActive = true });
        await db.SaveChangesAsync();
    }

    private static async Task<AgentUser> AdviserAsync(IPRODbContext db, string province, string promotionCode = "")
    {
        var agent = new AgentUser
        {
            UserName = $"f13-{Guid.NewGuid():N}"[..20], DomainName = $"f13-{Guid.NewGuid():N}"[..24],
            FirstName = "Fay", LastName = "Thirteen", CompanyName = "Thirteen Group",
            Email = $"f13-{Guid.NewGuid():N}"[..14] + "@example.test",
            Province = province, Country = "Canada", PromotionCode = promotionCode
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent;
    }

    private static async Task<BillingRule> PackageAsync(IPRODbContext db, string name, decimal setupFee, decimal monthly)
    {
        var slug = name.ToUpperInvariant().Replace(' ', '-');
        var package = new BillingRule
        {
            PackageName = name, SetupFee = setupFee, MonthlyPrice = monthly, AnnualPrice = monthly * 12,
            PayPalMonthlyPlanId = $"P-{slug}-M", PayPalAnnualPlanId = $"P-{slug}-A", IsActive = true
        };
        db.Add(package);
        await db.SaveChangesAsync();
        return package;
    }

    // An adviser about to subscribe to IPro Gold ($60 a month) with the given setup fee, in a province with a tax rate.
    private static async Task<(int AgentId, int PackageId)> SeedSignUpAsync(TestDatabase testDb, decimal setupFee,
        string province = "ON", decimal rate = 0.13m, string label = "HST", string promotionCode = "")
    {
        await using var db = testDb.CreateContext();
        await SeedTaxAsync(db, province, rate, label);
        var package = await PackageAsync(db, "IPro Gold", setupFee, monthly: 60m);
        var agent = await AdviserAsync(db, province, promotionCode);
        return (agent.Id, package.Id);
    }

    // The same, with an uncapped promotion code that halves the $200 setup fee (so the fee's sale and the
    // period's sale are different amounts, and activation has a redemption to record).
    private static async Task<(int AgentId, int PackageId, int PromoId)> SeedSignUpWithCodeAsync(TestDatabase testDb)
    {
        int promoId;
        await using (var db = testDb.CreateContext())
        {
            var promo = new PromotionCode
            {
                Code = "HALFSETUP13", IsActive = true,
                SetupFeeDiscountType = PromoDiscountType.PercentOff, SetupFeeDiscountValue = 50m
            };
            db.Add(promo);
            await db.SaveChangesAsync();
            promoId = promo.Id;
        }
        var (agentId, packageId) = await SeedSignUpAsync(testDb, setupFee: 200m, promotionCode: "HALFSETUP13");
        return (agentId, packageId, promoId);
    }

    // An adviser on IPro Silver ($40 a month, paid up for twenty more days) about to upgrade to IPro Gold.
    private static async Task<(int AgentId, int GoldId, int OldBillingId)> SeedUpgradeAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();
        await SeedTaxAsync(db, "ON", 0.13m, "HST");
        var silver = await PackageAsync(db, "IPro Silver", setupFee: 0m, monthly: 40m);
        var gold = await PackageAsync(db, "IPro Gold", setupFee: 200m, monthly: 60m);
        var agent = await AdviserAsync(db, "ON");
        var oldBillingId = await AddBillingAsync(db, agent.Id, silver.Id, "I-OLD-PLAN", BillingStatus.Active, 40m, DateTime.UtcNow.AddDays(20));
        return (agent.Id, gold.Id, oldBillingId);
    }

    // An adviser in Ontario with an Active $60 plan and no invoices yet.
    private static async Task<(int AgentId, int BillingId)> SeedActivePlanAsync(TestDatabase testDb, string subscriptionId)
    {
        await using var db = testDb.CreateContext();
        await SeedTaxAsync(db, "ON", 0.13m, "HST");
        var package = await PackageAsync(db, "IPro Gold", setupFee: 0m, monthly: 60m);
        var agent = await AdviserAsync(db, "ON");
        var billingId = await AddBillingAsync(db, agent.Id, package.Id, subscriptionId, BillingStatus.Active, 60m, DateTime.UtcNow.AddDays(20));
        return (agent.Id, billingId);
    }

    // A cancelled plan that is still paid up: what makes the next subscription start later.
    private static async Task SeedEndedPlanAsync(TestDatabase testDb, int agentId, int packageId, DateTime paidThrough)
    {
        await using var db = testDb.CreateContext();
        db.Add(new EBilling
        {
            AgentUserId = agentId, BillingRuleId = packageId, PayPalSubscriptionId = "I-ENDED-PLAN", Amount = 60m, Currency = "CAD",
            Status = BillingStatus.Cancelled, Period = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow.AddDays(-10), NextBillingDate = paidThrough,
            CancelledAt = DateTime.UtcNow.AddDays(-1), PaidThroughAt = paidThrough, CreatedAt = DateTime.UtcNow.AddDays(-10)
        });
        await db.SaveChangesAsync();
    }

    private static async Task<int> AddBillingAsync(IPRODbContext db, int agentId, int packageId, string subscriptionId, BillingStatus status, decimal amount, DateTime nextBilling)
    {
        var billing = new EBilling
        {
            AgentUserId = agentId, BillingRuleId = packageId, PayPalSubscriptionId = subscriptionId, Amount = amount, Currency = "CAD",
            Status = status, Period = BillingPeriod.Monthly,
            StartDate = nextBilling.AddMonths(-1), NextBillingDate = nextBilling, CreatedAt = DateTime.UtcNow.AddMinutes(-10)
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        return billing.Id;
    }

    // An invoice as CreateInvoiceWithLinesAsync writes it: the money lines, then the tax line. `lineless` writes
    // the same totals with no lines at all (old rows, and rows other tests make).
    private static async Task<int> AddInvoiceAsync(IPRODbContext db, int billingId, int agentId, decimal rate, string transaction, DateTime issuedAt, bool paid,
        params (string Description, decimal Amount)[] lines) => await AddInvoiceAsync(db, billingId, agentId, rate, transaction, issuedAt, paid, lines, null);

    private static async Task<int> AddInvoiceAsync(IPRODbContext db, int billingId, int agentId, decimal rate, string transaction, DateTime issuedAt, bool paid, decimal lineless) =>
        await AddInvoiceAsync(db, billingId, agentId, rate, transaction, issuedAt, paid, Array.Empty<(string, decimal)>(), lineless);

    private static async Task<int> AddInvoiceAsync(IPRODbContext db, int billingId, int agentId, decimal rate, string transaction, DateTime issuedAt, bool paid,
        (string Description, decimal Amount)[] lines, decimal? lineless)
    {
        var subtotal = lineless ?? lines.Sum(l => l.Amount);
        var tax = PayPalBillingService.RoundTax(subtotal, rate);
        var invoice = new Invoice
        {
            BillingId = billingId, AgentUserId = agentId, InvoiceNumber = $"F13-{Guid.NewGuid():N}"[..20],
            SubTotal = subtotal, TaxRate = subtotal > 0 ? rate : 0m, TaxAmount = tax, Total = subtotal + tax, TaxRegion = "ON HST", Currency = "CAD",
            PayPalTransactionId = transaction, IssuedAt = issuedAt, IsPaid = paid
        };
        var order = 10;
        foreach (var (description, amount) in lines)
        {
            invoice.LineItems.Add(new InvoiceLineItem { Description = description, Amount = amount, SortOrder = order });
            order += 10;
        }
        if (lineless == null && tax > 0)
        {
            invoice.LineItems.Add(new InvoiceLineItem { Description = $"ON HST tax ({rate:P3})", Amount = tax, SortOrder = order });
        }
        db.Add(invoice);
        await db.SaveChangesAsync();
        return invoice.Id;
    }

    private static string RepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "IPRO.sln")))
            dir = System.IO.Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return System.IO.Path.Combine(dir!, relative);
    }

    // PayPal as these doors meet it: a token, plans read back for the tax-inclusive prices ($60), subscriptions
    // made (kept), a subscription's status (ACTIVE), a webhook's signature (good), and cancellations (kept; they
    // can be held until a number of callers are waiting, to put two doors inside the activation together).
    private sealed class ScriptedPayPal : IHttpClientFactory
    {
        private readonly object _lock = new();
        private readonly List<JsonElement> _subscriptions = new();
        private readonly List<string> _cancelled = new();
        private readonly TaskCompletionSource _allAtTheCancel = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _holdCancelsUntil;
        private int _atTheCancel;

        public List<JsonElement> SubscriptionsCreated { get { lock (_lock) return _subscriptions.ToList(); } }
        public List<string> Cancelled { get { lock (_lock) return _cancelled.ToList(); } }
        public bool BothWereAtTheCancel => _allAtTheCancel.Task.IsCompleted;
        public void HoldCancelsUntil(int callers) => _holdCancelsUntil = callers;

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler : HttpMessageHandler
        {
            private readonly ScriptedPayPal _paypal;
            public Handler(ScriptedPayPal paypal) => _paypal = paypal;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var url = request.RequestUri!.AbsoluteUri;
                var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                if (url.Contains("/v1/oauth2/token")) return Json("{\"access_token\":\"scripted-token\",\"expires_in\":3600}");
                if (url.Contains("/v1/notifications/verify-webhook-signature")) return Json("{\"verification_status\":\"SUCCESS\"}");
                if (request.Method == HttpMethod.Post && url.EndsWith("/v1/catalogs/products")) return Json("{\"id\":\"PROD-13\"}");
                if (request.Method == HttpMethod.Post && url.EndsWith("/v1/billing/plans")) return Json("{\"id\":\"P-MADE-13\"}");
                if (request.Method == HttpMethod.Get && url.Contains("/v1/billing/plans/"))
                {
                    var id = url.Split('/')[^1];
                    return Json($"{{\"id\":\"{id}\",\"billing_cycles\":[{{\"sequence\":1,\"tenure_type\":\"REGULAR\",\"pricing_scheme\":{{\"fixed_price\":{{\"value\":\"60.00\",\"currency_code\":\"CAD\"}}}}}}]}}");
                }
                if (request.Method == HttpMethod.Post && url.EndsWith("/v1/billing/subscriptions"))
                {
                    int number;
                    lock (_paypal._lock)
                    {
                        _paypal._subscriptions.Add(JsonDocument.Parse(body).RootElement.Clone());
                        number = _paypal._subscriptions.Count;
                    }
                    var id = $"I-SUB13-{number}";
                    return Json($"{{\"id\":\"{id}\",\"status\":\"APPROVAL_PENDING\",\"links\":[{{\"rel\":\"approve\",\"href\":\"https://paypal.test/approve/{id}\"}}]}}");
                }
                if (request.Method == HttpMethod.Post && url.EndsWith("/cancel"))
                {
                    if (_paypal._holdCancelsUntil > 0)
                    {
                        if (Interlocked.Increment(ref _paypal._atTheCancel) >= _paypal._holdCancelsUntil) _paypal._allAtTheCancel.TrySetResult();
                        // Never for ever: if the other door does not come, this one goes on and the test says so.
                        await Task.WhenAny(_paypal._allAtTheCancel.Task, Task.Delay(TimeSpan.FromSeconds(20), cancellationToken));
                    }
                    lock (_paypal._lock) _paypal._cancelled.Add(url.Split('/')[^2]);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
                if (request.Method == HttpMethod.Get && url.Contains("/v1/billing/subscriptions/")) return Json("{\"status\":\"ACTIVE\"}");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    // Every email, from any door at any moment.
    private sealed class Mailbox : IEmailService
    {
        private readonly object _lock = new();
        private readonly List<(string To, string Subject)> _sent = new();

        // "Subscription started" (or "restarted") to iPro's own mailbox.
        public int StartedNotices { get { lock (_lock) return _sent.Count(s => s.To == OwnerMailbox && s.Subject.StartsWith("Subscription ", StringComparison.Ordinal)); } }
        // The paid-invoice email to the adviser.
        public int Receipts { get { lock (_lock) return _sent.Count(s => s.Subject.StartsWith("IPRO invoice ", StringComparison.Ordinal)); } }

        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            lock (_lock) _sent.Add((toEmail, subject));
            return Task.FromResult(true);
        }

        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            lock (_lock) _sent.Add((toEmail, subject));
            return Task.FromResult(EmailSendResult.Sent());
        }

        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }
}
