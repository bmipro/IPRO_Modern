using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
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

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 17, group S: PayPal billing.
// B01-19  a late or re-sent SUSPENDED notice no longer turns a recovered subscription Failed.
// B01-22  amounts sent to PayPal are written with a point whatever the server's language.
// B01-23  a plan-change completion reminder that was not sent is not recorded as sent.
// B01-28  a token PayPal refuses (401) is dropped, and the call is sent again once with a new one.
public class Batch17BillingTests
{
    // ============================================================================================ B01-19 ==

    [Fact]
    public async Task B0119_a_suspended_notice_for_a_subscription_PayPal_reports_active_leaves_it_active()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var billingId = await SeedActiveBillingAsync(db, "I-B0119ACTIVE");
        var paypal = new ScriptedPayPal();
        paypal.Status["I-B0119ACTIVE"] = "ACTIVE";

        Assert.True(await NewService(db, paypal).HandleSubscriptionCancelledWebhookAsync("I-B0119ACTIVE", BillingStatus.Failed));
        db.ChangeTracker.Clear();

        // Before the fix the notice was applied without asking: the adviser whose payment had recovered was locked out.
        var billing = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == billingId);
        Assert.Equal(BillingStatus.Active, billing.Status);
        Assert.Null(billing.CancelledAt);
        Assert.Contains(paypal.Asked, a => a.StartsWith("I-B0119ACTIVE ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task B0119_a_suspended_notice_PayPal_confirms_still_marks_the_subscription_failed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var billingId = await SeedActiveBillingAsync(db, "I-B0119SUSP");
        var paypal = new ScriptedPayPal();
        paypal.Status["I-B0119SUSP"] = "SUSPENDED";

        Assert.True(await NewService(db, paypal).HandleSubscriptionCancelledWebhookAsync("I-B0119SUSP", BillingStatus.Failed));
        db.ChangeTracker.Clear();

        var billing = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == billingId);
        Assert.Equal(BillingStatus.Failed, billing.Status);
        Assert.NotNull(billing.CancelledAt);
    }

    [Fact]
    public async Task B0119_a_suspended_notice_when_PayPal_cannot_be_reached_changes_nothing_and_leaves_it_to_the_hourly_check()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var billingId = await SeedActiveBillingAsync(db, "I-B0119DOWN");
        var paypal = new ScriptedPayPal();
        paypal.Status["I-B0119DOWN"] = "THROW";

        Assert.True(await NewService(db, paypal).HandleSubscriptionCancelledWebhookAsync("I-B0119DOWN", BillingStatus.Failed));
        db.ChangeTracker.Clear();

        Assert.Equal(BillingStatus.Active, (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == billingId)).Status);
    }

    // ============================================================================================ B01-22 ==

    [Fact]
    public async Task B0122_plan_amounts_go_to_PayPal_with_a_point_when_the_server_writes_numbers_with_a_comma()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var rule = new BillingRule
        {
            PackageName = $"B17-{Guid.NewGuid():N}"[..20],
            MonthlyPrice = 40m, AnnualPrice = 0m, SetupFee = 0m, IsActive = true
        };
        db.Add(rule);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var paypal = new ScriptedPayPal();

        // A culture that writes 40.00 as "40,00", as fr-CA does.
        var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberDecimalSeparator = ",";
        comma.NumberFormat.NumberGroupSeparator = " ";
        var before = CultureInfo.CurrentCulture;
        PayPalPlanSyncResult result;
        try
        {
            CultureInfo.CurrentCulture = comma;
            result = await NewService(db, paypal).SyncPayPalPlansAsync(rule.Id);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        Assert.True(result.Success, result.Message);
        var plan = Assert.Single(paypal.PlanBodies);
        Assert.Contains("\"value\":\"40.00\"", plan);
        Assert.DoesNotContain("40,00", plan);
    }

    [Fact]
    public void B0122_no_amount_in_the_billing_code_is_written_with_the_servers_culture()
    {
        var folder = RepoFile(@"src\IPRO.Billing");
        foreach (var file in System.IO.Directory.GetFiles(folder, "*.cs"))
        {
            var source = System.IO.File.ReadAllText(file);
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(source, @"\.ToString\(""0\.00""\)"),
                $"{System.IO.Path.GetFileName(file)} formats an amount without CultureInfo.InvariantCulture");
        }
    }

    // ============================================================================================ B01-23 ==

    [Fact]
    public async Task B0123_a_completion_reminder_that_was_not_sent_is_not_recorded_and_goes_out_on_the_next_run()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, changeId) = await SeedUnansweredDowngradeAsync(db, daysAgo: 4);
        var email = new FlakyEmail { FailuresLeft = 1 };

        await NewService(db, new ScriptedPayPal(), email, payPalConfigured: false).NotifyBillingIssuesAsync();
        db.ChangeTracker.Clear();

        // Before the fix the failed send was recorded as the day-3 reminder, and no run sent it again.
        Assert.Equal(1, email.Attempts);
        Assert.False(await ReminderLoggedAsync(db, agentId, changeId, 3));

        await NewService(db, new ScriptedPayPal(), email, payPalConfigured: false).NotifyBillingIssuesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(2, email.Attempts);
        Assert.True(await ReminderLoggedAsync(db, agentId, changeId, 3));

        // Sent once: the record now stops a third send.
        await NewService(db, new ScriptedPayPal(), email, payPalConfigured: false).NotifyBillingIssuesAsync();
        Assert.Equal(2, email.Attempts);
    }

    [Fact]
    public async Task B0123_a_completion_reminder_refused_for_good_is_recorded_and_not_sent_again_every_run()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, changeId) = await SeedUnansweredDowngradeAsync(db, daysAgo: 4);
        var email = new FlakyEmail { FailuresLeft = 5, Permanent = true };

        await NewService(db, new ScriptedPayPal(), email, payPalConfigured: false).NotifyBillingIssuesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(1, email.Attempts);
        Assert.True(await ReminderLoggedAsync(db, agentId, changeId, 3));

        // Batch 17 review: a refused address is not tried again on every run for 30 days.
        await NewService(db, new ScriptedPayPal(), email, payPalConfigured: false).NotifyBillingIssuesAsync();
        Assert.Equal(1, email.Attempts);
    }

    // ============================================================================================ B01-28 ==

    [Fact]
    public async Task B0128_a_token_PayPal_refuses_is_dropped_and_the_call_is_sent_again_once_with_a_new_one()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var paypal = new ScriptedPayPal { PayerId = "PAYER-B0128" };
        paypal.Status["I-B0128"] = "ACTIVE";
        paypal.RefusedTokens.Add("token-1");          // PayPal revoked the first token after issuing it
        var tokens = new PayPalAccessTokens();

        var first = await NewService(db, paypal, tokens: tokens).PayerAsync("I-B0128");

        Assert.True(first.Reached);
        Assert.Equal("PAYER-B0128", first.PayerId);
        Assert.Equal(2, paypal.TokenRequests);
        Assert.Equal(new[] { "I-B0128 token-1", "I-B0128 token-2" }, paypal.Asked.ToArray());

        // The new token is the one kept: the next call uses it and asks for no other.
        var second = await NewService(db, paypal, tokens: tokens).PayerAsync("I-B0128");
        Assert.True(second.Reached);
        Assert.Equal(2, paypal.TokenRequests);
        Assert.Equal("I-B0128 token-2", paypal.Asked.Last());
    }

    [Fact]
    public async Task B0128_a_second_refusal_is_not_sent_a_third_time()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var paypal = new ScriptedPayPal { PayerId = "PAYER-B0128" };
        paypal.Status["I-B0128X"] = "ACTIVE";
        paypal.RefusedTokens.Add("token-1");
        paypal.RefusedTokens.Add("token-2");

        var answer = await NewService(db, paypal).PayerAsync("I-B0128X");

        Assert.False(answer.Reached);
        Assert.Equal(2, paypal.Asked.Count);
        Assert.Equal(2, paypal.TokenRequests);
    }

    [Fact]
    public async Task B0128_dropping_a_refused_token_never_drops_a_newer_one_or_another_key()
    {
        var tokens = new PayPalAccessTokens();
        Task<(string, int)> Fetch(string token) => Task.FromResult((token, 32400));

        Assert.Equal("one", await tokens.GetAsync("k", () => Fetch("one")));
        tokens.Invalidate("k", "one");
        Assert.Equal("two", await tokens.GetAsync("k", () => Fetch("two")));

        tokens.Invalidate("k", "one");                 // a late refusal of the old token
        Assert.Equal("two", await tokens.GetAsync("k", () => Fetch("three")));
        tokens.Invalidate("other", "two");             // the same token under another key
        Assert.Equal("two", await tokens.GetAsync("k", () => Fetch("four")));
    }

    // ============================================================================================ plumbing ==

    private static PayPalBillingService NewService(IPRODbContext db, ScriptedPayPal paypal, IPRO.Email.IEmailService? email = null,
        bool payPalConfigured = true, PayPalAccessTokens? tokens = null) => new(
        new UnitOfWork(db), db, paypal, email ?? new FlakyEmail(),
        Options.Create(payPalConfigured
            ? new PayPalSettings { ClientId = "test-client", ClientSecret = "test-secret" }
            : new PayPalSettings()),
        new ConfigurationBuilder().Build(),
        NullLogger<PayPalBillingService>.Instance,
        tokens);

    private static async Task<(int RuleId, int AgentId)> SeedRuleAndAgentAsync(IPRODbContext db, string firstName)
    {
        var rule = new BillingRule { PackageName = $"B17-{Guid.NewGuid():N}"[..20], MonthlyPrice = 40m, AnnualPrice = 400m, IsActive = true };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"b17-{Guid.NewGuid():N}"[..20],
            Email = $"b17-{Guid.NewGuid():N}"[..12] + "@example.com",
            FirstName = firstName, LastName = "Example",
            DomainName = $"b17-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario", PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return (rule.Id, agent.Id);
    }

    private static async Task<int> SeedActiveBillingAsync(IPRODbContext db, string subscriptionId)
    {
        var (ruleId, agentId) = await SeedRuleAndAgentAsync(db, "Recovered");
        var billing = new IPRO.Entities.Billing
        {
            AgentUserId = agentId,
            BillingRuleId = ruleId,
            PayPalSubscriptionId = subscriptionId,
            Amount = 40m,
            Currency = "CAD",
            Status = BillingStatus.Active,
            Period = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow.AddDays(-40),
            NextBillingDate = DateTime.UtcNow.AddDays(20),
            CreatedAt = DateTime.UtcNow.AddDays(-40)
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return billing.Id;
    }

    // A scheduled downgrade applied daysAgo, the old subscription cancelled, and nothing done since (as
    // BillingWaveTests.M16_a_scheduled_downgrade_left_unanswered_is_still_dunned seeds it).
    private static async Task<(int AgentId, int ChangeId)> SeedUnansweredDowngradeAsync(IPRODbContext db, int daysAgo)
    {
        var (ruleId, agentId) = await SeedRuleAndAgentAsync(db, "Unanswered");
        var change = new SubscriptionChange
        {
            AgentUserId = agentId,
            RequestedBillingRuleId = ruleId,
            ChangeType = SubscriptionChangeType.Downgrade,
            Status = SubscriptionChangeStatus.Applied,
            ProratedCredit = 0m,
            Period = BillingPeriod.Monthly,
            EffectiveDate = DateTime.UtcNow.AddDays(-daysAgo),
            AppliedAt = DateTime.UtcNow.AddDays(-daysAgo),
            CreatedAt = DateTime.UtcNow.AddDays(-daysAgo - 6)
        };
        db.Add(change);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (agentId, change.Id);
    }

    private static Task<bool> ReminderLoggedAsync(IPRODbContext db, int agentId, int changeId, int day) =>
        db.OperateLogs.AsNoTracking().AnyAsync(l =>
            l.AgentUserId == agentId && l.Action == "DowngradeCompletionReminder" && l.Description == $"Change:{changeId}:Day:{day}");

    private static string RepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "IPRO.sln")))
            dir = System.IO.Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return System.IO.Path.Combine(dir!, relative);
    }

    // PayPal as these tests need it: tokens (token-1, token-2, ...), a subscription's status and payer (or a thrown
    // error), a product and a plan (the plan's body is kept), and a 401 for any token in RefusedTokens.
    private sealed class ScriptedPayPal : IHttpClientFactory
    {
        public readonly Dictionary<string, string> Status = new();
        public readonly HashSet<string> RefusedTokens = new();
        public readonly ConcurrentQueue<string> Asked = new();          // "<subscription id> <token sent>"
        public readonly ConcurrentQueue<string> PlanBodies = new();
        public string PayerId = string.Empty;
        public int TokenRequests;
        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler : HttpMessageHandler
        {
            private readonly ScriptedPayPal _owner;
            public Handler(ScriptedPayPal owner) => _owner = owner;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url.Contains("/v1/oauth2/token"))
                {
                    var n = Interlocked.Increment(ref _owner.TokenRequests);
                    return Json($"{{\"access_token\":\"token-{n}\",\"expires_in\":32400}}");
                }

                var bearer = request.Headers.Authorization?.Parameter ?? string.Empty;
                if (request.Method == HttpMethod.Get && url.Contains("/v1/billing/subscriptions/"))
                {
                    var id = url.Split('/')[^1];
                    _owner.Asked.Enqueue($"{id} {bearer}");
                }
                if (_owner.RefusedTokens.Contains(bearer))
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                if (request.Method == HttpMethod.Post && url.EndsWith("/v1/catalogs/products", StringComparison.Ordinal))
                {
                    return Json("{\"id\":\"PROD-B17\"}");
                }
                if (request.Method == HttpMethod.Post && url.EndsWith("/v1/billing/plans", StringComparison.Ordinal))
                {
                    _owner.PlanBodies.Enqueue(await request.Content!.ReadAsStringAsync(ct));
                    return Json("{\"id\":\"P-B17-NEW\"}");
                }
                if (request.Method == HttpMethod.Get && url.Contains("/v1/billing/subscriptions/"))
                {
                    var id = url.Split('/')[^1];
                    if (_owner.Status.TryGetValue(id, out var status))
                    {
                        if (status == "THROW") throw new HttpRequestException("scripted outage");
                        return Json($"{{\"status\":\"{status}\",\"subscriber\":{{\"payer_id\":\"{_owner.PayerId}\"}}}}");
                    }
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    // Fails the first FailuresLeft detailed sends (a provider outage), then sends. Counts every detailed send.
    private sealed class FlakyEmail : IPRO.Email.IEmailService
    {
        public int FailuresLeft;
        public int Attempts;
        public bool Permanent;
        public Task<bool> SendAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null) => Task.FromResult(true);
        public Task<IPRO.Email.EmailSendResult> SendDetailedAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null)
        {
            Attempts++;
            if (FailuresLeft > 0)
            {
                FailuresLeft--;
                return Task.FromResult(Permanent
                    ? IPRO.Email.EmailSendResult.Failed("The address was refused.")
                    : IPRO.Email.EmailSendResult.FailedTransient("The email provider did not answer."));
            }
            return Task.FromResult(IPRO.Email.EmailSendResult.Sent());
        }
        public Task<bool> SendBulkAsync(IEnumerable<IPRO.Email.EmailRecipient> r, string s, string h, string? t = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string a, string b, string c, object d) => Task.FromResult(true);
    }
}
