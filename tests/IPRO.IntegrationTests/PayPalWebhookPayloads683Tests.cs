using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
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

// 683 (audit 2026-11-26, B01-11). PayPal's notices, in the shape PayPal sends them, through everything after the
// signature check (PayPalBillingService.HandleVerifiedWebhookAsync), against a real test database. Before, the tests
// called the handlers with ids they made up, so a mistake in WHERE an id is read from (the subscription, the
// transaction, the amount, which handler an event goes to) could pass every test and only show in production.
//
// The bodies follow PayPal's v1 sale object (PAYMENT.SALE.COMPLETED: resource_type "sale", the subscription in
// resource.billing_agreement_id, the sale in resource.id, the amount as a string in resource.amount.total) and its
// subscription object (BILLING.SUBSCRIPTION.*: resource_type "subscription", the subscription in resource.id, no
// amount object). Every id and amount is invented. Each event type the switch handles has its own test.
public class PayPalWebhookPayloads683Tests
{
    // ------------------------------------------------------------------------------ PAYMENT.SALE.COMPLETED --

    [Fact]
    public async Task A_sale_settles_the_invoice_of_the_subscription_named_in_billing_agreement_id_and_records_the_sale_id()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        var seed = await SeedAsync(testDb, "I-SALE0001AB", BillingStatus.Active);
        await AddInvoiceAsync(testDb, seed, "IPRO-2097-000001", 45.20m, DateTime.UtcNow.AddDays(-2));

        Assert.True(await DeliverAsync(testDb, Sale("8SA11111AA111111A", "I-SALE0001AB", "45.20")));

        await using var db = testDb.CreateContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.BillingId == seed.BillingId);
        Assert.True(invoice.IsPaid);                                       // found the subscription: billing_agreement_id
        Assert.Equal("8SA11111AA111111A", invoice.PayPalTransactionId);    // the sale's own id: resource.id
    }

    [Fact]
    public async Task A_sale_amount_in_PayPals_string_form_picks_the_invoice_for_that_amount_not_the_oldest()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        var seed = await SeedAsync(testDb, "I-SALE0002AB", BillingStatus.Active);
        // An older, larger unpaid invoice beside the one this sale is for. With the amount lost (read as 0), the
        // oldest unpaid invoice would be the one marked paid.
        await AddInvoiceAsync(testDb, seed, "IPRO-2097-000002", 100.00m, DateTime.UtcNow.AddDays(-5));
        await AddInvoiceAsync(testDb, seed, "IPRO-2097-000003", 45.20m, DateTime.UtcNow.AddDays(-2));

        var payload = Sale("8SA22222BB222222B", "I-SALE0002AB", "45.20");
        using (var parsed = JsonDocument.Parse(payload))
        {
            Assert.Equal(JsonValueKind.String, parsed.RootElement.GetProperty("resource").GetProperty("amount").GetProperty("total").ValueKind);
            Assert.Equal(45.20m, ControllerAmount(parsed.RootElement));
        }
        Assert.True(await DeliverAsync(testDb, payload));

        await using var db = testDb.CreateContext();
        var small = await db.Invoices.AsNoTracking().SingleAsync(i => i.InvoiceNumber == "IPRO-2097-000003");
        var large = await db.Invoices.AsNoTracking().SingleAsync(i => i.InvoiceNumber == "IPRO-2097-000002");
        Assert.True(small.IsPaid);
        Assert.Equal("8SA22222BB222222B", small.PayPalTransactionId);
        Assert.False(large.IsPaid);
    }

    [Fact]
    public async Task The_same_sale_notice_delivered_twice_has_one_effect()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        var seed = await SeedAsync(testDb, "I-SALE0003AB", BillingStatus.Active);
        // Older than the six-hour activation window on purpose: only the sale id can tell the second delivery apart.
        await AddInvoiceAsync(testDb, seed, "IPRO-2097-000004", 45.20m, DateTime.UtcNow.AddDays(-2));

        var payload = Sale("8SA33333CC333333C", "I-SALE0003AB", "45.20");
        Assert.True(await DeliverAsync(testDb, payload));
        Assert.True(await DeliverAsync(testDb, payload));   // PayPal sends it again

        await using var db = testDb.CreateContext();
        var invoices = await db.Invoices.AsNoTracking().Where(i => i.BillingId == seed.BillingId).ToListAsync();
        var invoice = Assert.Single(invoices);              // no second paid invoice for the same money
        Assert.True(invoice.IsPaid);
        Assert.Equal("8SA33333CC333333C", invoice.PayPalTransactionId);   // recorded once
    }

    // ---------------------------------------------------------------------- BILLING.SUBSCRIPTION.ACTIVATED --

    [Fact]
    public async Task An_activated_notice_activates_the_checkout_named_in_the_subscription_resources_id()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-ACT00001AB", BillingStatus.Pending);

        Assert.True(await DeliverAsync(testDb, Subscription("BILLING.SUBSCRIPTION.ACTIVATED", "I-ACT00001AB", "ACTIVE")));

        await using var db = testDb.CreateContext();
        var billing = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == seed.BillingId);
        Assert.Equal(BillingStatus.Active, billing.Status);
        Assert.NotNull(billing.NextBillingDate);
    }

    // ---------------------------------------------------------------------- BILLING.SUBSCRIPTION.CANCELLED --

    [Fact]
    public async Task A_cancelled_notice_cancels_the_subscription_with_its_paid_through_date()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedPaidAnnualAsync(testDb, "I-CAN00001AB");

        Assert.True(await DeliverAsync(testDb, Subscription("BILLING.SUBSCRIPTION.CANCELLED", "I-CAN00001AB", "CANCELLED")));

        await using var db = testDb.CreateContext();
        var billing = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == seed.BillingId);
        Assert.Equal(BillingStatus.Cancelled, billing.Status);
        Assert.NotNull(billing.PaidThroughAt);
        Assert.Single(await db.SubscriptionChanges.AsNoTracking()
            .Where(c => c.AgentUserId == seed.AgentId && c.ChangeType == SubscriptionChangeType.Cancel).ToListAsync());
    }

    // ---------------------------------------------------------------------- BILLING.SUBSCRIPTION.SUSPENDED --

    [Fact]
    public async Task A_suspended_notice_marks_the_subscription_failed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-SUS00001AB", BillingStatus.Active);

        Assert.True(await DeliverAsync(testDb, Subscription("BILLING.SUBSCRIPTION.SUSPENDED", "I-SUS00001AB", "SUSPENDED")));

        await using var db = testDb.CreateContext();
        var billing = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == seed.BillingId);
        Assert.Equal(BillingStatus.Failed, billing.Status);
        Assert.NotNull(billing.CancelledAt);
    }

    // ------------------------------------------------------------------------ BILLING.SUBSCRIPTION.EXPIRED --

    [Fact]
    public async Task An_expired_notice_marks_the_subscription_expired_with_its_paid_through_date()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedPaidAnnualAsync(testDb, "I-EXP00001AB");

        Assert.True(await DeliverAsync(testDb, Subscription("BILLING.SUBSCRIPTION.EXPIRED", "I-EXP00001AB", "EXPIRED")));

        await using var db = testDb.CreateContext();
        var billing = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == seed.BillingId);
        Assert.Equal(BillingStatus.Expired, billing.Status);
        Assert.NotNull(billing.PaidThroughAt);
    }

    // ----------------------------------------------------------------- BILLING.SUBSCRIPTION.PAYMENT.FAILED --

    [Fact]
    public async Task A_payment_failed_notice_records_one_failure_named_by_its_time_though_resource_id_is_the_subscription()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: true);
        var seed = await SeedAsync(testDb, "I-FAIL0001AB", BillingStatus.Active);
        // The sign-up invoice carries the subscription id for good (written when the subscription was made).
        await AddInvoiceAsync(testDb, seed, "IPRO-2097-000005", 67.80m, DateTime.UtcNow.AddMonths(-1),
            isPaid: true, transactionId: "I-FAIL0001AB, 8SA44444DD444444D");

        var payload = Subscription("BILLING.SUBSCRIPTION.PAYMENT.FAILED", "I-FAIL0001AB", "ACTIVE", failedAt: "2026-11-27T10:00:00Z");
        Assert.True(await DeliverAsync(testDb, payload));
        Assert.True(await DeliverAsync(testDb, payload));   // PayPal sends it again

        await using var db = testDb.CreateContext();
        var invoices = await db.Invoices.AsNoTracking().Where(i => i.BillingId == seed.BillingId).ToListAsync();
        Assert.Equal(2, invoices.Count);
        var marker = Assert.Single(invoices, i => !i.IsPaid);
        Assert.Equal("PAYPAL_FAILED:2026-11-27T10:00:00Z", marker.PayPalTransactionId);
    }

    // ------------------------------------------------------------------------------- any other event type --

    [Fact]
    public async Task An_event_the_switch_does_not_handle_is_acknowledged_and_changes_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-UPD00001AB", BillingStatus.Active);

        Assert.True(await DeliverAsync(testDb, Subscription("BILLING.SUBSCRIPTION.UPDATED", "I-UPD00001AB", "ACTIVE")));

        await using var db = testDb.CreateContext();
        var billing = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == seed.BillingId);
        Assert.Equal(BillingStatus.Active, billing.Status);
        Assert.Null(billing.CancelledAt);
        Assert.False(await db.Invoices.AnyAsync(i => i.BillingId == seed.BillingId));
    }

    // ---------------------------------------------------------------------------------------- payloads --

    // PayPal's v1 sale, as a subscription payment notice carries it.
    private static string Sale(string saleId, string subscriptionId, string total) => $$"""
        {
          "id": "WH-1SA0000000000000A-0000000000000000A",
          "event_version": "1.0",
          "create_time": "2026-11-27T10:02:11.000Z",
          "resource_type": "sale",
          "event_type": "PAYMENT.SALE.COMPLETED",
          "summary": "Payment completed for CAD {{total}} CAD",
          "resource": {
            "billing_agreement_id": "{{subscriptionId}}",
            "amount": { "total": "{{total}}", "currency": "CAD", "details": { "subtotal": "{{total}}" } },
            "payment_mode": "INSTANT_TRANSFER",
            "update_time": "2026-11-27T10:01:58Z",
            "create_time": "2026-11-27T10:01:58Z",
            "protection_eligibility_type": "ITEM_NOT_RECEIVED_ELIGIBLE,UNAUTHORIZED_PAYMENT_ELIGIBLE",
            "transaction_fee": { "currency": "CAD", "value": "1.61" },
            "protection_eligibility": "ELIGIBLE",
            "links": [
              { "method": "GET", "rel": "self", "href": "https://api.sandbox.paypal.com/v1/payments/sale/{{saleId}}" },
              { "method": "POST", "rel": "refund", "href": "https://api.sandbox.paypal.com/v1/payments/sale/{{saleId}}/refund" }
            ],
            "id": "{{saleId}}",
            "state": "completed",
            "invoice_number": ""
          },
          "links": [
            { "href": "https://api.sandbox.paypal.com/v1/notifications/webhooks-events/WH-1SA0000000000000A-0000000000000000A", "rel": "self", "method": "GET" }
          ]
        }
        """;

    // PayPal's subscription resource, as every BILLING.SUBSCRIPTION.* notice carries it. failedAt adds the
    // billing_info.last_failed_payment block a PAYMENT.FAILED notice has.
    private static string Subscription(string eventType, string subscriptionId, string status, string? failedAt = null)
    {
        var lastFailed = failedAt == null
            ? string.Empty
            : $$"""
                ,
                "last_failed_payment": {
                  "amount": { "currency_code": "CAD", "value": "67.80" },
                  "time": "{{failedAt}}",
                  "reason_code": "PAYMENT_DENIED",
                  "next_payment_retry_time": "2026-12-02T10:00:00Z"
                }
              """;
        return $$"""
            {
              "id": "WH-2SU0000000000000B-0000000000000000B",
              "event_version": "1.0",
              "create_time": "2026-11-27T10:00:05.000Z",
              "resource_type": "subscription",
              "resource_version": "2.0",
              "event_type": "{{eventType}}",
              "summary": "Subscription notice",
              "resource": {
                "quantity": "1",
                "subscriber": {
                  "name": { "given_name": "Test", "surname": "Adviser" },
                  "email_address": "buyer@example.com",
                  "payer_id": "TESTPAYER00001"
                },
                "create_time": "2026-10-27T09:58:00Z",
                "plan_overridden": false,
                "shipping_amount": { "currency_code": "CAD", "value": "0.0" },
                "start_time": "2026-10-27T09:58:00Z",
                "update_time": "2026-11-27T10:00:00Z",
                "billing_info": {
                  "outstanding_balance": { "currency_code": "CAD", "value": "0.0" },
                  "cycle_executions": [
                    { "tenure_type": "REGULAR", "sequence": 1, "cycles_completed": 1, "cycles_remaining": 0, "current_pricing_scheme_version": 1, "total_cycles": 0 }
                  ],
                  "last_payment": { "amount": { "currency_code": "CAD", "value": "67.80" }, "time": "2026-10-27T10:00:00Z" },
                  "next_billing_time": "2026-12-27T10:00:00Z",
                  "failed_payments_count": {{(failedAt == null ? 0 : 1)}}{{lastFailed}}
                },
                "links": [
                  { "href": "https://api.sandbox.paypal.com/v1/billing/subscriptions/{{subscriptionId}}", "rel": "self", "method": "GET" }
                ],
                "id": "{{subscriptionId}}",
                "plan_id": "P-0TEST00000000000000000000",
                "status": "{{status}}",
                "status_update_time": "2026-11-27T10:00:00Z"
              },
              "links": [
                { "href": "https://api.sandbox.paypal.com/v1/notifications/webhooks-events/WH-2SU0000000000000B-0000000000000000B", "rel": "self", "method": "GET" }
              ]
            }
            """;
    }

    // ---------------------------------------------------------------------------------------- plumbing --

    // One delivery, as BillingController.Webhook hands it on after the signature check: the event type from
    // event_type, the amount from resource.amount (total, else value) through the controller's own parser. Its own
    // context and service, like a request.
    private static async Task<bool> DeliverAsync(TestDatabase testDb, string payload)
    {
        await using var db = testDb.CreateContext();
        using var document = JsonDocument.Parse(payload);
        var eventType = document.RootElement.GetProperty("event_type").GetString() ?? string.Empty;
        return await NewService(db).HandleVerifiedWebhookAsync(eventType, document, ControllerAmount(document.RootElement));
    }

    private static decimal ControllerAmount(JsonElement root)
    {
        var amount = 0m;
        if (root.TryGetProperty("resource", out var resource) && resource.ValueKind == JsonValueKind.Object &&
            resource.TryGetProperty("amount", out var amountElement) && amountElement.ValueKind == JsonValueKind.Object)
        {
            if (amountElement.TryGetProperty("total", out var total))
                IPRO.Web.Controllers.BillingController.TryParsePayPalAmount(total.GetString(), out amount);
            else if (amountElement.TryGetProperty("value", out var value))
                IPRO.Web.Controllers.BillingController.TryParsePayPalAmount(value.GetString(), out amount);
        }
        return amount;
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
            UserName = $"pl-{Guid.NewGuid():N}"[..20],
            Email = "payloads@example.com",
            FirstName = "Pay",
            LastName = "Load",
            DomainName = $"pl-{Guid.NewGuid():N}"[..24],
            PackageId = rule.Id
            // No Province on purpose: tax resolves to "No tax", so gross == net.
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
            StartDate = DateTime.UtcNow.AddMonths(-1)
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        return new Seed(agent.Id, billing.Id);
    }

    // An Ontario adviser in month 5 of a paid annual year (the BillingWave4Tests seed): the shape a cancellation
    // outcome (paid-through date, Cancel row) is written for.
    private static async Task<Seed> SeedPaidAnnualAsync(TestDatabase testDb, string subscriptionId)
    {
        await using var db = testDb.CreateContext();
        var now = DateTime.UtcNow;
        if (!await db.ProvinceTaxRates.AnyAsync(t => t.ProvinceCode == "ON"))
        {
            db.Add(new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "Ontario", Rate = 0.13m, TaxLabel = "ON 13% HST", IsActive = true });
        }
        var rule = new BillingRule { PackageName = $"Pa-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m, AnnualPrice = 600m };
        db.Add(rule);
        await db.SaveChangesAsync();

        var agent = new AgentUser
        {
            UserName = $"pa-{Guid.NewGuid():N}"[..20],
            Email = "payloads-annual@example.com",
            FirstName = "Pay",
            LastName = "Annual",
            DomainName = $"pa-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario", PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();

        var billing = new EBilling
        {
            AgentUserId = agent.Id,
            BillingRuleId = rule.Id,
            PayPalSubscriptionId = subscriptionId,
            Amount = 600m,
            Status = BillingStatus.Active,
            Period = BillingPeriod.Annually,
            StartDate = now.AddYears(-1),
            NextBillingDate = now.AddDays(-135).AddYears(1)
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        db.Add(new Invoice
        {
            BillingId = billing.Id,
            AgentUserId = agent.Id,
            InvoiceNumber = $"PA-{billing.Id}",
            SubTotal = 600m,
            TaxRate = 0.13m,
            TaxAmount = 78m,
            Total = 678m,
            TaxRegion = "ON 13% HST",
            PayPalTransactionId = "8SA55555EE555555E",
            IssuedAt = now.AddDays(-135),
            IsPaid = true
        });
        await db.SaveChangesAsync();
        return new Seed(agent.Id, billing.Id);
    }

    private static async Task AddInvoiceAsync(TestDatabase testDb, Seed seed, string number, decimal total, DateTime issuedAt,
        bool isPaid = false, string transactionId = "")
    {
        await using var db = testDb.CreateContext();
        db.Add(new Invoice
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
        });
        await db.SaveChangesAsync();
    }

    private static PayPalBillingService NewService(IPRODbContext db) => new(
        new UnitOfWork(db), db, new StubHttpClientFactory(), new StubEmailService(),
        Options.Create(new PayPalSettings()),
        new ConfigurationBuilder().Build(),
        NullLogger<PayPalBillingService>.Instance);

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class StubEmailService : IEmailService
    {
        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) => Task.FromResult(true);
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) => Task.FromResult(EmailSendResult.Sent());
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }
}
