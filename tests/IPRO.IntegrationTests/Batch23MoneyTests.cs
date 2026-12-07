using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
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

// 683 (audit 2026-11-26) batch 23, group C: money. Decision 44 (B01-25, TODO 724) refunds, chargebacks and disputes
// PayPal reports on an adviser's payment are recorded once, come off revenue unless a credit note already covers them,
// and are listed for SuperAdmin; a re-activated subscription is Active again. Decision 45 (W10-09) every "until <date>"
// lasts to midnight in British Columbia. B01-13 an upgrade credits what was paid; B01-21 no one-time order path;
// TODO 735 (4) a new package clears the team's over-the-seats date; W04-11 the PayPal webhook reads only text;
// W04-13 Stripe failing mid-connection; W04-14 the old Pay Now link checked; D02-15 Stripe money in the invoice's own
// currency on a payable invoice. Every id, name and amount is invented.
public class Batch23MoneyTests
{
    // ---- Decision 45 (W10-09): until the end of the day in British Columbia ------------------------------------

    [Fact]
    public void A_last_day_ends_at_midnight_in_British_Columbia_with_daylight_saving()
    {
        // Summer (PDT, UTC-7) and winter (PST, UTC-8).
        Assert.Equal(new DateTime(2026, 10, 1, 7, 0, 0, DateTimeKind.Utc), UntilDate.EndsUtc(new DateTime(2026, 9, 30)));
        Assert.Equal(new DateTime(2027, 1, 1, 8, 0, 0, DateTimeKind.Utc), UntilDate.EndsUtc(new DateTime(2026, 12, 31)));

        var lastDay = new DateTime(2026, 12, 6);
        Assert.False(UntilDate.HasEnded(lastDay, new DateTime(2026, 12, 7, 7, 59, 0, DateTimeKind.Utc)));   // 11:59 p.m. in Vancouver
        Assert.True(UntilDate.HasEnded(lastDay, new DateTime(2026, 12, 7, 8, 0, 0, DateTimeKind.Utc)));
        Assert.False(UntilDate.HasEnded(null, new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc)));          // no date: never ends
    }

    [Fact]
    public void A_setup_fee_waiver_lasts_through_the_evening_in_Vancouver()
    {
        var package = new BillingRule { PackageName = "Example", SetupFee = 400m, SetupFeeWaived = true, SetupFeeWaivedUntil = new DateTime(2026, 12, 6) };

        // 1 a.m. Eastern on Dec 7 is still 10 p.m. on Dec 6 in Vancouver: the waiver holds (it ended at Eastern midnight before).
        Assert.True(package.IsSetupFeeWaivedOn(new DateTime(2026, 12, 7, 6, 0, 0, DateTimeKind.Utc)));
        Assert.False(package.IsSetupFeeWaivedOn(new DateTime(2026, 12, 7, 8, 1, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void Promotion_codes_use_the_same_British_Columbia_rule()
    {
        var service = Read(@"src\IPRO.Billing\PayPalBillingService.cs");
        Assert.Contains("if (UntilDate.HasEnded(promo.ExpiresAt, DateTime.UtcNow)) return null;", service);
    }

    // ---- TODO 735 (4): a new package starts the seat count afresh ---------------------------------------------------

    [Fact]
    public async Task A_package_change_clears_the_date_the_team_went_over_its_seats()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-B23TEAM0001", BillingStatus.Active);
        int newPackageId;
        await using (var db = testDb.CreateContext())
        {
            var other = new BillingRule { PackageName = $"Pn-{Guid.NewGuid():N}"[..20], MonthlyPrice = 80m };
            db.Add(other);
            await db.SaveChangesAsync();
            newPackageId = other.Id;
            await db.AgentUsers.Where(a => a.Id == seed.AgentId)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.TeamOverLimitSince, (DateTime?)DateTime.UtcNow.AddDays(-20)));
        }

        await using (var db = testDb.CreateContext())
        {
            var service = NewService(db);
            var sync = typeof(PayPalBillingService).GetMethod("SyncAgentPackageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)sync.Invoke(service, new object[] { seed.AgentId, newPackageId })!;
            await db.SaveChangesAsync();
        }

        await using var check = testDb.CreateContext();
        var agent = await check.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == seed.AgentId);
        Assert.Equal(newPackageId, agent.PackageId);
        Assert.Null(agent.TeamOverLimitSince);
    }

    // ---- B01-13: an upgrade credits what was paid for the running cycle -----------------------------------------------

    [Fact]
    public void A_free_cycle_credits_nothing_and_a_paid_one_credits_what_was_paid()
    {
        var silver = new BillingRule { PackageName = "Silver", MonthlyPrice = 40m };
        var gold = new BillingRule { PackageName = "Gold", MonthlyPrice = 80m };
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var end = now.AddDays(15);

        var (freeCredit, freeCharge) = PayPalBillingService.UpgradeProrationOnWhatWasPaid(silver, gold, BillingPeriod.Monthly, 0m, now, end);
        Assert.Equal(0m, freeCredit);           // before: priced at Silver's list price as if it had been paid
        Assert.True(freeCharge > 0m);

        var (paidCredit, paidCharge) = PayPalBillingService.UpgradeProrationOnWhatWasPaid(silver, gold, BillingPeriod.Monthly, 30m, now, end);
        Assert.Equal(paidCharge, freeCharge);
        Assert.True(paidCredit > 0m && paidCredit < 30m);
    }

    [Fact]
    public async Task What_settled_for_the_cycle_leaves_out_setup_fees()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-B23SETT0001", BillingStatus.Active);
        var cycleStart = DateTime.UtcNow.AddDays(-10);
        int invoiceId;
        await using (var db = testDb.CreateContext())
        {
            var invoice = NewInvoice(seed, "IPRO-2097-230001", 70m, cycleStart.AddHours(-2), isPaid: true, transactionId: "8SA23000AA000001A");
            db.Add(invoice);
            // An invoice from an earlier cycle does not count.
            db.Add(NewInvoice(seed, "IPRO-2097-230002", 40m, cycleStart.AddDays(-30), isPaid: true, transactionId: "8SA23000AA000002A"));
            await db.SaveChangesAsync();
            invoiceId = invoice.Id;
            db.Add(new InvoiceLineItem { InvoiceId = invoiceId, Description = "Silver - monthly", Amount = 20m, SortOrder = 1 });
            db.Add(new InvoiceLineItem { InvoiceId = invoiceId, Description = "Website setup fee", Amount = 50m, SortOrder = 2 });
            await db.SaveChangesAsync();
        }

        await using var read = testDb.CreateContext();
        Assert.Equal(20m, await NewService(read).SettledForCycleAsync(seed.BillingId, cycleStart));
    }

    // ---- B01-21: plan changes start subscriptions only --------------------------------------------------------------

    [Fact]
    public async Task A_change_that_would_start_no_subscription_is_refused_before_anything_is_written()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-B23DOWN0001", BillingStatus.Active);
        await using var db = testDb.CreateContext();
        var rule = await db.BillingRules.AsNoTracking().FirstAsync();
        var begin = typeof(PayPalBillingService).GetMethod("BeginPaidChangeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var named = new Dictionary<string, object?>
        {
            ["userId"] = seed.AgentId,
            ["currentPackage"] = rule,
            ["requestedPackage"] = rule,
            ["period"] = BillingPeriod.Monthly,
            ["changeType"] = SubscriptionChangeType.Downgrade,
            ["effectiveDate"] = DateTime.UtcNow,
            ["credit"] = 0m,
            ["charge"] = 10m,
            ["amountDue"] = 10m,
            ["returnUrl"] = "https://app.example.test/Billing/Return",
            ["cancelUrl"] = "https://app.example.test/Billing/Cancel"
        };
        var args = begin.GetParameters().Select(p => named.TryGetValue(p.Name!, out var v) ? v : p.DefaultValue).ToArray();

        await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)begin.Invoke(NewService(db), args)!);
        Assert.Equal(0, await db.Invoices.CountAsync());
        Assert.Equal(0, await db.SubscriptionChanges.CountAsync());
    }

    [Fact]
    public void The_one_time_order_door_and_the_unused_invoice_generator_are_gone()
    {
        Assert.DoesNotContain("GenerateInvoiceAsync", Read(@"src\IPRO.Billing\IBillingService.cs"));
        var service = Read(@"src\IPRO.Billing\PayPalBillingService.cs");
        Assert.DoesNotContain("CreatePayPalOrderAsync(invoice", service);
        Assert.DoesNotContain("CapturePayPalOrderAsync(", service);
        Assert.DoesNotContain("int? currentBillingId", service);
    }

    // ---- W04-11: the PayPal webhook reads a field only when it is text ----------------------------------------------

    [Theory]
    [InlineData("{\"event_type\":1,\"resource\":{\"amount\":{\"total\":5}}}")]
    [InlineData("{\"event_type\":{\"x\":1},\"resource\":{\"amount\":{\"value\":[1]}}}")]
    public async Task A_number_or_an_object_where_PayPal_sends_text_is_refused_not_an_error_page(string body)
    {
        var billing = DispatchProxy.Create<IBillingService, RecordingBilling>();
        var controller = new IPRO.Web.Controllers.BillingController(billing, null!, new ConfigurationBuilder().Build(), null!, null!,
            NullLogger<IPRO.Web.Controllers.BillingController>.Instance);
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };

        Assert.IsType<UnauthorizedResult>(await controller.Webhook());
        var recorded = (RecordingBilling)(object)billing;
        Assert.Equal(string.Empty, recorded.EventType);
        Assert.Equal(0m, recorded.Amount);
    }

    // ---- W04-13: Stripe failing in the middle of connecting ---------------------------------------------------------

    [Fact]
    public async Task Stripe_not_answering_during_the_connection_returns_to_Payments_with_a_message()
    {
        var provider = new EphemeralDataProtectionProvider();
        const int agentId = 4242;
        var controller = new IPRO.Web.Controllers.PaymentsController(null!, new UnreachableStripe(), new GrantAll(), new ConfigurationBuilder().Build(),
            provider, new TestEmailRecorder(), NullLogger<IPRO.Web.Controllers.PaymentsController>.Instance);
        var ctx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(ctx, new NoTempData());
        var state = provider.CreateProtector("IPRO.Web.Payments.StripeState.v1").Protect($"{agentId}|{DateTime.UtcNow.Ticks}");

        var back = Assert.IsType<RedirectToActionResult>(await controller.StripeCallback("ac_code_b23", state, null));
        Assert.Equal("Index", back.ActionName);
        Assert.Contains("Stripe could not be reached", (string)controller.TempData["Error"]!);
    }

    // ---- W04-14: the old Pay Now link passes the same check a new one does ------------------------------------------

    [Fact]
    public void An_old_pay_link_that_is_not_https_gives_no_pay_button()
    {
        var invoice = new ClientInvoice { DocumentNumber = "INV-2097-0001", Total = 120m, Currency = "CAD" };
        Assert.Empty(PaymentMethodLinks.OptionsFor(new List<AgentPaymentMethod>(), "http://pay.example.com/advisers/x", invoice));
        Assert.Empty(PaymentMethodLinks.OptionsFor(new List<AgentPaymentMethod>(), "javascript://example.com/%0Aalert(1)", invoice));

        var https = Assert.Single(PaymentMethodLinks.OptionsFor(new List<AgentPaymentMethod>(), "https://pay.example.com/advisers/x", invoice));
        Assert.StartsWith("https://pay.example.com/advisers/x", https.Url);
    }

    // ---- D02-15: Stripe money settles a payable invoice in its own currency -----------------------------------------

    [Fact]
    public async Task Money_in_another_currency_or_against_an_estimate_is_recorded_but_settles_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedStripeAdviserAsync(db, "acct_b23");
        var invoiceId = await SeedClientInvoiceAsync(db, agentId, 250m, ClientInvoiceDocumentType.Invoice);
        var estimateId = await SeedClientInvoiceAsync(db, agentId, 250m, ClientInvoiceDocumentType.Estimate);
        var now = DateTime.UtcNow;

        Assert.Equal(StripeWebhookOutcome.RecordedShort, await StripeWebhookSettlement.ApplyAsync(db, StripeEvent("evt_b23_usd", "acct_b23", invoiceId, 25000, "usd"), now));
        Assert.Equal(ClientInvoiceStatus.Sent, (await db.ClientInvoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId)).Status);

        Assert.Equal(StripeWebhookOutcome.RecordedShort, await StripeWebhookSettlement.ApplyAsync(db, StripeEvent("evt_b23_est", "acct_b23", estimateId, 25000, "cad"), now));
        Assert.Equal(ClientInvoiceStatus.Sent, (await db.ClientInvoices.AsNoTracking().SingleAsync(i => i.Id == estimateId)).Status);
        Assert.Equal(2, await db.ClientInvoicePayments.CountAsync());   // the money is still on the books

        // The invoice's own currency, in full: settled as before.
        Assert.Equal(StripeWebhookOutcome.Settled, await StripeWebhookSettlement.ApplyAsync(db, StripeEvent("evt_b23_cad", "acct_b23", invoiceId, 25000, "cad"), now));
        Assert.Equal(ClientInvoiceStatus.Paid, (await db.ClientInvoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId)).Status);
    }

    // ---- Decision 44 (B01-25): money PayPal gives back ----------------------------------------------------------------

    [Fact]
    public async Task A_refund_is_recorded_once_against_its_invoice_comes_off_revenue_and_changes_nothing_for_the_adviser()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        var seed = await SeedAsync(testDb, "I-B23REF00001", BillingStatus.Active);
        await AddInvoiceAsync(testDb, seed, "IPRO-2097-230010", 45.20m, DateTime.UtcNow.AddDays(-3), isPaid: true, transactionId: "8SA23010AA000010A");

        var payload = Refund("PAYMENT.SALE.REFUNDED", "WH-B23-0001", "RF23000000000001", "8SA23010AA000010A", "45.20");
        Assert.True(await DeliverAsync(testDb, payload));
        Assert.True(await DeliverAsync(testDb, payload));   // PayPal sends it again

        await using var db = testDb.CreateContext();
        var row = Assert.Single(await db.Set<PayPalSaleReversal>().AsNoTracking().ToListAsync());
        Assert.Equal(PayPalSaleReversal.RefundKind, row.Kind);
        Assert.Equal("RF23000000000001", row.PayPalReference);
        Assert.Equal("8SA23010AA000010A", row.PayPalSaleId);
        Assert.Equal(seed.AgentId, row.AgentUserId);
        Assert.Equal(45.20m, row.Amount);
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.InvoiceNumber == "IPRO-2097-230010");
        Assert.Equal(invoice.Id, row.InvoiceId);

        // Nothing automatic for the adviser: the invoice stays paid, the subscription Active.
        Assert.True(invoice.IsPaid);
        Assert.Equal(BillingStatus.Active, (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == seed.BillingId)).Status);

        // Out of revenue: one negative ledger row, and the dashboard's 30 days.
        var ledger = Assert.Single(await PayPalSaleReversals.LedgerEntriesAsync(db, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1)));
        Assert.Equal(CreditNotes.PayPalRefundKind, ledger.Kind);
        Assert.True(ledger.IsPayPalReturn);
        Assert.Equal(invoice.Id, ledger.InvoiceId);
        Assert.Equal(45.20m, await PayPalSaleReversals.ReturnedSinceAsync(db, DateTime.UtcNow.AddDays(-30)));
        Assert.Contains("Refunded at PayPal", (await PayPalSaleReversals.InvoiceMarksAsync(db, new List<int> { invoice.Id }))[invoice.Id]);

        // Needs attention until marked reviewed, once.
        Assert.Single(await PayPalSaleReversals.NeedingAttentionAsync(db));
        Assert.NotNull(await PayPalSaleReversals.MarkReviewedAsync(db, row.Id, "superadmin-b23", DateTime.UtcNow));
        Assert.Null(await PayPalSaleReversals.MarkReviewedAsync(db, row.Id, "superadmin-b23", DateTime.UtcNow));
        Assert.Empty(await PayPalSaleReversals.NeedingAttentionAsync(db));
        Assert.Single(await PayPalSaleReversals.LedgerEntriesAsync(db, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1)));   // still netted
    }

    [Fact]
    public async Task A_refund_a_credit_note_already_covers_is_not_netted_twice_or_listed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        var seed = await SeedAsync(testDb, "I-B23COV00001", BillingStatus.Active);
        await AddInvoiceAsync(testDb, seed, "IPRO-2097-230020", 45.20m, DateTime.UtcNow.AddDays(-3), isPaid: true, transactionId: "8SA23020AA000020A");
        await using (var db = testDb.CreateContext())
        {
            var rule = await db.BillingRules.AsNoTracking().FirstAsync();
            db.Add(new SubscriptionChange
            {
                AgentUserId = seed.AgentId, RequestedBillingRuleId = rule.Id, BillingId = seed.BillingId,
                ChangeType = SubscriptionChangeType.Cancel, Status = SubscriptionChangeStatus.Applied, EffectiveDate = DateTime.UtcNow,
                RefundStatus = RefundStatus.Refunded, RefundGrossAmount = 45.20m, RefundNetAmount = 45.20m,
                CreditNoteNumber = "CN-2097-0001", CreditNoteIssuedAt = DateTime.UtcNow, PayPalRefundId = "RF23000000000002"
            });
            await db.SaveChangesAsync();
        }

        Assert.True(await DeliverAsync(testDb, Refund("PAYMENT.SALE.REFUNDED", "WH-B23-0002", "RF23000000000002", "8SA23020AA000020A", "45.20")));

        await using var read = testDb.CreateContext();
        Assert.Empty(await PayPalSaleReversals.LedgerEntriesAsync(read, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1)));
        Assert.Empty(await PayPalSaleReversals.NeedingAttentionAsync(read));
        Assert.True(Assert.Single(await PayPalSaleReversals.ListAsync(read)).CoveredByCreditNote);
        // ReturnedSinceAsync counts every refund once, covered or not (the dashboard tile read it until batch 24, A01-25).
        Assert.Equal(45.20m, await PayPalSaleReversals.ReturnedSinceAsync(read, DateTime.UtcNow.AddDays(-30)));
    }

    [Fact]
    public async Task A_chargeback_comes_off_revenue_and_a_dispute_is_listed_but_moves_no_money()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        var seed = await SeedAsync(testDb, "I-B23REV00001", BillingStatus.Active);
        await AddInvoiceAsync(testDb, seed, "IPRO-2097-230030", 40.00m, DateTime.UtcNow.AddDays(-3), isPaid: true, transactionId: "8SA23030AA000030A");

        // A reversal's resource is the sale itself.
        Assert.True(await DeliverAsync(testDb, """
            {"id":"WH-B23-0003","event_type":"PAYMENT.SALE.REVERSED","resource_type":"sale",
             "resource":{"id":"8SA23030AA000030A","state":"reversed","billing_agreement_id":"I-B23REV00001",
                         "amount":{"total":"40.00","currency":"CAD"}}}
            """));
        Assert.True(await DeliverAsync(testDb, """
            {"id":"WH-B23-0004","event_type":"CUSTOMER.DISPUTE.CREATED","resource_type":"dispute",
             "resource":{"dispute_id":"PP-D-23000001","disputed_transactions":[{"seller_transaction_id":"8SA23030AA000030A"}],
                         "dispute_amount":{"value":"40.00","currency_code":"CAD"}}}
            """));
        // A v2 capture refund names its capture in the "up" link.
        Assert.True(await DeliverAsync(testDb, """
            {"id":"WH-B23-0005","event_type":"PAYMENT.CAPTURE.REFUNDED","resource_type":"refund",
             "resource":{"id":"RF23CAP000000005","amount":{"value":"10.00","currency_code":"CAD"},
                         "links":[{"rel":"self","href":"https://api.example.com/v2/payments/refunds/RF23CAP000000005"},
                                  {"rel":"up","href":"https://api.example.com/v2/payments/captures/CAP23000000005"}]}}
            """));

        await using var db = testDb.CreateContext();
        var rows = await db.Set<PayPalSaleReversal>().AsNoTracking().ToListAsync();
        Assert.Equal(3, rows.Count);
        var reversal = rows.Single(r => r.Kind == PayPalSaleReversal.ReversalKind);
        Assert.Equal("8SA23030AA000030A", reversal.PayPalSaleId);
        Assert.NotNull(reversal.InvoiceId);
        Assert.Equal("8SA23030AA000030A", rows.Single(r => r.Kind == PayPalSaleReversal.DisputeKind).PayPalSaleId);
        Assert.Equal("CAP23000000005", rows.Single(r => r.Kind == PayPalSaleReversal.RefundKind).PayPalSaleId);

        var ledger = await PayPalSaleReversals.LedgerEntriesAsync(db, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        Assert.Equal(2, ledger.Count);                                       // the dispute is not money yet
        Assert.Contains(ledger, e => e.Kind == CreditNotes.PayPalReversalKind && e.Gross == 40.00m);
        Assert.Equal(50.00m, await PayPalSaleReversals.ReturnedSinceAsync(db, DateTime.UtcNow.AddDays(-30)));
        Assert.Equal(3, (await PayPalSaleReversals.NeedingAttentionAsync(db)).Count);   // all three are listed
    }

    [Fact]
    public void Revenue_the_dashboard_and_Refunds_read_what_PayPal_gave_back()
    {
        var dashboard = Read(@"src\IPRO.Admin\Controllers\AdminDashboardController.cs");
        // 683 batch 24 (A01-25): the tile nets as Revenue does (credit notes, and the refunds no credit note covers).
        Assert.Contains("ViewBag.MonthRevenue   = await RevenueFigures.NetSinceAsync(_db, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);", dashboard);
        Assert.Contains("ViewBag.PayPalReturnsNeedingAttention = await PayPalSaleReversals.NeedingAttentionAsync(_db);", dashboard);
        Assert.Contains("Needs attention: PayPal refunds, chargebacks and disputes", Read(@"src\IPRO.Admin\Views\AdminDashboard\Index.cshtml"));

        var reports = Read(@"src\IPRO.Admin\Controllers\ReportsController.cs");
        Assert.Contains("creditNotes.AddRange((await PayPalSaleReversals.LedgerEntriesAsync(_uow.Context, wideFrom, wideEnd))", reports);

        var refunds = Read(@"src\IPRO.Admin\Controllers\RefundsController.cs").Replace("\r\n", "\n");
        Assert.Contains("[HttpPost, ValidateAntiForgeryToken]\n    public async Task<IActionResult> MarkPayPalReturnReviewed(int id)", refunds);
        var refundsView = Read(@"src\IPRO.Admin\Views\Refunds\Index.cshtml");
        Assert.Contains("asp-action=\"MarkPayPalReturnReviewed\"", refundsView);
        Assert.Contains("@Html.AntiForgeryToken()", refundsView);
    }

    // ---- TODO 724: BILLING.SUBSCRIPTION.RE-ACTIVATED -------------------------------------------------------------------

    [Fact]
    public async Task A_reactivated_notice_makes_a_suspended_subscription_active_and_leaves_ended_ones_alone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var suspended = await SeedAsync(testDb, "I-B23REA00001", BillingStatus.Failed);
        var cancelled = await SeedAsync(testDb, "I-B23REA00002", BillingStatus.Cancelled);

        Assert.True(await DeliverAsync(testDb, Subscription("BILLING.SUBSCRIPTION.RE-ACTIVATED", "I-B23REA00001")));
        Assert.True(await DeliverAsync(testDb, Subscription("BILLING.SUBSCRIPTION.RE-ACTIVATED", "I-B23REA00002")));

        await using var db = testDb.CreateContext();
        var back = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == suspended.BillingId);
        Assert.Equal(BillingStatus.Active, back.Status);
        Assert.Null(back.CancelledAt);
        Assert.Equal(BillingStatus.Cancelled, (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == cancelled.BillingId)).Status);
    }

    // Coordinator: the start-up step makes the table on a database EF did not make (staging, production), with the
    // unique (Kind, PayPalReference) that turns a racing resend into a duplicate-key error.
    [Fact]
    public async Task The_start_up_step_makes_the_reversals_table_with_its_unique_reference()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE `PayPalSaleReversals`");

        await StartupSchemaRepair.EnsureRevocationAndOptOutSchemaAsync(db);
        await StartupSchemaRepair.EnsureRevocationAndOptOutSchemaAsync(db);

        db.Add(new PayPalSaleReversal { Kind = PayPalSaleReversal.RefundKind, PayPalReference = "RF-B23-SCHEMA", PayPalSaleId = "SALE-B23", Amount = 12.34m });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(12.34m, (await db.Set<PayPalSaleReversal>().AsNoTracking().SingleAsync()).Amount);
        db.Add(new PayPalSaleReversal { Kind = PayPalSaleReversal.RefundKind, PayPalReference = "RF-B23-SCHEMA", PayPalSaleId = "SALE-B23", Amount = 12.34m });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    // ---- Review fixes (batch 23) ----------------------------------------------------------------------------------

    // C M1: the adviser subscribed again after the suspension; re-activating the old one made two Active subscriptions.
    [Fact]
    public async Task A_reactivated_notice_leaves_a_suspended_subscription_alone_when_a_newer_one_is_active()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var old = await SeedAsync(testDb, "I-B23REA00003", BillingStatus.Failed);
        int newerId, newerPackageId;
        await using (var db = testDb.CreateContext())
        {
            var newer = new BillingRule { PackageName = $"Pn-{Guid.NewGuid():N}"[..20], MonthlyPrice = 80m };
            db.Add(newer);
            await db.SaveChangesAsync();
            var billing = new EBilling
            {
                AgentUserId = old.AgentId, BillingRuleId = newer.Id, PayPalSubscriptionId = "I-B23REA00004", Amount = 80m,
                Status = BillingStatus.Active, Period = BillingPeriod.Monthly, StartDate = DateTime.UtcNow.AddDays(-2)
            };
            db.Add(billing);
            await db.SaveChangesAsync();
            await db.AgentUsers.Where(a => a.Id == old.AgentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.PackageId, newer.Id));
            newerId = billing.Id;
            newerPackageId = newer.Id;
        }

        Assert.True(await DeliverAsync(testDb, Subscription("BILLING.SUBSCRIPTION.RE-ACTIVATED", "I-B23REA00003")));

        await using var check = testDb.CreateContext();
        Assert.Equal(BillingStatus.Failed, (await check.Billings.AsNoTracking().SingleAsync(b => b.Id == old.BillingId)).Status);
        Assert.Equal(BillingStatus.Active, (await check.Billings.AsNoTracking().SingleAsync(b => b.Id == newerId)).Status);
        Assert.Equal(newerPackageId, (await check.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == old.AgentId)).PackageId);
    }

    // C M2: a chargeback the owner contested and won came off revenue for ever.
    [Fact]
    public async Task A_chargeback_marked_as_won_back_returns_to_revenue_and_a_refund_cannot_be()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        var seed = await SeedAsync(testDb, "I-B23WON00001", BillingStatus.Active);
        await AddInvoiceAsync(testDb, seed, "IPRO-2097-230040", 40.00m, DateTime.UtcNow.AddDays(-3), isPaid: true, transactionId: "8SA23040AA000040A");
        Assert.True(await DeliverAsync(testDb, Refund("PAYMENT.SALE.REVERSED", "WH-B23-0040", "RV23000000000040", "8SA23040AA000040A", "-40.00")));
        Assert.True(await DeliverAsync(testDb, Refund("PAYMENT.SALE.REFUNDED", "WH-B23-0041", "RF23000000000041", "8SA23040AA000040A", "5.00")));

        await using var db = testDb.CreateContext();
        var chargeback = await db.Set<PayPalSaleReversal>().AsNoTracking().SingleAsync(r => r.Kind == PayPalSaleReversal.ReversalKind);
        var refund = await db.Set<PayPalSaleReversal>().AsNoTracking().SingleAsync(r => r.Kind == PayPalSaleReversal.RefundKind);
        Assert.Equal(45.00m, await PayPalSaleReversals.ReturnedSinceAsync(db, DateTime.UtcNow.AddDays(-30)));

        var won = await PayPalSaleReversals.MarkFundsReturnedAsync(db, chargeback.Id, "superadmin-b23", DateTime.UtcNow);
        Assert.NotNull(won!.FundsReturnedAt);
        Assert.Null(await PayPalSaleReversals.MarkFundsReturnedAsync(db, chargeback.Id, "superadmin-b23", DateTime.UtcNow));   // once
        Assert.Null(await PayPalSaleReversals.MarkFundsReturnedAsync(db, refund.Id, "superadmin-b23", DateTime.UtcNow));      // not a refund

        // Only the refund still comes off: the ledger, the dashboard, and Needs attention.
        var ledger = Assert.Single(await PayPalSaleReversals.LedgerEntriesAsync(db, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1)));
        Assert.Equal(CreditNotes.PayPalRefundKind, ledger.Kind);
        Assert.Equal(5.00m, await PayPalSaleReversals.ReturnedSinceAsync(db, DateTime.UtcNow.AddDays(-30)));
        Assert.Equal(refund.Id, Assert.Single(await PayPalSaleReversals.NeedingAttentionAsync(db)).Row.Id);

        var refunds = Read(@"src\IPRO.Admin\Controllers\RefundsController.cs").Replace("\r\n", "\n");
        Assert.Contains("[HttpPost, ValidateAntiForgeryToken]\n    public async Task<IActionResult> MarkPayPalFundsReturned(int id)", refunds);
        Assert.Contains("asp-action=\"MarkPayPalFundsReturned\"", Read(@"src\IPRO.Admin\Views\Refunds\Index.cshtml"));
        // Gate fix: the question is asked by the shared js-confirm-submit (an inline onsubmit is dropped by CSP), and the
        // reversal rows are money records kept with the invoices when an adviser is erased.
        Assert.Contains("js-confirm-submit\" data-confirm-message=\"PayPal returned this money to iPro", Read(@"src\IPRO.Admin\Views\Refunds\Index.cshtml"));
        var eraser = Read(@"src\IPRO.DataAccess\AgentDataEraser.cs");
        Assert.True(eraser.IndexOf("(\"PayPalSaleReversals\",", StringComparison.Ordinal) > eraser.IndexOf("FinancialMap =", StringComparison.Ordinal));
    }

    // C M3: PayPal's own PAYMENT.SALE.REVERSED body: the resource is the reversal (a refund object), with no sale id,
    // and parent_payment is the payment. The sale is read from PayPal, and the row lands on its invoice.
    [Fact]
    public async Task A_reversal_shaped_as_PayPal_sends_it_is_linked_to_its_invoice_through_PayPal()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        var seed = await SeedAsync(testDb, "I-B23PPR00001", BillingStatus.Active);
        await AddInvoiceAsync(testDb, seed, "IPRO-2097-230050", 40.00m, DateTime.UtcNow.AddDays(-3), isPaid: true, transactionId: "8SA23050AA000050A");
        var payPal = new RefundsPayPal(new Dictionary<string, string> { ["77B23REV0000050"] = "8SA23050AA000050A" });

        Assert.True(await DeliverWithPayPalAsync(testDb, PayPalReversal("WH-B23-0050", "77B23REV0000050", "PAY-B23EXAMPLE50"), payPal));
        // PayPal does not know this one: recorded, not linked, as before.
        Assert.True(await DeliverWithPayPalAsync(testDb, PayPalReversal("WH-B23-0051", "77B23REV0000051", "PAY-B23EXAMPLE51"), payPal));

        await using var db = testDb.CreateContext();
        var linked = await db.Set<PayPalSaleReversal>().AsNoTracking().SingleAsync(r => r.PayPalReference == "77B23REV0000050");
        Assert.Equal(PayPalSaleReversal.ReversalKind, linked.Kind);
        Assert.Equal("8SA23050AA000050A", linked.PayPalSaleId);
        Assert.Equal(seed.AgentId, linked.AgentUserId);
        Assert.Equal((await db.Invoices.AsNoTracking().SingleAsync(i => i.InvoiceNumber == "IPRO-2097-230050")).Id, linked.InvoiceId);
        Assert.Equal(40.00m, linked.Amount);
        var unlinked = await db.Set<PayPalSaleReversal>().AsNoTracking().SingleAsync(r => r.PayPalReference == "77B23REV0000051");
        Assert.Equal(string.Empty, unlinked.PayPalSaleId);
        Assert.Null(unlinked.InvoiceId);
        Assert.Equal(new[] { "77B23REV0000050", "77B23REV0000051" }, payPal.RefundsAsked.OrderBy(x => x).ToArray());

        // A link with rel "sale" names the sale whatever its address; parent_payment is never taken for it.
        using var document = JsonDocument.Parse("""
            {"id":"WH-B23-0052","event_type":"PAYMENT.SALE.REFUNDED","resource_type":"refund",
             "resource":{"id":"RF23000000000052","parent_payment":"PAY-B23EXAMPLE52","amount":{"total":"3.00","currency":"CAD"},
                         "links":[{"rel":"sale","href":"https://api.example.com/v1/payments/x/SALE23000000052"},
                                  {"rel":"parent_payment","href":"https://api.example.com/v1/payments/payment/PAY-B23EXAMPLE52"}]}}
            """);
        var notice = PayPalSaleReversals.Read("PAYMENT.SALE.REFUNDED", document.RootElement, document.RootElement.GetProperty("resource"))!;
        Assert.Equal("SALE23000000052", notice.SaleId);
    }

    // C L1: the owner marked a reward refunded with the sale's id instead of PayPal's refund id; the PayPal refund row
    // came off revenue as well as the reward's credit note.
    [Fact]
    public async Task A_reward_refund_is_covered_by_its_sale_and_amount_as_a_cancellation_refund_is()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        var seed = await SeedAsync(testDb, "I-B23RWD00001", BillingStatus.Active);
        await AddInvoiceAsync(testDb, seed, "IPRO-2097-230060", 45.20m, DateTime.UtcNow.AddDays(-20), isPaid: true, transactionId: "8SA23060AA000060A");
        await using (var db = testDb.CreateContext())
        {
            db.Referrals.Add(new Referral
            {
                AgentUserId = seed.AgentId, FriendAgentUserId = 990000 + Random.Shared.Next(1, 9999), Code = "B23-RWD",
                FriendName = "Sam Friend", RewardAmount = 20m, Stage = ReferralStages.Paid, SignedUpAt = DateTime.UtcNow.AddDays(-60),
                EarnedAt = DateTime.UtcNow.AddDays(-5), RewardNet = 20m, RewardTax = 0m, RewardGross = 20m, RewardTaxRate = 0m,
                RefundPlan = "8SA23060AA000060A=20.00", CreditNoteNumber = "CN-2097-0060", PaidAt = DateTime.UtcNow,
                RefundTransactionId = "8SA23060AA000060A"   // the sale's id, typed where PayPal's refund id belongs
            });
            await db.SaveChangesAsync();
        }

        Assert.True(await DeliverAsync(testDb, Refund("PAYMENT.SALE.REFUNDED", "WH-B23-0060", "RF23000000000060", "8SA23060AA000060A", "20.00")));

        await using var read = testDb.CreateContext();
        Assert.Empty(await PayPalSaleReversals.LedgerEntriesAsync(read, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1)));
        Assert.Empty(await PayPalSaleReversals.NeedingAttentionAsync(read));
        Assert.True(Assert.Single(await PayPalSaleReversals.ListAsync(read)).CoveredByCreditNote);
    }

    // C L3, C L4: the remittance lines leave out PayPal refunds without a credit note, and say so; the dashboard says
    // what a dispute does.
    [Fact]
    public void Tax_by_region_needs_a_credit_note_and_the_dashboard_says_a_dispute_is_not_taken_out()
    {
        var reports = Read(@"src\IPRO.Admin\Controllers\ReportsController.cs");
        Assert.Contains(".Where(c => c.Tax > 0 && !c.IsPayPalReturn)", reports);
        Assert.Contains("A refund or chargeback PayPal reported without a credit note is not taken off the tax here: issue a credit note for it to adjust the tax.",
            Read(@"src\IPRO.Admin\Views\Reports\Revenue.cshtml"));
        var dashboard = Read(@"src\IPRO.Admin\Views\AdminDashboard\Index.cshtml");
        Assert.Contains("a dispute is listed but not taken out until PayPal moves the money", dashboard);
        Assert.DoesNotContain(">Taken out of revenue. Nothing was changed for the adviser.<", dashboard);
    }

    // C L5: a currency longer than the column's 3 letters failed the insert, and PayPal sent the notice again for days.
    [Fact]
    public async Task A_currency_that_is_not_three_letters_is_recorded_as_CAD()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        Assert.True(await DeliverAsync(testDb, """
            {"id":"WH-B23-0070","event_type":"PAYMENT.SALE.REFUNDED","resource_type":"refund",
             "resource":{"id":"RF23000000000070","sale_id":"8SA23070AA000070A","amount":{"total":"7.00","currency":"CANADIAN"}}}
            """));
        Assert.True(await DeliverAsync(testDb, """
            {"id":"WH-B23-0071","event_type":"PAYMENT.SALE.REFUNDED","resource_type":"refund",
             "resource":{"id":"RF23000000000071","sale_id":"8SA23070AA000070A","amount":{"total":"7.00","currency":"usd"}}}
            """));
        await using var db = testDb.CreateContext();
        Assert.Equal("CAD", (await db.Set<PayPalSaleReversal>().AsNoTracking().SingleAsync(r => r.PayPalReference == "RF23000000000070")).Currency);
        Assert.Equal("USD", (await db.Set<PayPalSaleReversal>().AsNoTracking().SingleAsync(r => r.PayPalReference == "RF23000000000071")).Currency);
    }

    // -- helpers -----------------------------------------------------------------------------------------------------

    // PayPal's PAYMENT.SALE.REVERSED as its documentation shows it: the resource is the reversal, a refund object.
    private static string PayPalReversal(string eventId, string reversalId, string paymentId) => $$$$"""
        {"id":"{{{{eventId}}}}","event_type":"PAYMENT.SALE.REVERSED","resource_type":"refund","summary":"A $40.00 CAD sale payment was reversed.",
         "resource":{"id":"{{{{reversalId}}}}","state":"completed","amount":{"total":"-40.00","currency":"CAD"},
                     "parent_payment":"{{{{paymentId}}}}","create_time":"2026-12-01T10:00:00Z","update_time":"2026-12-01T10:00:00Z",
                     "links":[{"href":"https://api.example.com/v1/payments/refund/{{{{reversalId}}}}","rel":"self","method":"GET"},
                              {"href":"https://api.example.com/v1/payments/payment/{{{{paymentId}}}}","rel":"parent_payment","method":"GET"}]}}
        """;

    private static async Task<bool> DeliverWithPayPalAsync(TestDatabase testDb, string payload, IHttpClientFactory http)
    {
        await using var db = testDb.CreateContext();
        using var document = JsonDocument.Parse(payload);
        var eventType = document.RootElement.GetProperty("event_type").GetString() ?? string.Empty;
        var service = new PayPalBillingService(new UnitOfWork(db), db, http, new TestEmailRecorder(),
            Options.Create(new PayPalSettings { ClientId = "test-client", ClientSecret = "test-secret" }),
            new ConfigurationBuilder().Build(), NullLogger<PayPalBillingService>.Instance);
        return await service.HandleVerifiedWebhookAsync(eventType, document, 0m);
    }

    // PayPal answering a token, and GET /v1/payments/refund/{id} with the refund's sale_id for the ids it knows (404 else).
    private sealed class RefundsPayPal : IHttpClientFactory
    {
        private readonly Dictionary<string, string> _saleOfRefund;
        public RefundsPayPal(Dictionary<string, string> saleOfRefund) => _saleOfRefund = saleOfRefund;
        public List<string> RefundsAsked { get; } = new();
        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler : HttpMessageHandler
        {
            private readonly RefundsPayPal _owner;
            public Handler(RefundsPayPal owner) => _owner = owner;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url.Contains("/v1/oauth2/token"))
                    return Task.FromResult(Json(System.Net.HttpStatusCode.OK, "{\"access_token\":\"token-b23\",\"expires_in\":32400}"));
                const string marker = "/v1/payments/refund/";
                var at = url.IndexOf(marker, StringComparison.Ordinal);
                if (request.Method == HttpMethod.Get && at >= 0)
                {
                    var id = url[(at + marker.Length)..];
                    lock (_owner.RefundsAsked) _owner.RefundsAsked.Add(id);
                    if (_owner._saleOfRefund.TryGetValue(id, out var sale))
                        return Task.FromResult(Json(System.Net.HttpStatusCode.OK,
                            $"{{\"id\":\"{id}\",\"state\":\"completed\",\"amount\":{{\"total\":\"-40.00\",\"currency\":\"CAD\"}},\"sale_id\":\"{sale}\",\"parent_payment\":\"PAY-B23EXAMPLE50\"}}"));
                }
                return Task.FromResult(Json(System.Net.HttpStatusCode.NotFound, "{\"name\":\"INVALID_RESOURCE_ID\"}"));
            }

            private static HttpResponseMessage Json(System.Net.HttpStatusCode status, string body) =>
                new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }


    private static string Refund(string eventType, string eventId, string refundId, string saleId, string total) => $$$$"""
        {"id":"{{{{eventId}}}}","event_type":"{{{{eventType}}}}","resource_type":"refund",
         "resource":{"id":"{{{{refundId}}}}","state":"completed","sale_id":"{{{{saleId}}}}","parent_payment":"PAYID-B23EXAMPLE",
                     "amount":{"total":"{{{{total}}}}","currency":"CAD"}}}
        """;

    private static string Subscription(string eventType, string subscriptionId) => $$$$"""
        {"id":"WH-{{{{subscriptionId}}}}","event_type":"{{{{eventType}}}}","resource_type":"subscription",
         "resource":{"id":"{{{{subscriptionId}}}}","status":"ACTIVE"}}
        """;

    private static async Task<bool> DeliverAsync(TestDatabase testDb, string payload)
    {
        await using var db = testDb.CreateContext();
        using var document = JsonDocument.Parse(payload);
        var eventType = document.RootElement.GetProperty("event_type").GetString() ?? string.Empty;
        return await NewService(db).HandleVerifiedWebhookAsync(eventType, document, 0m);
    }

    private sealed record Seed(int AgentId, int BillingId);

    private static async Task<Seed> SeedAsync(TestDatabase testDb, string subscriptionId, BillingStatus status)
    {
        await using var db = testDb.CreateContext();
        var rule = new BillingRule { PackageName = $"Pk-{Guid.NewGuid():N}"[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"b23-{Guid.NewGuid():N}"[..20],
            Email = $"b23-{Guid.NewGuid():N}"[..12] + "@example.com",
            FirstName = "Test",
            LastName = "Adviser",
            DomainName = $"b23-{Guid.NewGuid():N}"[..24],
            PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var billing = new EBilling
        {
            AgentUserId = agent.Id,
            BillingRuleId = rule.Id,
            PayPalSubscriptionId = subscriptionId,
            Amount = 40m,
            Status = status,
            Period = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow.AddMonths(-1),
            CancelledAt = status == BillingStatus.Active ? null : DateTime.UtcNow.AddDays(-1)
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        return new Seed(agent.Id, billing.Id);
    }

    private static Invoice NewInvoice(Seed seed, string number, decimal total, DateTime issuedAt, bool isPaid, string transactionId) => new()
    {
        AgentUserId = seed.AgentId,
        BillingId = seed.BillingId,
        InvoiceNumber = number,
        SubTotal = total,
        TaxAmount = 0m,
        TaxRate = 0m,
        TaxRegion = "No tax",
        Total = total,
        Currency = "CAD",
        PayPalTransactionId = transactionId,
        IssuedAt = issuedAt,
        IsPaid = isPaid
    };

    private static async Task AddInvoiceAsync(TestDatabase testDb, Seed seed, string number, decimal total, DateTime issuedAt, bool isPaid, string transactionId)
    {
        await using var db = testDb.CreateContext();
        db.Add(NewInvoice(seed, number, total, issuedAt, isPaid, transactionId));
        await db.SaveChangesAsync();
    }

    private static PayPalBillingService NewService(IPRODbContext db) => new(
        new UnitOfWork(db), db, new NoNetwork(), new TestEmailRecorder(),
        Options.Create(new PayPalSettings()),
        new ConfigurationBuilder().Build(),
        NullLogger<PayPalBillingService>.Instance);

    private static string StripeEvent(string id, string account, int invoiceId, long amountTotal, string currency) =>
        $"{{\"id\":\"{id}\",\"object\":\"event\",\"account\":\"{account}\",\"type\":\"checkout.session.completed\",\"livemode\":false," +
        $"\"data\":{{\"object\":{{\"id\":\"cs_{id}\",\"object\":\"checkout.session\",\"payment_status\":\"paid\"," +
        $"\"amount_total\":{amountTotal},\"currency\":\"{currency}\",\"payment_intent\":\"pi_{id}\"," +
        $"\"metadata\":{{\"{StripeWebhookSettlement.InvoiceMetadataKey}\":\"{invoiceId}\"}}}}}}}}";

    private static async Task<int> SeedStripeAdviserAsync(IPRODbContext db, string accountId)
    {
        var agent = new AgentUser
        {
            UserName = $"b23s-{Guid.NewGuid():N}"[..20],
            Email = $"b23s-{Guid.NewGuid():N}"[..12] + "@example.com",
            FirstName = "Stripe", LastName = "Adviser",
            DomainName = $"b23s-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario"
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.AgentPaymentConnections.Add(new AgentPaymentConnection
        {
            AgentUserId = agent.Id, Provider = PaymentProviders.Stripe, ExternalAccountId = accountId, DisplayName = "Example Planning", IsActive = true
        });
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<int> SeedClientInvoiceAsync(IPRODbContext db, int agentId, decimal total, ClientInvoiceDocumentType type)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Cli", LastName = "Ent", Email = $"{Guid.NewGuid():N}@example.com" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var invoice = new ClientInvoice
        {
            AgentUserId = agentId, ClientId = client.Id,
            DocumentType = type, Status = ClientInvoiceStatus.Sent,
            DocumentNumber = $"S-{Guid.NewGuid():N}"[..20], Total = total, Currency = "CAD",
            ViewToken = Guid.NewGuid().ToString("N"),
            IssueDate = DateTime.UtcNow.Date.AddDays(-7),
            DueDate = DateTime.UtcNow.Date.AddDays(23),
            SentAt = DateTime.UtcNow.AddDays(-7)
        };
        db.ClientInvoices.Add(invoice);
        await db.SaveChangesAsync();
        return invoice.Id;
    }

    // A stand-in for the billing service that only records what the webhook action passed on, and refuses it (as an
    // unsigned body is refused).
    public class RecordingBilling : DispatchProxy
    {
        public string? EventType { get; private set; }
        public decimal Amount { get; private set; } = -1m;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IBillingService.HandleWebhookAsync))
            {
                EventType = (string?)args![0];
                Amount = (decimal)args[3]!;
                return Task.FromResult(false);
            }
            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    private sealed class UnreachableStripe : IStripeConnectService
    {
        public bool IsConfigured => true;
        public string BuildAuthorizationUrl(string redirectUri, string state) => StripeConnectService.AuthorizationUrl("ca_test", redirectUri, state);
        public Task<StripeConnectedAccount> ExchangeCodeAsync(string code) => throw new HttpRequestException("Stripe timed out (test).");
        public Task DeauthorizeAsync(string accountId) => Task.CompletedTask;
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

    private sealed class NoTempData : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class NoNetwork : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var path = Path.Combine(dir!, relative);
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }
}
