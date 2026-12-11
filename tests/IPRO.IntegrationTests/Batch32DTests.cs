using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using EBilling = IPRO.Entities.Billing;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 32, writer D: tests that test what they claim to.
// X06-03  the PayPal notice door (HandleWebhookAsync) refuses, and changes nothing, when PayPal does not confirm the
//         signature or the notice cannot be checked. Every other test entered below the check or had PayPal say SUCCESS.
// X06-18  the accessibility pages are checked with the web app's own Bootstrap stylesheet, not a vendored copy.
// (X06-08 is in AuditSix632Tests and Batch19AccountTests; X06-09 in InvoiceNumberRaceTests and AuditBatch1678Tests.)
public class Batch32DTests
{
    // ============================================================================================ X06-03 ==

    // The control: the same notice with PayPal saying SUCCESS does end the subscription, so "nothing changed" in the
    // refusals below is the check's doing, not a notice that would have changed nothing anyway.
    [Fact]
    public async Task X0603_a_notice_PayPal_confirms_does_cancel_the_subscription()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var billingId = await SeedActiveAsync(testDb);
        var paypal = new ScriptedPayPal { VerifyBody = "{\"verification_status\":\"SUCCESS\"}" };

        Assert.True(await NoticeAsync(testDb, paypal, Headers()));

        await using var db = testDb.CreateContext();
        Assert.Equal(BillingStatus.Cancelled, (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == billingId)).Status);
        Assert.Contains(paypal.Paths, p => p.EndsWith("/v1/notifications/verify-webhook-signature", StringComparison.Ordinal));
    }

    [Fact]
    public async Task X0603_a_notice_PayPal_answers_FAILURE_for_is_refused_and_changes_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var billingId = await SeedActiveAsync(testDb);
        var before = await StateAsync(testDb, billingId);
        var paypal = new ScriptedPayPal { VerifyBody = "{\"verification_status\":\"FAILURE\"}" };

        Assert.False(await NoticeAsync(testDb, paypal, Headers()));

        Assert.Equal(before, await StateAsync(testDb, billingId));
        Assert.Equal(new[] { "/v1/oauth2/token", "/v1/notifications/verify-webhook-signature" }, paypal.Paths);
    }

    // PayPalBillingService.VerifyWebhookSignatureAsync: "if (!response.IsSuccessStatusCode) return false;" -- a PayPal
    // error is a refusal (the door answers 401, BillingController.Webhook), not an exception, and PayPal sends a notice
    // again after any answer that is not 2xx. A 500 is not a 401, so the request is not sent a second time either.
    [Fact]
    public async Task X0603_a_signature_check_PayPal_answers_500_is_a_refusal_and_changes_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var billingId = await SeedActiveAsync(testDb);
        var before = await StateAsync(testDb, billingId);
        var paypal = new ScriptedPayPal { VerifyStatus = HttpStatusCode.InternalServerError, VerifyBody = "{\"name\":\"INTERNAL_SERVICE_ERROR\"}" };

        Assert.False(await NoticeAsync(testDb, paypal, Headers()));

        Assert.Equal(before, await StateAsync(testDb, billingId));
        Assert.Equal(new[] { "/v1/oauth2/token", "/v1/notifications/verify-webhook-signature" }, paypal.Paths);
    }

    // A 200 that does not say SUCCESS (no status at all, or another word) is not a confirmation.
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"verification_status\":null}")]
    [InlineData("{\"verification_status\":\"PENDING\"}")]
    [InlineData("{\"verification_status\":\"SUCCESSFUL\"}")]
    public async Task X0603_an_answer_that_is_not_SUCCESS_is_refused_and_changes_nothing(string answer)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var billingId = await SeedActiveAsync(testDb);
        var before = await StateAsync(testDb, billingId);
        var paypal = new ScriptedPayPal { VerifyBody = answer };

        Assert.False(await NoticeAsync(testDb, paypal, Headers()));

        Assert.Equal(before, await StateAsync(testDb, billingId));
    }

    // Each of PayPal's five headers missing or blank: refused before iPro asks PayPal anything (not even a token),
    // although the scripted PayPal would say SUCCESS to anything it was asked.
    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "")]
    [InlineData(2, "")]
    [InlineData(3, "")]
    [InlineData(4, "")]
    [InlineData(0, "   ")]
    [InlineData(1, "   ")]
    [InlineData(2, "   ")]
    [InlineData(3, "   ")]
    [InlineData(4, "   ")]
    public async Task X0603_a_notice_with_a_blank_PayPal_header_is_refused_without_asking_PayPal_and_changes_nothing(int header, string blank)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var billingId = await SeedActiveAsync(testDb);
        var before = await StateAsync(testDb, billingId);
        var paypal = new ScriptedPayPal { VerifyBody = "{\"verification_status\":\"SUCCESS\"}" };
        var headers = Headers();
        switch (header)
        {
            case 0: headers.TransmissionId = blank; break;
            case 1: headers.TransmissionTime = blank; break;
            case 2: headers.TransmissionSignature = blank; break;
            case 3: headers.CertificateUrl = blank; break;
            default: headers.AuthenticationAlgorithm = blank; break;
        }

        Assert.False(await NoticeAsync(testDb, paypal, headers));

        Assert.Equal(before, await StateAsync(testDb, billingId));
        Assert.Empty(paypal.Paths);
    }

    // iPro's own settings: no webhook id (the id PayPal checks the signature against) or no PayPal credentials, and
    // nothing can be checked, so nothing is believed. PayPal is not asked.
    [Theory]
    [InlineData("WH-TEST", "", "test-secret")]
    [InlineData("", "test-client", "test-secret")]
    [InlineData("   ", "test-client", "test-secret")]
    [InlineData("WH-TEST", "test-client", "")]
    [InlineData("WH-TEST", "", "")]
    public async Task X0603_with_no_webhook_id_or_no_PayPal_credentials_every_notice_is_refused(string webhookId, string clientId, string clientSecret)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var billingId = await SeedActiveAsync(testDb);
        var before = await StateAsync(testDb, billingId);
        var paypal = new ScriptedPayPal { VerifyBody = "{\"verification_status\":\"SUCCESS\"}" };
        var settings = new PayPalSettings { ClientId = clientId, ClientSecret = clientSecret, WebhookId = webhookId, IsSandbox = true };

        Assert.False(await NoticeAsync(testDb, paypal, Headers(), settings));

        Assert.Equal(before, await StateAsync(testDb, billingId));
        Assert.Empty(paypal.Paths);
    }

    // The webhook id iPro holds is the one sent to PayPal with the signature (PayPal checks the signature against it).
    [Fact]
    public async Task X0603_the_signature_check_sends_iPros_webhook_id_and_the_notice_as_received()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await SeedActiveAsync(testDb);
        var paypal = new ScriptedPayPal { VerifyBody = "{\"verification_status\":\"FAILURE\"}" };

        Assert.False(await NoticeAsync(testDb, paypal, Headers()));

        var sent = System.Text.Json.JsonDocument.Parse(Assert.Single(paypal.VerifyBodies)).RootElement;
        Assert.Equal("WH-TEST", sent.GetProperty("webhook_id").GetString());
        Assert.Equal("WH-X0603", sent.GetProperty("webhook_event").GetProperty("id").GetString());
        Assert.Equal("c2lnbmF0dXJl", sent.GetProperty("transmission_sig").GetString());
        Assert.Equal("SHA256withRSA", sent.GetProperty("auth_algo").GetString());
    }

    // ============================================================================================ X06-18 ==

    [Fact]
    public void X0618_the_accessibility_pages_carry_the_web_apps_own_Bootstrap_stylesheet()
    {
        var shipped = Path.Combine(Accessibility.PublicSitePages.RepoRoot(), "src", "IPRO.Web", "wwwroot",
            IPRO.Utility.LocalLibraries.BootstrapCss.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(shipped), shipped);

        var page = Accessibility.PublicSitePages.WriteToDisk(
            "<!DOCTYPE html><html lang=\"en\"><head><link href=\"" + IPRO.Utility.LocalLibraries.BootstrapCss + "\" rel=\"stylesheet\"></head><body><main>x</main></body></html>",
            "x0618");
        var folder = Path.GetDirectoryName(page)!;
        try
        {
            Assert.Contains("href=\"bootstrap.min.css\"", File.ReadAllText(page));
            Assert.Equal(File.ReadAllBytes(shipped), File.ReadAllBytes(Path.Combine(folder, "bootstrap.min.css")));
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // The vendored 5.3.3 copy is gone, from the source folder and from what the build copies out.
        Assert.False(File.Exists(Path.Combine(Accessibility.PublicSitePages.RepoRoot(), "tests", "IPRO.IntegrationTests", "Accessibility", "vendor", "bootstrap-5.3.3.min.css")));
    }

    // ========================================================================================= plumbing ==

    private const string SubscriptionId = "I-X0603-CANCEL";

    // PayPal's BILLING.SUBSCRIPTION.CANCELLED for the seeded subscription: believed, it ends an Active subscription.
    private const string CancelledNotice =
        "{\"id\":\"WH-X0603\",\"event_type\":\"BILLING.SUBSCRIPTION.CANCELLED\",\"resource\":{\"id\":\"" + SubscriptionId + "\",\"status\":\"CANCELLED\"}}";

    // Headers shaped as PayPal's documentation shows them (they pass WebhookHeaderProblem).
    private static PayPalWebhookHeaders Headers() => new()
    {
        TransmissionId = "69cd13f0-d67a-11e5-baa3-778b53f4ae55",
        TransmissionTime = "2024-05-16T05:19:23Z",
        TransmissionSignature = "c2lnbmF0dXJl",
        CertificateUrl = "https://api.sandbox.paypal.com/v1/notifications/certs/CERT-360caa42-fca2a594-ab66f33d",
        AuthenticationAlgorithm = "SHA256withRSA"
    };

    // One request through the public door, on a context of its own.
    private static async Task<bool> NoticeAsync(TestDatabase testDb, ScriptedPayPal paypal, PayPalWebhookHeaders headers, PayPalSettings? settings = null)
    {
        await using var db = testDb.CreateContext();
        var service = new PayPalBillingService(
            new UnitOfWork(db), db, paypal, new QuietEmail(),
            Options.Create(settings ?? new PayPalSettings { ClientId = "test-client", ClientSecret = "test-secret", WebhookId = "WH-TEST", IsSandbox = true }),
            new ConfigurationBuilder().Build(),
            NullLogger<PayPalBillingService>.Instance);
        return await service.HandleWebhookAsync("BILLING.SUBSCRIPTION.CANCELLED", CancelledNotice, headers, 0m);
    }

    // An adviser with an Active monthly subscription paid up for twenty more days.
    private static async Task<int> SeedActiveAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();
        var package = new BillingRule { PackageName = "IPro Gold", MonthlyPrice = 60m, AnnualPrice = 720m, IsActive = true };
        db.Add(package);
        var agent = new AgentUser
        {
            UserName = $"x0603-{Guid.NewGuid():N}"[..20], DomainName = $"x0603-{Guid.NewGuid():N}"[..24],
            FirstName = "Wren", LastName = "Hook", CompanyName = "Hook Planning",
            Email = $"x0603-{Guid.NewGuid():N}"[..14] + "@example.test", Province = "ON", Country = "Canada", IsActive = true
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var next = DateTime.UtcNow.AddDays(20);
        var billing = new EBilling
        {
            AgentUserId = agent.Id, BillingRuleId = package.Id, PayPalSubscriptionId = SubscriptionId, Amount = 60m, Currency = "CAD",
            Status = BillingStatus.Active, Period = BillingPeriod.Monthly,
            StartDate = next.AddMonths(-1), NextBillingDate = next, CreatedAt = DateTime.UtcNow.AddMinutes(-10)
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        return billing.Id;
    }

    // What a believed notice would change: the subscription's state, and the rows a cancellation writes.
    private sealed record State(BillingStatus Status, DateTime? CancelledAt, DateTime? PaidThroughAt, DateTime? NextBillingDate,
        int Claims, int Invoices, int Logs);

    private static async Task<State> StateAsync(TestDatabase testDb, int billingId)
    {
        await using var db = testDb.CreateContext();
        var billing = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == billingId);
        return new State(billing.Status, billing.CancelledAt, billing.PaidThroughAt, billing.NextBillingDate,
            await db.BillingCancellationClaims.CountAsync(),
            await db.Invoices.CountAsync(),
            await db.OperateLogs.CountAsync());
    }

    // PayPal as the notice door meets it: a token, and the signature check answering what the test says. Anything else
    // (the subscription's details a believed cancellation asks for) is not found, which the service handles. Every
    // request's path and every signature-check body are kept.
    private sealed class ScriptedPayPal : IHttpClientFactory
    {
        private readonly object _lock = new();
        private readonly List<string> _paths = new();
        private readonly List<string> _verifyBodies = new();
        public HttpStatusCode VerifyStatus { get; init; } = HttpStatusCode.OK;
        public string VerifyBody { get; init; } = "{\"verification_status\":\"FAILURE\"}";

        public List<string> Paths { get { lock (_lock) return _paths.ToList(); } }
        public List<string> VerifyBodies { get { lock (_lock) return _verifyBodies.ToList(); } }

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler : HttpMessageHandler
        {
            private readonly ScriptedPayPal _paypal;
            public Handler(ScriptedPayPal paypal) => _paypal = paypal;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                lock (_paypal._lock)
                {
                    _paypal._paths.Add(path);
                    if (path.EndsWith("/v1/notifications/verify-webhook-signature", StringComparison.Ordinal)) _paypal._verifyBodies.Add(body);
                }
                if (path.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
                    return Json(HttpStatusCode.OK, "{\"access_token\":\"scripted-token\",\"expires_in\":3600}");
                if (path.EndsWith("/v1/notifications/verify-webhook-signature", StringComparison.Ordinal))
                    return Json(_paypal.VerifyStatus, _paypal.VerifyBody);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
                new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    private sealed class QuietEmail : IPRO.Email.IEmailService
    {
        public Task<bool> SendAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null) => Task.FromResult(true);
        public Task<IPRO.Email.EmailSendResult> SendDetailedAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null) => Task.FromResult(IPRO.Email.EmailSendResult.Sent());
        public Task<bool> SendBulkAsync(IEnumerable<IPRO.Email.EmailRecipient> r, string s, string h, string? t = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string a, string b, string c, object d) => Task.FromResult(true);
    }
}
