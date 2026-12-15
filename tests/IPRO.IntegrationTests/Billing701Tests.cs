using System;
using System.Linq;
using System.Net.Http;
using System.Collections.Generic;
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
using EInvoice = IPRO.Entities.Invoice;

namespace IPRO.IntegrationTests;

// TODO 701 (3): an adviser with time already paid for (here the long credit of a convert-downgrade they cancelled)
// subscribes again, annually. The new subscription starts when that time runs out; PayPal takes only its setup fee at
// approval. Cancelled before it starts, no year was ever paid on it, so there is no year to refund.
public class Billing701Tests
{
    private const decimal Annual = 600m;

    [Theory]
    [InlineData(true)]    // only the setup fee was paid: the year never was
    [InlineData(false)]   // control: the year itself was paid, and the unused months are refunded as before
    public async Task Cancelling_an_annual_re_subscription_before_it_starts_refunds_no_year_that_was_never_paid(bool onlyTheSetupFeeWasPaid)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await Lock583.SeedAgentAsync(testDb, "b701", "b701@example.test");
        var rule = new BillingRule { PackageName = "Gold", MonthlyPrice = 60m, AnnualPrice = Annual, SetupFee = 199m, IsActive = true };
        db.Add(rule);
        await db.SaveChangesAsync();
        var ruleId = rule.Id;
        var now = DateTime.UtcNow;
        var start = now.Date.AddMonths(8).AddHours(12);

        var old = await BillingAsync(db, agentId, ruleId, "I-701-OLD", BillingStatus.Cancelled, now.AddDays(-60), paidThroughAt: start);
        await InvoiceAsync(db, agentId, old.Id, "SALE-701-OLD", now.AddDays(-60), ("Gold Annual recurring subscription", 1200m));
        var again = await BillingAsync(db, agentId, ruleId, "I-701-NEW", BillingStatus.Active, now.AddDays(-1), nextBillingDate: start);
        await InvoiceAsync(db, agentId, again.Id, "SALE-701-NEW", now.AddDays(-1),
            onlyTheSetupFeeWasPaid ? ("Gold one-time setup fee", 199m) : ("Gold Annual recurring subscription", Annual));
        db.ChangeTracker.Clear();

        var tracked = await db.Billings.SingleAsync(b => b.Id == again.Id);
        await Service(db).ApplyCancellationOutcomeAsync(tracked, BillingStatus.Cancelled, start, "701 test");
        db.ChangeTracker.Clear();

        var change = await db.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.BillingId == again.Id && c.ChangeType == SubscriptionChangeType.Cancel);
        if (onlyTheSetupFeeWasPaid)
        {
            Assert.Equal((0m, RefundStatus.None), (change.RefundGrossAmount, change.RefundStatus));
            // Access runs to the end of the time already paid for, not to the end of "this month".
            var until = (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == again.Id)).PaidThroughAt;
            Assert.True(Math.Abs((until!.Value - start).TotalSeconds) < 2, $"expected {start:O}, was {until:O}");
        }
        else
        {
            Assert.True(change.RefundNetAmount > 0m);
            Assert.Equal(RefundStatus.Pending, change.RefundStatus);
        }
    }

    // 701 (6): the billing banner is drawn on every page of the portal. Drawing it must not carry out a plan change that
    // is due (that cancels the subscription at PayPal); the hourly job does.
    [Fact]
    public async Task Drawing_the_billing_banner_leaves_a_due_plan_change_to_the_hourly_job()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await Lock583.SeedAgentAsync(testDb, "b701b", "b701b@example.test");
        var gold = new BillingRule { PackageName = "Gold", MonthlyPrice = 60m, AnnualPrice = Annual, IsActive = true };
        var silver = new BillingRule { PackageName = "Silver", MonthlyPrice = 40m, AnnualPrice = 400m, IsActive = true };
        db.AddRange(gold, silver);
        await db.SaveChangesAsync();
        var now = DateTime.UtcNow;
        var billing = await BillingAsync(db, agentId, gold.Id, "", BillingStatus.Active, now.AddYears(-1), nextBillingDate: now.AddHours(1));
        db.Add(new SubscriptionChange
        {
            AgentUserId = agentId, CurrentBillingRuleId = gold.Id, RequestedBillingRuleId = silver.Id, BillingId = billing.Id,
            ChangeType = SubscriptionChangeType.Downgrade, Status = SubscriptionChangeStatus.Pending, Period = BillingPeriod.Annually, EffectiveDate = now.AddHours(1)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Null(await Service(db).GetBillingIssueAsync(agentId));
        db.ChangeTracker.Clear();
        Assert.Equal(SubscriptionChangeStatus.Pending, (await db.SubscriptionChanges.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(BillingStatus.Active, (await db.Billings.AsNoTracking().SingleAsync()).Status);
        Assert.DoesNotContain("GetActiveSubscriptionAsync(", Lock583.Read(@"src\IPRO.Web\Controllers\DashboardController.cs"));

        // Control: the billing service's own read, which the Billing page uses, does carry it out.
        Assert.Null(await Service(db).GetActiveSubscriptionAsync(agentId));
        db.ChangeTracker.Clear();
        Assert.Equal(SubscriptionChangeStatus.Applied, (await db.SubscriptionChanges.AsNoTracking().FirstAsync(c => c.ChangeType == SubscriptionChangeType.Downgrade)).Status);
    }

    private static async Task<EBilling> BillingAsync(IPRODbContext db, int agentId, int ruleId, string subscriptionId, BillingStatus status, DateTime startedAt,
        DateTime? nextBillingDate = null, DateTime? paidThroughAt = null)
    {
        var billing = new EBilling
        {
            AgentUserId = agentId, BillingRuleId = ruleId, PayPalSubscriptionId = subscriptionId, Amount = Annual, Currency = "CAD", Status = status,
            Period = BillingPeriod.Annually, StartDate = startedAt, CreatedAt = startedAt, NextBillingDate = nextBillingDate, PaidThroughAt = paidThroughAt,
            CancelledAt = status == BillingStatus.Cancelled ? startedAt.AddDays(5) : null
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        return billing;
    }

    private static async Task InvoiceAsync(IPRODbContext db, int agentId, int billingId, string sale, DateTime issuedAt, (string Description, decimal Amount) line)
    {
        var tax = Math.Round(line.Amount * 0.13m, 2);
        var invoice = new EInvoice
        {
            AgentUserId = agentId, BillingId = billingId, InvoiceNumber = sale, SubTotal = line.Amount, TaxAmount = tax, TaxRate = 0.13m,
            TaxRegion = "ON HST", Total = line.Amount + tax, Currency = "CAD", IssuedAt = issuedAt, IsPaid = true, PayPalTransactionId = sale
        };
        db.Add(invoice);
        await db.SaveChangesAsync();
        db.Add(new InvoiceLineItem { InvoiceId = invoice.Id, Description = line.Description, Amount = line.Amount, SortOrder = 0 });
        db.Add(new InvoiceLineItem { InvoiceId = invoice.Id, Description = "ON HST", Amount = tax, SortOrder = 1 });
        await db.SaveChangesAsync();
    }

    private static PayPalBillingService Service(IPRODbContext db) => new(
        new UnitOfWork(db), db, new NoNetwork(), new NoEmail(), Options.Create(new PayPalSettings()),
        new ConfigurationBuilder().Build(), NullLogger<PayPalBillingService>.Instance);

    private sealed class NoNetwork : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no network in this test");
    }

    private sealed class NoEmail : IEmailService
    {
        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            Task.FromResult(true);
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            Task.FromResult(EmailSendResult.Sent());
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }
}
