using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Xunit;

namespace IPRO.IntegrationTests;

// Auditor 5, F12. Invoice numbers are MAX(existing)+1 read from committed rows, so two concurrent
// writers can compute the same number. The unique index makes the loser throw -- AFTER PayPal has
// captured the money -- so the old behaviour was a paid charge with no invoice row: the same end
// state as the 2026-08-14 loss by a different route, and observed live on 2026-08-10 when two
// webhook resends raced.
//
// The fix in PayPalBillingService.CreateInvoiceWithLinesAsync keeps the entity tracked, takes a fresh
// number and saves again.
//
// 683 (audit 2026-11-26, X06-09): this test used to re-enact that retry by hand on a bare DbContext, so it
// tested EF Core, not iPro: with the retry removed from the service it still passed. It now runs a real
// checkout through PayPalBillingService.CreateSubscriptionAsync, and at the moment the service saves its
// invoice a second context (another request) commits an invoice holding the very number the service took.
// The unique index refuses the service's insert, and only the service's own retry can produce the invoice.
public class InvoiceNumberRaceTests
{
    [Fact]
    public async Task A_checkout_whose_invoice_number_is_taken_by_another_request_first_retries_and_gets_the_next_number()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var (agentId, packageId) = await SeedSignUpAsync(testDb);

        var clash = new ClashingWriter(testDb);
        BillingChangeResult result;
        await using (var db = ContextWith(testDb, clash))
        {
            result = await Service(db).CreateSubscriptionAsync(agentId, packageId, BillingPeriod.Monthly,
                "https://app.example.test/Billing/PayPalReturn", "https://app.example.test/Billing/Cancel");
        }

        Assert.True(result.Success, result.Message);
        Assert.True(result.InvoiceId.HasValue);
        Assert.NotNull(clash.TakenNumber);                              // the other request did insert the number first
        Assert.Equal(1, clash.DuplicateRefusals);                       // the service's first save was refused by the index

        await using var check = testDb.CreateContext();
        var invoices = await check.Invoices.AsNoTracking().Where(i => i.AgentUserId == agentId).ToListAsync();
        Assert.Equal(2, invoices.Count);
        var mine = invoices.Single(i => i.Id == result.InvoiceId!.Value);
        var theirs = invoices.Single(i => i.Id != result.InvoiceId!.Value);
        Assert.Equal(clash.TakenNumber, theirs.InvoiceNumber);
        Assert.NotEqual(theirs.InvoiceNumber, mine.InvoiceNumber);

        // The retry took the counter's next number (same year prefix, one higher), not a hand-made one.
        var prefix = theirs.InvoiceNumber[..(theirs.InvoiceNumber.LastIndexOf('-') + 1)];
        Assert.StartsWith("IPRO-", prefix);
        Assert.StartsWith(prefix, mine.InvoiceNumber);
        Assert.Equal(long.Parse(theirs.InvoiceNumber[prefix.Length..]) + 1, long.Parse(mine.InvoiceNumber[prefix.Length..]));

        // And the invoice is whole: its lines were written after the retried save.
        Assert.True(await check.InvoiceLineItems.AnyAsync(l => l.InvoiceId == mine.Id));
    }

    // Another request committing an invoice with the number the service is about to save, exactly once: when the
    // service first saves an Added invoice that has its number. It also counts the saves the unique index refuses.
    private sealed class ClashingWriter : SaveChangesInterceptor
    {
        private readonly TestDatabase _testDb;
        private int _fired;
        public ClashingWriter(TestDatabase testDb) => _testDb = testDb;

        public string? TakenNumber { get; private set; }
        public int DuplicateRefusals;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var pending = eventData.Context?.ChangeTracker.Entries<Invoice>()
                .FirstOrDefault(e => e.State == EntityState.Added && !string.IsNullOrEmpty(e.Entity.InvoiceNumber));
            if (pending != null && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await using var other = _testDb.CreateContext();
                other.Add(new Invoice
                {
                    AgentUserId = pending.Entity.AgentUserId, BillingId = pending.Entity.BillingId,
                    InvoiceNumber = pending.Entity.InvoiceNumber, SubTotal = 1m, Total = 1m, Currency = "CAD",
                    TaxRegion = string.Empty, IssuedAt = DateTime.UtcNow
                });
                await other.SaveChangesAsync(cancellationToken);
                TakenNumber = pending.Entity.InvoiceNumber;
            }
            return result;
        }

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Exception is DbUpdateException { InnerException: MySqlException { ErrorCode: MySqlErrorCode.DuplicateKeyEntry } })
                Interlocked.Increment(ref DuplicateRefusals);
            return Task.CompletedTask;
        }
    }

    private static IPRODbContext ContextWith(TestDatabase testDb, IInterceptor interceptor)
    {
        string connectionString;
        using (var plain = testDb.CreateContext())
            connectionString = plain.Database.GetConnectionString()!;
        return new IPRODbContext(new DbContextOptionsBuilder<IPRODbContext>()
            .UseMySql(connectionString, new MySqlServerVersion(new Version(8, 0, 36)))
            .AddInterceptors(interceptor)
            .Options);
    }

    private static PayPalBillingService Service(IPRODbContext db) => new(
        new UnitOfWork(db), db, new ScriptedPayPal(), new QuietEmail(),
        Options.Create(new PayPalSettings { ClientId = "test-client", ClientSecret = "test-secret", WebhookId = "WH-TEST" }),
        new ConfigurationBuilder().Build(),
        NullLogger<PayPalBillingService>.Instance);

    // An adviser in Ontario about to subscribe to a $60-a-month package with a $200 setup fee (the same sign-up
    // ThirteenthBatch683FTests checks out).
    private static async Task<(int AgentId, int PackageId)> SeedSignUpAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();
        db.Add(new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "ON", TaxLabel = "HST", Rate = 0.13m, IsActive = true });
        var package = new BillingRule
        {
            PackageName = "IPro Gold", SetupFee = 200m, MonthlyPrice = 60m, AnnualPrice = 720m,
            PayPalMonthlyPlanId = "P-IPRO-GOLD-M", PayPalAnnualPlanId = "P-IPRO-GOLD-A", IsActive = true
        };
        db.Add(package);
        var agent = new AgentUser
        {
            UserName = $"race-{Guid.NewGuid():N}"[..20], DomainName = $"race-{Guid.NewGuid():N}"[..24],
            FirstName = "Race", LastName = "Test", CompanyName = "Race Group",
            Email = $"race-{Guid.NewGuid():N}"[..14] + "@example.test", Province = "ON", Country = "Canada", PromotionCode = ""
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return (agent.Id, package.Id);
    }

    // PayPal as a checkout meets it (copied from ThirteenthBatch683FTests.ScriptedPayPal): a token, a plan read
    // back, a subscription made.
    private sealed class ScriptedPayPal : IHttpClientFactory
    {
        private int _subscriptions;
        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler : HttpMessageHandler
        {
            private readonly ScriptedPayPal _paypal;
            public Handler(ScriptedPayPal paypal) => _paypal = paypal;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url.Contains("/v1/oauth2/token")) return Json("{\"access_token\":\"scripted-token\",\"expires_in\":3600}");
                if (request.Method == HttpMethod.Post && url.EndsWith("/v1/catalogs/products")) return Json("{\"id\":\"PROD-RACE\"}");
                if (request.Method == HttpMethod.Post && url.EndsWith("/v1/billing/plans")) return Json("{\"id\":\"P-MADE-RACE\"}");
                if (request.Method == HttpMethod.Get && url.Contains("/v1/billing/plans/"))
                {
                    var id = url.Split('/')[^1];
                    return Json($"{{\"id\":\"{id}\",\"billing_cycles\":[{{\"sequence\":1,\"tenure_type\":\"REGULAR\",\"pricing_scheme\":{{\"fixed_price\":{{\"value\":\"60.00\",\"currency_code\":\"CAD\"}}}}}}]}}");
                }
                if (request.Method == HttpMethod.Post && url.EndsWith("/v1/billing/subscriptions"))
                {
                    var id = $"I-RACE-{Interlocked.Increment(ref _paypal._subscriptions)}";
                    return Json($"{{\"id\":\"{id}\",\"status\":\"APPROVAL_PENDING\",\"links\":[{{\"rel\":\"approve\",\"href\":\"https://paypal.test/approve/{id}\"}}]}}");
                }
                if (request.Method == HttpMethod.Post && url.EndsWith("/cancel")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
                if (request.Method == HttpMethod.Get && url.Contains("/v1/billing/subscriptions/")) return Json("{\"status\":\"ACTIVE\"}");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            private static Task<HttpResponseMessage> Json(string body) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class QuietEmail : IEmailService
    {
        public Task<bool> SendAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null) => Task.FromResult(true);
        public Task<EmailSendResult> SendDetailedAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null) => Task.FromResult(EmailSendResult.Sent());
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> r, string s, string h, string? t = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string a, string b, string c, object d) => Task.FromResult(true);
    }
}
