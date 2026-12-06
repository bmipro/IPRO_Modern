using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Core.Cryptography;
using IPRO.Billing;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// Batch 16, group R (2026-12-03).
// 683 (audit 2026-11-26, B01-27): the billing-issue email put the adviser's name and the package name into HTML as typed.
// 683 (B01-30): when PayPal refused to start a payment, its raw reply (debug id, plan ids) was shown to the adviser.
// TODO 707 (5): NFLD and PQ were not read as provinces, so those advisers were taxed at 0%.
// TODO 714 (1, 2): the vault reader gets short tries, and every key in the ring is opened once soon after start.
public class Batch16BillingKeysTests : IDisposable
{
    private const string FixedPayPalSentence = "PayPal could not start the payment just now. Nothing was charged; please try again in a few minutes.";
    private static readonly Uri VaultKey = new("https://ipro-test-keys.vault.azure.net/keys/dataprotection");
    private readonly DirectoryInfo _folder = new(Path.Combine(Path.GetTempPath(), "ipro714-" + Guid.NewGuid().ToString("N")[..12]));

    public void Dispose()
    {
        _folder.Refresh();
        if (_folder.Exists) _folder.Delete(recursive: true);
    }

    // ------------------------------------------------------------------ B01-27 --

    [Fact]
    public void B01_27_the_billing_issue_email_encodes_the_name_and_the_package_name()
    {
        var build = typeof(PayPalBillingService).GetMethod("BuildBillingIssueEmailHtml", BindingFlags.NonPublic | BindingFlags.Static)!;
        var html = (string)build.Invoke(null, new object[] { "A & B <x>", "Gold & <b>Plus</b>", "67.80 CAD", BillingStatus.Failed, true })!;

        Assert.Contains("Hello A &amp; B &lt;x&gt;,", html);
        Assert.Contains("<strong>Gold &amp; &lt;b&gt;Plus&lt;/b&gt;</strong>", html);
        Assert.DoesNotContain("<x>", html);
        Assert.DoesNotContain("<b>Plus</b>", html);
    }

    // ------------------------------------------------------------------ B01-30 --

    [Fact]
    public async Task B01_30_a_refused_PayPal_subscription_shows_a_plain_sentence_and_logs_the_detail()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, ruleId) = await SeedAgentWithPlanAsync(db);
        var logger = new CapturingLogger<PayPalBillingService>();

        var result = await new PayPalBillingService(
                new UnitOfWork(db), db, new RefusingHttpClientFactory(), new StubEmailService(),
                Options.Create(new PayPalSettings { ClientId = "test-client", ClientSecret = "test-secret" }),
                new ConfigurationBuilder().Build(), logger)
            .CreateSubscriptionAsync(agentId, ruleId, BillingPeriod.Monthly, "https://x/r", "https://x/c");

        Assert.False(result.Success);
        Assert.Equal(FixedPayPalSentence, result.Message);
        Assert.DoesNotContain("debug_id", result.Message);
        // The detail is not lost: it is in the log, with the exception.
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Exception != null && e.Exception.ToString().Contains("debug_id"));
    }

    [Fact]
    public void B01_30_neither_PayPal_start_puts_the_raw_error_in_the_adviser_message()
    {
        var source = File.ReadAllText(RepoFile(@"src\IPRO.Billing\PayPalBillingService.cs"));
        Assert.DoesNotContain("could not be started: {ex.Message}", source);
        Assert.DoesNotContain("PayPal checkout could not be started", source);
        // The subscription door says the fixed sentence, as the setup fee already did. (683 B01-21: the one-time order
        // door for plan changes was removed, so one is left.)
        var at = 0;
        var count = 0;
        while ((at = source.IndexOf("BillingChangeResult.Failed(\"" + FixedPayPalSentence + "\")", at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at++;
        }
        Assert.Equal(1, count);
    }

    // ------------------------------------------------------------------ TODO 707 (5) --

    [Fact]
    public void Billing_reads_NFLD_and_PQ_as_provinces()
    {
        Assert.Equal("NL", PayPalBillingService.NormalizeProvince("NFLD"));
        Assert.Equal("NL", PayPalBillingService.NormalizeProvince(" nfld "));
        Assert.Equal("QC", PayPalBillingService.NormalizeProvince("PQ"));
        Assert.Equal("QC", PayPalBillingService.NormalizeProvince("pq"));
    }

    // ------------------------------------------------------------------ TODO 714 (1) --

    [Fact]
    public void The_vault_reader_gives_up_on_a_try_after_ten_seconds_and_tries_again()
    {
        var options = KeyVaultRetry.Options();
        Assert.Equal(RetryMode.Exponential, options.Retry.Mode);
        Assert.Equal(5, options.Retry.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(10), options.Retry.NetworkTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), options.Retry.MaxDelay);

        var program = File.ReadAllText(RepoFile(@"src\IPRO.Web\Program.cs"));
        Assert.Contains("ManagedIdentityId.SystemAssigned), IPRO.Web.Infrastructure.KeyVaultRetry.Options()));", program);
    }

    // ------------------------------------------------------------------ TODO 714 (2) --

    [Fact]
    public void Every_key_that_opens_is_counted_and_none_is_reported()
    {
        var vault = new StandInVault();
        Guid keyId;
        using (var provider = Provider(vault))
            keyId = MakeKey(provider);

        using var again = Provider(vault);
        var report = CheckService(again, new CapturingLogger<KeyRingCheckService>()).CheckNow();

        Assert.True(report.AllOpen);
        Assert.Equal(1, report.Opened);
        Assert.NotEqual(Guid.Empty, keyId);
    }

    [Fact]
    public void A_key_locked_with_another_vault_key_is_named_in_an_Error_and_not_called_unreached()
    {
        Guid keyId;
        using (var maker = Provider(new StandInVault()))
            keyId = MakeKey(maker);

        // The same ring read with a different vault key: the key is there, but it cannot be opened.
        using var reader = Provider(new StandInVault());
        var logger = new CapturingLogger<KeyRingCheckService>();
        var service = CheckService(reader, logger);
        var report = service.CheckNow();

        var failure = Assert.Single(report.Failures);
        Assert.Equal(keyId, failure.KeyId);
        Assert.False(failure.NotReached);
        Assert.False(service.Report(report, attempt: 1));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(keyId.ToString()));
    }

    [Fact]
    public void A_vault_that_does_not_answer_is_reported_as_unreached()
    {
        Guid keyId;
        var vault = new StandInVault();
        using (var maker = Provider(vault))
            keyId = MakeKey(maker);

        vault.NoAnswer = true;
        using var reader = Provider(vault);
        var report = CheckService(reader, new CapturingLogger<KeyRingCheckService>()).CheckNow();

        var failure = Assert.Single(report.Failures);
        Assert.Equal(keyId, failure.KeyId);
        Assert.True(failure.NotReached);
    }

    [Fact]
    public void A_revoked_key_is_not_checked()
    {
        Guid keyId;
        using (var maker = Provider(new StandInVault()))
            keyId = MakeKey(maker);

        using var reader = Provider(new StandInVault());
        reader.GetRequiredService<IKeyManager>().RevokeKey(keyId, "test");
        var report = CheckService(reader, new CapturingLogger<KeyRingCheckService>()).CheckNow();

        Assert.True(report.AllOpen);
        Assert.Equal(0, report.Opened);
    }

    [Fact]
    public void The_check_is_registered_for_every_portal_not_only_where_a_vault_is_set()
    {
        var program = File.ReadAllText(RepoFile(@"src\IPRO.Web\Program.cs")).Replace("\r\n", "\n");
        var line = "builder.Services.AddHostedService<IPRO.Web.Infrastructure.KeyRingCheckService>();";
        var registered = program.IndexOf(line, StringComparison.Ordinal);
        var appServiceOnly = program.IndexOf("if (keyFolder != null && !string.IsNullOrWhiteSpace(keyCopyName) && !string.IsNullOrWhiteSpace(keyCopyStorage))", StringComparison.Ordinal);
        var blockEnd = program.IndexOf("            sharedKeyFolder));\n}\n", StringComparison.Ordinal);
        Assert.True(registered > 0, "the key check is registered");
        Assert.True(appServiceOnly > 0 && blockEnd > appServiceOnly && registered > blockEnd, "outside the App Service-only block");
        Assert.Equal(TimeSpan.FromSeconds(30), KeyRingCheckService.FirstCheckAfter);
    }

    // ---- harness ------------------------------------------------------------------------------

    private ServiceProvider Provider(StandInVault vault)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var dataProtection = services.AddDataProtection().SetApplicationName("ipro714-test").PersistKeysToFileSystem(_folder);
        KeyRingVault.Use(dataProtection, VaultKey, vault);
        return services.BuildServiceProvider();
    }

    private static Guid MakeKey(IServiceProvider provider)
    {
        provider.GetDataProtector("ipro714").Protect("hello");
        return provider.GetRequiredService<IKeyManager>().GetAllKeys().Single().KeyId;
    }

    private static KeyRingCheckService CheckService(IServiceProvider provider, ILogger<KeyRingCheckService> logger) => new(provider, logger);

    private static async Task<(int AgentId, int RuleId)> SeedAgentWithPlanAsync(IPRODbContext db)
    {
        if (!await db.ProvinceTaxRates.AnyAsync(t => t.ProvinceCode == "ON"))
            db.Add(new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "Ontario", Rate = 0.13m, TaxLabel = "ON 13% HST", IsActive = true });
        var rule = new BillingRule
        {
            PackageName = $"B16-{Guid.NewGuid():N}"[..20],
            MonthlyPrice = 40m,
            AnnualPrice = 400m,
            SetupFee = 150m,
            IsActive = true,
            PayPalMonthlyPlanId = "P-B16-M",
            PayPalAnnualPlanId = "P-B16-A"
        };
        db.Add(rule);
        await db.SaveChangesAsync();

        var agent = new AgentUser
        {
            UserName = $"b16-{Guid.NewGuid():N}"[..20],
            Email = $"b16-{Guid.NewGuid():N}"[..12] + "@example.test",
            FirstName = "Pat",
            LastName = "Sample",
            DomainName = $"b16-{Guid.NewGuid():N}"[..24],
            Country = "Canada",
            Province = "Ontario",
            PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();

        // The same shape BillingWaveTests' H6 tests reach PayPal with: a finished convert, then a new sign-up.
        db.Add(new SubscriptionChange
        {
            AgentUserId = agent.Id,
            RequestedBillingRuleId = rule.Id,
            ChangeType = SubscriptionChangeType.Downgrade,
            Status = SubscriptionChangeStatus.Applied,
            ProratedCredit = 250m,
            EffectiveDate = DateTime.UtcNow.AddDays(-1),
            AppliedAt = DateTime.UtcNow.AddDays(-1),
            CreatedAt = DateTime.UtcNow.AddDays(-2)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (agent.Id, rule.Id);
    }

    private static string RepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return Path.Combine(dir!, relative);
    }

    // PayPal's refusal, the way it arrives: an error carrying its debug id.
    private sealed class RefusingHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new RefuseHandler());

        private sealed class RefuseHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => throw new HttpRequestException("{\"name\":\"INVALID_REQUEST\",\"debug_id\":\"b16test0001\"}");
        }
    }

    private sealed class StubEmailService : IPRO.Email.IEmailService
    {
        public Task<bool> SendAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null) => Task.FromResult(true);
        public Task<IPRO.Email.EmailSendResult> SendDetailedAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null) => Task.FromResult(IPRO.Email.EmailSendResult.Sent());
        public Task<bool> SendBulkAsync(IEnumerable<IPRO.Email.EmailRecipient> r, string s, string h, string? t = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string a, string b, string c, object d) => Task.FromResult(true);
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
    }

    // Wrap and unwrap with an RSA key held in memory, as Key Vault does with the key it never lets out. A new stand-in
    // holds a new RSA key, so a ring locked by one cannot be opened by another. NoAnswer: the vault does not answer.
    private sealed class StandInVault : IKeyEncryptionKeyResolver, IKeyEncryptionKey
    {
        private readonly RSA _rsa = RSA.Create(2048);
        public bool NoAnswer { get; set; }
        public string KeyId => VaultKey + "/0123456789abcdef";

        public IKeyEncryptionKey Resolve(string keyId, CancellationToken cancellationToken = default) => this;
        public Task<IKeyEncryptionKey> ResolveAsync(string keyId, CancellationToken cancellationToken = default) => Task.FromResult<IKeyEncryptionKey>(this);

        public byte[] WrapKey(string algorithm, ReadOnlyMemory<byte> key, CancellationToken cancellationToken = default) =>
            _rsa.Encrypt(key.ToArray(), RSAEncryptionPadding.OaepSHA1);

        public Task<byte[]> WrapKeyAsync(string algorithm, ReadOnlyMemory<byte> key, CancellationToken cancellationToken = default) =>
            Task.FromResult(WrapKey(algorithm, key, cancellationToken));

        public byte[] UnwrapKey(string algorithm, ReadOnlyMemory<byte> encryptedKey, CancellationToken cancellationToken = default)
        {
            if (NoAnswer) throw new HttpRequestException("the vault did not answer");
            return _rsa.Decrypt(encryptedKey.ToArray(), RSAEncryptionPadding.OaepSHA1);
        }

        public Task<byte[]> UnwrapKeyAsync(string algorithm, ReadOnlyMemory<byte> encryptedKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(UnwrapKey(algorithm, encryptedKey, cancellationToken));
    }
}
