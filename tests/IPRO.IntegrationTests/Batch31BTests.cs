using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Scheduler;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 31, writer B: PayPal calls that end, and what is refused before PayPal is asked.
// X05-02  one hourly billing run at a time (a tick that finds one going is skipped), and every PayPal call has an end.
// X05-04  the wait for the shared PayPal token has an end, and a failed token request is remembered for a few seconds.
// X02-02  a notice whose headers cannot be PayPal's is refused without a PayPal call.
// X02-04  a hidden test package cannot be subscribed to while PayPal is live (the billing half).
public class Batch31BTests
{
    // ============================================================================================ X05-04 ==

    [Fact]
    public async Task X0504_a_failed_token_request_is_remembered_for_a_few_seconds_and_then_asked_again()
    {
        var clock = DateTime.UtcNow;
        var tokens = new PayPalAccessTokens(() => clock);
        var fetches = 0;
        Task<(string, int)> Failing() { fetches++; throw new InvalidOperationException("PayPal token request failed."); }
        Task<(string, int)> Working() { fetches++; return Task.FromResult(("good", 32400)); }

        var first = await Assert.ThrowsAsync<InvalidOperationException>(() => tokens.GetAsync("k", Failing));
        Assert.Equal(1, fetches);

        // The next caller gets the same failure at once: PayPal is not asked again.
        var second = await Assert.ThrowsAsync<InvalidOperationException>(() => tokens.GetAsync("k", Working));
        Assert.Equal(first.Message, second.Message);
        Assert.Equal(1, fetches);

        // Another PayPal address or client is not failed by it.
        Assert.Equal("other", await tokens.GetAsync("other", () => Task.FromResult(("other", 32400))));

        clock = clock.Add(PayPalAccessTokens.RememberFailureFor);
        Assert.Equal("good", await tokens.GetAsync("k", Working));
        Assert.Equal(2, fetches);
        Assert.Equal("good", await tokens.GetAsync("k", Failing));      // kept, as any token is
        Assert.Equal(2, fetches);
    }

    [Fact]
    public async Task X0504_callers_queued_behind_a_failing_token_request_fail_with_it_and_make_no_request_of_their_own()
    {
        var tokens = new PayPalAccessTokens();
        var fetches = 0;
        var gate = new TaskCompletionSource();
        async Task<(string, int)> SlowFailing()
        {
            Interlocked.Increment(ref fetches);
            await gate.Task;
            throw new HttpRequestException("scripted outage");
        }

        var callers = Enumerable.Range(0, 8).Select(_ => tokens.GetAsync("k", SlowFailing)).ToArray();
        gate.SetResult();

        foreach (var caller in callers)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => caller);
        }
        Assert.Equal(1, fetches);                                       // was one request per caller, one after another
    }

    [Fact]
    public async Task X0504_a_token_request_that_never_answers_ends_and_fails_like_any_PayPal_timeout()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var paypal = new SlowPayPal { HangOn = "/v1/oauth2/token" };
        var service = NewService(db, paypal, callTimeout: TimeSpan.FromSeconds(30), tokenTimeout: TimeSpan.FromMilliseconds(300));

        var watch = Stopwatch.StartNew();
        var answer = await service.PayerAsync("I-X0504");

        Assert.False(answer.Reached);                                   // the caller's own handling, as for any outage
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
        Assert.Equal(1, paypal.Requests);                               // the token request only; nothing was sent after it
    }

    // ============================================================================================ X05-02 ==

    [Fact]
    public void X0502_the_times_a_PayPal_call_gets()
    {
        Assert.Equal(TimeSpan.FromSeconds(20), PayPalBillingService.PayPalCallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(15), PayPalBillingService.PayPalTokenTimeout);
        // A caller waiting for the token outlasts the request it waits behind, so it leaves with that request's answer.
        Assert.True(PayPalAccessTokens.MostWaitForFetch > PayPalBillingService.PayPalTokenTimeout);
    }

    [Fact]
    public async Task X0502_a_PayPal_call_that_never_answers_ends_and_is_not_sent_again()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var paypal = new SlowPayPal { HangOn = "/v1/billing/subscriptions/" };
        var service = NewService(db, paypal, callTimeout: TimeSpan.FromMilliseconds(300), tokenTimeout: TimeSpan.FromSeconds(30));

        var watch = Stopwatch.StartNew();
        var answer = await service.PayerAsync("I-X0502");

        Assert.False(answer.Reached);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
        Assert.Equal(2, paypal.Requests);                               // the token, and the one call: no second try
    }

    [Fact]
    public async Task X0502_a_notice_check_that_times_out_is_an_error_PayPal_will_send_again_not_a_refusal()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var paypal = new SlowPayPal { HangOn = "/v1/notifications/verify-webhook-signature" };
        var service = NewService(db, paypal, callTimeout: TimeSpan.FromMilliseconds(300), tokenTimeout: TimeSpan.FromSeconds(30));

        // The same kind of failure HttpClient's own timeout gave after 100 seconds, but within the call's own limit.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<TaskCanceledException>(() =>
            service.HandleWebhookAsync("BILLING.SUBSCRIPTION.ACTIVATED", NoticeBody, GenuineHeaders(), 0m));
        Assert.IsType<TimeoutException>(error.InnerException);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task X0502_a_tick_that_finds_a_billing_run_still_going_is_skipped_and_the_next_one_runs()
    {
        var billing = new HeldBilling();
        var gate = new SemaphoreSlim(1, 1);
        SubscriptionBillingJob Job() => new(billing, NullLogger<SubscriptionBillingJob>.Instance) { RunGate = gate };

        var first = Job().RunAsync();
        await billing.Entered.Task;                                      // the first run is inside its first stage

        var second = Job().RunAsync();
        var finished = await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(20)));
        Assert.Same(second, finished);                                   // skipped at once: it waits for nothing
        await second;
        Assert.Equal(1, billing.CatchUps);

        billing.Release.SetResult();
        await first;
        Assert.Equal(new[] { "CatchUp", "ProcessDue", "Notify", "ReconcileDuplicates", "ReconcilePayPal" }, billing.Order.ToArray());

        await Job().RunAsync();                                          // the gate was given back
        Assert.Equal(2, billing.CatchUps);
        Assert.Equal(10, billing.Order.Count);
    }

    [Fact]
    public void X0502_the_billing_run_is_not_queued_again_by_Hangfire()
    {
        var run = typeof(SubscriptionBillingJob).GetMethod(nameof(SubscriptionBillingJob.RunAsync), Type.EmptyTypes)!;
        var retry = (Hangfire.AutomaticRetryAttribute)run.GetCustomAttributes(typeof(Hangfire.AutomaticRetryAttribute), false).Single();
        Assert.Equal(0, retry.Attempts);
    }

    // ============================================================================================ X02-02 ==

    [Theory]
    [InlineData("https://api.paypal.com/v1/notifications/certs/CERT-360caa42-fca2a594-1d93a270")]
    [InlineData("https://api.sandbox.paypal.com/v1/notifications/certs/CERT-360caa42-fca2a594-ab66f33d")]
    [InlineData("https://API.PayPal.com/v1/notifications/certs/CERT-1")]
    [InlineData("https://paypal.com/certs/CERT-1")]
    public void X0202_PayPals_own_certificate_addresses_pass_live_and_sandbox(string certificateUrl)
    {
        var headers = GenuineHeaders();
        headers.CertificateUrl = certificateUrl;
        Assert.Null(PayPalBillingService.WebhookHeaderProblem(headers));
    }

    [Theory]
    [InlineData("http://api.paypal.com/v1/notifications/certs/CERT-1")]            // not https
    [InlineData("https://api.paypal.com.example.test/v1/notifications/certs/CERT-1")]
    [InlineData("https://notpaypal.com/certs/CERT-1")]
    [InlineData("https://example.test/paypal.com/CERT-1")]
    [InlineData("https://paypal.com@example.test/CERT-1")]
    [InlineData("/v1/notifications/certs/CERT-1")]
    [InlineData("not an address")]
    public void X0202_a_certificate_address_that_is_not_https_on_paypal_com_is_refused(string certificateUrl)
    {
        var headers = GenuineHeaders();
        headers.CertificateUrl = certificateUrl;
        Assert.NotNull(PayPalBillingService.WebhookHeaderProblem(headers));
    }

    [Theory]
    [InlineData("SHA256withRSA", "2024-05-16T05:19:23Z", true)]
    [InlineData("sha256withrsa", "2019-08-24T14:15:22Z", true)]
    [InlineData("SHA256withRSA", "2016-02-18T20:01:35.000+00:00", true)]          // an old time is not refused: a notice can be sent again later
    [InlineData("MD5withRSA", "2024-05-16T05:19:23Z", false)]
    [InlineData("none", "2024-05-16T05:19:23Z", false)]
    [InlineData("SHA256withRSA", "yesterday-ish", false)]
    [InlineData("SHA256withRSA", "x", false)]
    public void X0202_the_algorithm_is_PayPals_and_the_time_reads_as_a_time(string algorithm, string time, bool passes)
    {
        var headers = GenuineHeaders();
        headers.AuthenticationAlgorithm = algorithm;
        headers.TransmissionTime = time;
        Assert.Equal(passes, PayPalBillingService.WebhookHeaderProblem(headers) == null);
    }

    [Fact]
    public async Task X0202_a_made_up_notice_is_refused_without_a_PayPal_call_and_a_plausible_one_is_still_checked_with_PayPal()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var paypal = new SlowPayPal();
        var service = NewService(db, paypal);

        var madeUp = GenuineHeaders();
        madeUp.CertificateUrl = "https://example.test/cert.pem";
        Assert.False(await service.HandleWebhookAsync("BILLING.SUBSCRIPTION.ACTIVATED", NoticeBody, madeUp, 0m));
        Assert.Equal(0, paypal.Requests);                               // not even a token was asked for

        // Headers that could be PayPal's still go to PayPal, which says this signature is not its own.
        Assert.False(await service.HandleWebhookAsync("BILLING.SUBSCRIPTION.ACTIVATED", NoticeBody, GenuineHeaders(), 0m));
        Assert.Equal(2, paypal.Requests);                               // the token and the signature check
    }

    // ============================================================================================ X02-04 ==

    [Fact]
    public async Task X0204_a_hidden_test_package_is_refused_while_PayPal_is_live_and_not_in_the_sandbox()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var hidden = new BillingRule
        {
            PackageName = $"X0204-{Guid.NewGuid():N}"[..20], MonthlyPrice = 40m, IsActive = true, IsHiddenTestPackage = true
        };
        db.Add(hidden);
        await db.SaveChangesAsync();
        var paypal = new SlowPayPal();
        const string refusal = "We could not activate that subscription. Please choose an active package.";

        var live = await NewService(db, paypal, sandbox: false)
            .CreateSubscriptionAsync(1, hidden.Id, BillingPeriod.Monthly, "https://example.test/return", "https://example.test/cancel");
        Assert.False(live.Success);
        Assert.Equal(refusal, live.Message);
        Assert.Equal(0, paypal.Requests);

        // In the sandbox the QA packages are not stopped here: this one goes on to the next check (it has no PayPal
        // plan, so that check names the billing period).
        var sandbox = await NewService(db, paypal, sandbox: true)
            .CreateSubscriptionAsync(1, hidden.Id, BillingPeriod.Monthly, "https://example.test/return", "https://example.test/cancel");
        Assert.False(sandbox.Success);
        Assert.NotEqual(refusal, sandbox.Message);
        Assert.Contains("billing period", sandbox.Message);
    }

    // ========================================================================================== plumbing ==

    private const string NoticeBody =
        "{\"id\":\"WH-X31B-1\",\"event_type\":\"BILLING.SUBSCRIPTION.ACTIVATED\",\"resource\":{\"id\":\"I-X31B\",\"status\":\"ACTIVE\"}}";

    // Headers shaped as PayPal's documentation shows them.
    private static PayPalWebhookHeaders GenuineHeaders() => new()
    {
        TransmissionId = "69cd13f0-d67a-11e5-baa3-778b53f4ae55",
        TransmissionTime = "2024-05-16T05:19:23Z",
        TransmissionSignature = "c2lnbmF0dXJl",
        CertificateUrl = "https://api.sandbox.paypal.com/v1/notifications/certs/CERT-360caa42-fca2a594-ab66f33d",
        AuthenticationAlgorithm = "SHA256withRSA"
    };

    private static PayPalBillingService NewService(IPRODbContext db, SlowPayPal paypal, bool sandbox = true,
        TimeSpan? callTimeout = null, TimeSpan? tokenTimeout = null) => new(
        new UnitOfWork(db), db, paypal, new StubEmailService(),
        Options.Create(new PayPalSettings { ClientId = "test-client", ClientSecret = "test-secret", WebhookId = "WH-TEST", IsSandbox = sandbox }),
        new ConfigurationBuilder().Build(),
        NullLogger<PayPalBillingService>.Instance)
    {
        CallTimeout = callTimeout ?? PayPalBillingService.PayPalCallTimeout,
        TokenTimeout = tokenTimeout ?? PayPalBillingService.PayPalTokenTimeout
    };

    // PayPal as these tests need it: a token, a subscription, and a signature check that says FAILURE; any address
    // containing HangOn never answers (it ends only when the caller gives up). Every request is counted.
    private sealed class SlowPayPal : IHttpClientFactory
    {
        public string HangOn = string.Empty;
        public int Requests;
        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler : HttpMessageHandler
        {
            private readonly SlowPayPal _owner;
            public Handler(SlowPayPal owner) => _owner = owner;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref _owner.Requests);
                var url = request.RequestUri!.AbsoluteUri;
                if (_owner.HangOn.Length > 0 && url.Contains(_owner.HangOn))
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                if (url.Contains("/v1/oauth2/token"))
                {
                    return Json("{\"access_token\":\"token-1\",\"expires_in\":32400}");
                }
                if (url.Contains("/v1/notifications/verify-webhook-signature"))
                {
                    return Json("{\"verification_status\":\"FAILURE\"}");
                }
                if (request.Method == HttpMethod.Get && url.Contains("/v1/billing/subscriptions/"))
                {
                    return Json("{\"status\":\"ACTIVE\",\"subscriber\":{\"payer_id\":\"PAYER-X31B\"}}");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class StubEmailService : IPRO.Email.IEmailService
    {
        public Task<bool> SendAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null) => Task.FromResult(true);
        public Task<IPRO.Email.EmailSendResult> SendDetailedAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null) => Task.FromResult(IPRO.Email.EmailSendResult.Sent());
        public Task<bool> SendBulkAsync(IEnumerable<IPRO.Email.EmailRecipient> r, string s, string h, string? t = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string a, string b, string c, object d) => Task.FromResult(true);
    }

    // The billing service as the job sees it: the first stage of the first run waits until the test lets it go.
    private sealed class HeldBilling : IBillingService
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Order = new();
        public int CatchUps;

        public async Task<int> CatchUpLostActivationsAsync()
        {
            Order.Enqueue("CatchUp");
            Interlocked.Increment(ref CatchUps);
            Entered.TrySetResult();
            await Release.Task;
            return 0;
        }
        public Task<int> ProcessDueSubscriptionChangesAsync() { Order.Enqueue("ProcessDue"); return Task.FromResult(0); }
        public Task<int> NotifyBillingIssuesAsync() { Order.Enqueue("Notify"); return Task.FromResult(0); }
        public Task<int> ReconcileDuplicateActiveSubscriptionsAsync() { Order.Enqueue("ReconcileDuplicates"); return Task.FromResult(0); }
        public Task<int> ReconcileActiveSubscriptionsWithPayPalAsync() { Order.Enqueue("ReconcilePayPal"); return Task.FromResult(0); }

        // Members the job never touches.
        public Task<IPRO.Entities.Billing?> GetActiveSubscriptionAsync(int userId) => throw new NotSupportedException();
        public Task<BillingChangeResult> CreateSubscriptionAsync(int userId, int billingRuleId, BillingPeriod period, string returnUrl, string cancelUrl, string? downgradeMode = null) => throw new NotSupportedException();
        public Task<BillingChangeResult> ResumePaymentAsync(int userId, int invoiceId, string returnUrl, string cancelUrl) => throw new NotSupportedException();
        public Task<BillingChangeResult> CapturePaymentAsync(int userId, string orderId) => throw new NotSupportedException();
        public Task<SubscriptionChange?> GetPendingChangeAsync(int userId) => throw new NotSupportedException();
        public Task<BillingChangeResult> CancelScheduledChangeAsync(int userId) => throw new NotSupportedException();
        public Task<BillingIssue?> GetBillingIssueAsync(int userId) => throw new NotSupportedException();
        public Task<bool> CancelPendingPaymentAsync(int userId, int invoiceId) => throw new NotSupportedException();
        public Task<bool> CancelPendingPaymentByOrderAsync(int userId, string orderId) => throw new NotSupportedException();
        public Task<bool> CancelSubscriptionAsync(int userId) => throw new NotSupportedException();
        public Task<bool> HandleWebhookAsync(string eventType, string payload, PayPalWebhookHeaders headers, decimal amount) => throw new NotSupportedException();
        public Task<PayPalPlanSyncResult> SyncPayPalPlansAsync(int billingRuleId) => throw new NotSupportedException();
        public Task<PayPalPlanSyncResult> SyncDailyTestPlanAsync(int billingRuleId) => throw new NotSupportedException();
        public Task<BillingChangeResult> EmailPaidInvoiceAsync(int invoiceId, bool force = false) => throw new NotSupportedException();
        public Task<List<Invoice>> GetInvoicesAsync(int userId) => throw new NotSupportedException();
        public Task<List<BillingRule>> GetPackagesAsync() => throw new NotSupportedException();
        public Task<PromotionCode?> ValidatePromotionCodeAsync(string? code, int billingRuleId, int? agentId = null) => throw new NotSupportedException();
    }
}
