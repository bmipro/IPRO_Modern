using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 25, group A: the key ring, start-up, domains and the free-address certificate.
//   KEY-6   decision 53: with Key Vault set, an empty key folder is not filled from a copy that holds an unlocked key,
//           and the portal does not start
//   D02-13  TODO 737 (9): the start-up repair builds an index under the longer limit, and all the builds of one start
//           share one allowance of two minutes
//   W12-12  TODO 737 (12): the short-address rule reads the platform's address through WebAppUrlHelper
//   U01-20  decision 51 and U01-23 (TODO 737 (8)) are in Batch25StartDomainTests below (they set process-wide seams).
public class Batch25StartTests : IDisposable
{
    private static readonly XNamespace Dp = "http://schemas.asp.net/2015/03/dataProtection";
    private const string KeyA = "key-25000000-0000-0000-0000-00000000000a";
    private const string KeyB = "key-25000000-0000-0000-0000-00000000000b";
    private readonly DirectoryInfo _folder = new(Path.Combine(Path.GetTempPath(), "ipro25-" + Guid.NewGuid().ToString("N")[..12]));

    public void Dispose()
    {
        _folder.Refresh();
        if (_folder.Exists) _folder.Delete(recursive: true);
    }

    // ---- KEY-6 (decision 53) ----------------------------------------------------------------------------------

    [Fact]
    public void With_the_vault_set_an_unlocked_key_in_the_copy_is_not_taken_and_the_read_is_refused()
    {
        var copy = new MemoryCopy();
        copy.Put(KeyA, LockedKey(KeyA));
        copy.Put(KeyB, PlainKey(KeyB));
        var ring = Ring(copy, vaultIsSet: true);

        var refused = Assert.Throws<KeyRingRefusedException>(() => ring.GetAllElements());

        Assert.Equal(new[] { KeyB }, refused.UnlockedKeys);
        Assert.Contains("does not start", refused.Message);
        Assert.Contains(KeyB, refused.Message);
        Assert.Same(refused, ring.Refused);
        // Nothing was put back, not even the locked key beside it: the folder is as it was.
        Assert.Empty(KeyFiles());
        // And it is refused again at the next read: no new key is made in between.
        Assert.Throws<KeyRingRefusedException>(() => ring.GetAllElements());
        Assert.Empty(KeyFiles());
    }

    [Fact]
    public void With_the_vault_set_a_key_written_by_hand_without_the_plain_secret_mark_is_refused_too()
    {
        var copy = new MemoryCopy();
        copy.Put(KeyA, UnmarkedKey(KeyA));

        Assert.Throws<KeyRingRefusedException>(() => Ring(copy, vaultIsSet: true).GetAllElements());
        Assert.Empty(KeyFiles());
        Assert.True(KeyRingLocking.IsUnlockedKey(UnmarkedKey(KeyA)));
        Assert.Equal("Azure.Extensions.AspNetCore.DataProtection.Keys.AzureKeyVaultXmlDecryptor", KeyRingLocking.VaultDecryptorType);
        Assert.True(KeyRingLocking.IsUnlockedKey(PlainKey(KeyA)));
        Assert.False(KeyRingLocking.IsUnlockedKey(LockedKey(KeyA)));
    }

    [Fact]
    public void A_key_dressed_as_locked_with_a_decryptor_that_is_not_Key_Vaults_is_refused()
    {
        // Data Protection opens whatever decryptor an encryptedSecret names; NullXmlDecryptor needs no key at all.
        var dressed = new (string Why, XElement Key)[]
        {
            ("the decryptor that needs no key", WrappedKey(KeyA, "Microsoft.AspNetCore.DataProtection.XmlEncryption.NullXmlDecryptor, Microsoft.AspNetCore.DataProtection",
                new XElement("unencryptedKey", new XElement("masterKey", new XElement("value", "cGxhbnRlZA=="))))),
            ("a decryptor nobody knows", WrappedKey(KeyA, "Stand.In.Decryptor, Stand.In", new XElement("encryptedKey", new XElement("value", "eA==")))),
            ("a name that only starts like Key Vault's", WrappedKey(KeyA, KeyRingLocking.VaultDecryptorType + "Too, Some.Assembly", new XElement("encryptedKey", new XElement("value", "eA==")))),
            ("no decryptor named", Key(KeyA, new XElement(Dp + "encryptedSecret", new XElement("encryptedKey", new XElement("value", "eA=="))))),
            ("a Key Vault secret beside a master key in plain XML", Key(KeyA, new XElement("holder",
                new XElement(Dp + "encryptedSecret", new XAttribute("decryptorType", KeyRingLocking.VaultDecryptorType + ", Azure.Extensions.AspNetCore.DataProtection.Keys"),
                    new XElement("encryptedKey", new XElement("value", "eA=="))),
                new XElement("masterKey", new XElement("value", "cGxhbnRlZA=="))))),
            ("a Key Vault secret beside one for another decryptor", Key(KeyA, new XElement("holder",
                new XElement(Dp + "encryptedSecret", new XAttribute("decryptorType", KeyRingLocking.VaultDecryptorType + ", Azure.Extensions.AspNetCore.DataProtection.Keys"),
                    new XElement("encryptedKey", new XElement("value", "eA=="))),
                new XElement(Dp + "encryptedSecret", new XAttribute("decryptorType", "Microsoft.AspNetCore.DataProtection.XmlEncryption.NullXmlDecryptor, Microsoft.AspNetCore.DataProtection"),
                    new XElement("unencryptedKey", new XElement("value", "eA==")))))),
        };

        foreach (var (why, key) in dressed)
        {
            Assert.True(KeyRingLocking.IsUnlockedKey(key), why);
            var copy = new MemoryCopy();
            copy.Put(KeyA, key);
            Assert.Throws<KeyRingRefusedException>(() => Ring(copy, vaultIsSet: true).GetAllElements());
            Assert.True(KeyFiles().Length == 0, why);
        }
    }

    [Fact]
    public void A_key_locked_by_the_real_Key_Vault_encryptor_counts_as_locked_and_is_put_back()
    {
        // What production's copy holds: a key Data Protection made with the vault set, and an older key locked
        // afterwards by the lock step. Both through the real Key Vault encryptor (the vault itself is a stand-in).
        var made = new DirectoryInfo(_folder.FullName + "-made");
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            var dataProtection = services.AddDataProtection().SetApplicationName("ipro25-test").PersistKeysToFileSystem(made);
            KeyRingVault.Use(dataProtection, VaultKey, new StandInVault());
            using var provider = services.BuildServiceProvider();

            provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("IPRO.Batch25.Test").Protect("made with the vault set");
            var file = Directory.GetFiles(made.FullName, "key-*.xml").Single();
            var newKey = XElement.Load(file);
            Assert.False(KeyRingLocking.IsUnlockedKey(newKey), "a key made with the vault set");
            Assert.Contains(KeyRingLocking.VaultDecryptorType, newKey.ToString());

            var encryptor = provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlEncryptor;
            Assert.NotNull(encryptor);
            var lockedLater = KeyRingLocking.Lock(PlainKey(KeyB), encryptor!);
            Assert.False(KeyRingLocking.IsUnlockedKey(lockedLater), "an older key locked by the lock step");

            var copy = new MemoryCopy();
            copy.Put(Path.GetFileNameWithoutExtension(file), newKey);
            copy.Put(KeyB, lockedLater);
            var ring = Ring(copy, vaultIsSet: true);
            Assert.Equal(2, ring.GetAllElements().Count);
            Assert.Null(ring.Refused);
            Assert.Equal(2, KeyFiles().Length);
        }
        finally
        {
            made.Refresh();
            if (made.Exists) made.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_host_whose_key_ring_is_refused_does_not_start()
    {
        var planted = new MemoryCopy();
        planted.Put(KeyA, PlainKey(KeyA));
        var ring = Ring(planted, vaultIsSet: true);
        using var host = new HostBuilder().ConfigureServices(services =>
        {
            services.AddSingleton<IOptions<KeyManagementOptions>>(Options.Create(new KeyManagementOptions { XmlRepository = ring }));
            services.AddHostedService<KeyRingRefusalService>();
        }).Build();

        await Assert.ThrowsAsync<KeyRingRefusedException>(() => host.StartAsync());
        Assert.Empty(KeyFiles());
    }

    [Fact]
    public void With_the_vault_set_a_copy_whose_keys_are_all_locked_is_put_back_as_before()
    {
        var copy = new MemoryCopy();
        copy.Put(KeyA, LockedKey(KeyA));
        copy.Put(KeyB, LockedKey(KeyB));
        copy.Put("revocation-20261207T000000Z", new XElement("revocation", new XAttribute("version", "1")));
        var ring = Ring(copy, vaultIsSet: true);

        var read = ring.GetAllElements();

        Assert.Equal(3, read.Count);
        Assert.Equal(3, KeyFiles().Length);
        Assert.Null(ring.Refused);
    }

    [Fact]
    public void Without_the_vault_setting_an_unlocked_key_in_the_copy_is_put_back_as_before()
    {
        var copy = new MemoryCopy();
        copy.Put(KeyA, PlainKey(KeyA));

        // The constructor every caller used before decision 53, and the new one with the vault not set.
        var before = new MirroredKeyRepository(_folder, copy, NullLoggerFactory.Instance);
        Assert.Single(before.GetAllElements());
        Assert.Single(KeyFiles());
        Assert.Null(before.Refused);

        Dispose();
        var notSet = Ring(copy, vaultIsSet: false);
        Assert.Single(notSet.GetAllElements());
        Assert.Single(KeyFiles());
    }

    [Fact]
    public void With_the_vault_set_a_folder_that_holds_a_key_is_never_refused_whatever_the_copy_holds()
    {
        // Every normal start: the folder has its key. An unlocked key only in the copy is logged and not used (681).
        var own = new MemoryCopy();
        own.Put(KeyA, LockedKey(KeyA));
        Assert.Single(Ring(own, vaultIsSet: true).GetAllElements());

        var copy = new MemoryCopy();
        copy.Put(KeyA, LockedKey(KeyA));
        copy.Put(KeyB, PlainKey(KeyB));
        var ring = Ring(copy, vaultIsSet: true);

        Assert.Single(ring.GetAllElements());
        Assert.Null(ring.Refused);
        Assert.Single(KeyFiles());
    }

    [Fact]
    public async Task A_refused_key_ring_stops_the_start_and_nothing_else_does()
    {
        // Refused: the host's start fails with the reason.
        var planted = new MemoryCopy();
        planted.Put(KeyA, PlainKey(KeyA));
        var refusedRing = Ring(planted, vaultIsSet: true);
        var stopped = await Assert.ThrowsAsync<KeyRingRefusedException>(() => RefusalService(refusedRing).StartAsync(CancellationToken.None));
        Assert.Contains("Azure__DataProtectionKeyId", stopped.Message);
        Assert.True(refusedRing.WasRead);

        // Already read (and refused) by Data Protection's own start-up step: not read a second time, still stopped.
        var readsBefore = planted.Reads;
        await Assert.ThrowsAsync<KeyRingRefusedException>(() => RefusalService(refusedRing).StartAsync(CancellationToken.None));
        Assert.Equal(readsBefore, planted.Reads);

        // Storage out of reach with an empty folder: the read fails and is tried again, as before; the start goes on.
        var unreachable = Ring(new MemoryCopy { Broken = true }, vaultIsSet: true);
        await RefusalService(unreachable).StartAsync(CancellationToken.None);
        Assert.Null(unreachable.Refused);

        // A ring that reads: the start goes on.
        var locked = new MemoryCopy();
        locked.Put(KeyA, LockedKey(KeyA));
        await RefusalService(Ring(locked, vaultIsSet: true)).StartAsync(CancellationToken.None);

        // Another kind of repository (a developer's PC): nothing is asked of it.
        await new KeyRingRefusalService(Options.Create(new KeyManagementOptions())).StartAsync(CancellationToken.None);
    }

    [Fact]
    public void The_refusal_is_wired_only_where_the_vault_is_set_and_before_the_lock_step()
    {
        var off = new ServiceCollection();
        KeyRingVault.Use(off.AddDataProtection(), keyUri: null, new NoVault());
        Assert.DoesNotContain(off, d => d.ImplementationType == typeof(KeyRingRefusalService));

        var on = new ServiceCollection();
        KeyRingVault.Use(on.AddDataProtection(), new Uri("https://ipro-test-keys.vault.azure.net/keys/dataprotection"), new NoVault());
        var hosted = on.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType).ToList();
        var refusal = hosted.IndexOf(typeof(KeyRingRefusalService));
        var lockStep = hosted.IndexOf(typeof(KeyRingLockService));
        Assert.True(refusal >= 0 && lockStep > refusal, "the refusal is registered, before the lock step");

        // Program.cs tells the ring whether the vault is set (the two lines after it are pinned by KeyVault681Tests).
        var program = Read(@"src\IPRO.Web\Program.cs");
        Assert.Contains("            keyVaultKey != null,\n            loggers,\n            sharedKeyFolder));", program);
    }

    // ---- D02-13 (TODO 737 (9)) ---------------------------------------------------------------------------------

    [Fact]
    public async Task All_index_builds_of_one_start_share_one_allowance_and_a_used_up_one_leaves_the_15_seconds()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        db.Database.SetCommandTimeout(StartupGuard.RepairTimeoutSeconds);
        var budget = new StartupGuard.IndexBuildBudget(StartupGuard.IndexBuildTimeoutSeconds);

        Assert.Equal(120, await LimitDuringAsync(db, budget));
        Assert.Equal(StartupGuard.RepairTimeoutSeconds, db.Database.GetCommandTimeout());

        // 70 seconds used by earlier builds: the next one may use the 50 that are left, not 120 again.
        budget.Spend(TimeSpan.FromSeconds(70));
        Assert.Equal(50, budget.RemainingSeconds);
        Assert.Equal(50, await LimitDuringAsync(db, budget));
        Assert.Equal(StartupGuard.RepairTimeoutSeconds, db.Database.GetCommandTimeout());

        // 10 seconds left: fewer than the ordinary limit, so the build keeps its 15 seconds.
        budget.Spend(TimeSpan.FromSeconds(40));
        Assert.Equal(10, budget.RemainingSeconds);
        Assert.Equal(StartupGuard.RepairTimeoutSeconds, await LimitDuringAsync(db, budget));

        // Used up altogether: the same, and never below zero.
        budget.Spend(TimeSpan.FromSeconds(500));
        Assert.Equal(0, budget.RemainingSeconds);
        Assert.Equal(StartupGuard.RepairTimeoutSeconds, await LimitDuringAsync(db, budget));
        Assert.Equal(StartupGuard.RepairTimeoutSeconds, db.Database.GetCommandTimeout());
    }

    [Fact]
    public async Task The_time_an_index_build_takes_is_taken_off_the_allowance_also_when_it_fails()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        db.Database.SetCommandTimeout(StartupGuard.RepairTimeoutSeconds);
        var budget = new StartupGuard.IndexBuildBudget(120);

        await StartupGuard.WithIndexBuildTimeoutAsync(db, () => Task.Delay(1200), budget);
        Assert.InRange(budget.RemainingSeconds, 115, 119);
        var afterFirst = budget.RemainingSeconds;

        await Assert.ThrowsAsync<InvalidOperationException>(() => StartupGuard.WithIndexBuildTimeoutAsync(db, async () =>
        {
            await Task.Delay(1200);
            throw new InvalidOperationException("the ALTER failed");
        }, budget));
        Assert.True(budget.RemainingSeconds < afterFirst, "a failed build is charged too");
        Assert.Equal(StartupGuard.RepairTimeoutSeconds, db.Database.GetCommandTimeout());
    }

    [Fact]
    public async Task The_start_up_repair_builds_an_index_under_the_shared_allowance()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var commands = new TimeoutLog();
        await using var db = await ContextWithAsync(testDb, commands);
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE `Batch25IndexBuild` (`Id` INT NOT NULL PRIMARY KEY, `Code` INT NOT NULL, `Other` INT NOT NULL, `Third` INT NOT NULL)");
        db.Database.SetCommandTimeout(StartupGuard.RepairTimeoutSeconds);
        var budget = new StartupGuard.IndexBuildBudget(StartupGuard.IndexBuildTimeoutSeconds);

        await StartupSchemaRepair.EnsureUniqueIndexAsync(db, "Batch25IndexBuild", "IX_Batch25IndexBuild_Code",
            "ALTER TABLE `Batch25IndexBuild` ADD INDEX `IX_Batch25IndexBuild_Code` (`Code`)", budget);

        var first = Assert.Single(commands.Alters);
        Assert.Equal(StartupGuard.IndexBuildTimeoutSeconds, first.Timeout);
        Assert.Equal(StartupGuard.RepairTimeoutSeconds, db.Database.GetCommandTimeout());

        // The allowance used up by earlier builds: the next index is built under the ordinary 15 seconds.
        budget.Spend(TimeSpan.FromSeconds(StartupGuard.IndexBuildTimeoutSeconds));
        await StartupSchemaRepair.EnsureUniqueIndexAsync(db, "Batch25IndexBuild", "IX_Batch25IndexBuild_Other",
            "ALTER TABLE `Batch25IndexBuild` ADD INDEX `IX_Batch25IndexBuild_Other` (`Other`)", budget);
        Assert.Equal(2, commands.Alters.Count);
        Assert.Equal(StartupGuard.RepairTimeoutSeconds, commands.Alters[1].Timeout);

        // Both indexes are there: asked again, nothing is built.
        await StartupSchemaRepair.EnsureUniqueIndexAsync(db, "Batch25IndexBuild", "IX_Batch25IndexBuild_Code",
            "ALTER TABLE `Batch25IndexBuild` ADD INDEX `IX_Batch25IndexBuild_Code` (`Code`)", budget);
        Assert.Equal(2, commands.Alters.Count);

        // With no allowance handed in, the repair draws on the ONE of the process. Shown by using that one up: the
        // next index is then built under the ordinary 15 seconds (an allowance of its own would give it 120). From
        // here on, index builds in this test process run under the limit they had before batch 25; no other test
        // depends on the process allowance (they hand in their own, or use the two-argument helper).
        StartupGuard.StartupIndexBuilds.Spend(TimeSpan.FromSeconds(StartupGuard.IndexBuildTimeoutSeconds));
        Assert.Equal(0, StartupGuard.StartupIndexBuilds.RemainingSeconds);
        await StartupSchemaRepair.EnsureUniqueIndexAsync(db, "Batch25IndexBuild", "IX_Batch25IndexBuild_Third",
            "ALTER TABLE `Batch25IndexBuild` ADD INDEX `IX_Batch25IndexBuild_Third` (`Third`)");
        Assert.Equal(3, commands.Alters.Count);
        Assert.Equal(StartupGuard.RepairTimeoutSeconds, commands.Alters[2].Timeout);
    }

    // ---- W12-12 (TODO 737 (12)) --------------------------------------------------------------------------------

    [Fact]
    public void The_short_address_rule_knows_the_platform_address_from_the_second_key_when_the_first_is_the_placeholder()
    {
        var placeholder = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:BaseUrl"] = "https://yourdomain.com",
            ["App:PortalBaseUrl"] = "https://portal25.example.test",
        }).Build();
        // The platform's own address is not a customer's short address (read raw, the placeholder hid it).
        Assert.False(ShortAddressRedirect.CouldBeShortAddress("portal25.example.test", placeholder));
        Assert.True(ShortAddressRedirect.CouldBeShortAddress("firm25.example.test", placeholder));

        var set = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:BaseUrl"] = "https://app25.example.test/",
        }).Build();
        Assert.False(ShortAddressRedirect.CouldBeShortAddress("app25.example.test", set));
        Assert.True(ShortAddressRedirect.CouldBeShortAddress("firm25.example.test", set));
    }

    // ---- harness -----------------------------------------------------------------------------------------------

    private MirroredKeyRepository Ring(IKeyCopyStore copy, bool vaultIsSet) => new(_folder, copy, vaultIsSet, NullLoggerFactory.Instance);

    private static KeyRingRefusalService RefusalService(MirroredKeyRepository ring) =>
        new(Options.Create(new KeyManagementOptions { XmlRepository = ring }));

    private string[] KeyFiles()
    {
        _folder.Refresh();
        return _folder.Exists ? Directory.GetFiles(_folder.FullName, "*.xml") : Array.Empty<string>();
    }

    // A key as Data Protection writes it before anything locks it: the secret in plain XML, marked.
    private static XElement PlainKey(string name) => Key(name,
        new XElement("masterKey", new XAttribute(Dp + "requiresEncryption", "true"), new XElement("value", "cGxhaW4tc2VjcmV0LWZvci1hLXRlc3Q=")));

    // The same written by hand: the secret is plain, the mark is left off.
    private static XElement UnmarkedKey(string name) => Key(name,
        new XElement("masterKey", new XElement("value", "cGxhaW4tc2VjcmV0LWZvci1hLXRlc3Q=")));

    // A key locked with the vault: the secret replaced by what the vault made of it.
    private static XElement LockedKey(string name) => WrappedKey(name,
        KeyRingLocking.VaultDecryptorType + ", Azure.Extensions.AspNetCore.DataProtection.Keys, Version=1.0.0.0, Culture=neutral, PublicKeyToken=92742159e12e44c8",
        new XElement("encryptedKey", new XElement("value", "bG9ja2VkLWZvci1hLXRlc3Q=")));

    // A key whose secret sits in an encryptedSecret that names `decryptorType`.
    private static XElement WrappedKey(string name, string decryptorType, XElement inside) => Key(name,
        new XElement(Dp + "encryptedSecret", new XAttribute("decryptorType", decryptorType), inside));

    private static XElement Key(string name, XElement secret) =>
        new("key", new XAttribute("id", name["key-".Length..]), new XAttribute("version", "1"),
            new XElement("creationDate", "2026-11-25T17:00:00Z"),
            new XElement("activationDate", "2026-11-25T17:00:00Z"),
            new XElement("expirationDate", "2027-02-23T17:00:00Z"),
            new XElement("descriptor",
                new XElement("descriptor",
                    new XElement("encryption", new XAttribute("algorithm", "AES_256_CBC")),
                    new XElement("validation", new XAttribute("algorithm", "HMACSHA256")),
                    secret)));

    private static async Task<int?> LimitDuringAsync(IPRODbContext db, StartupGuard.IndexBuildBudget budget)
    {
        int? during = null;
        await StartupGuard.WithIndexBuildTimeoutAsync(db, () =>
        {
            during = db.Database.GetCommandTimeout();
            return Task.CompletedTask;
        }, budget);
        return during;
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative)).Replace("\r\n", "\n");
    }

    // A context on the test's database with the interceptor in it (TestDatabase.CreateContext takes none).
    private static async Task<IPRODbContext> ContextWithAsync(TestDatabase testDb, IInterceptor interceptor)
    {
        string connectionString;
        await using (var plain = testDb.CreateContext())
            connectionString = plain.Database.GetConnectionString()!;
        return new IPRODbContext(new DbContextOptionsBuilder<IPRODbContext>()
            .UseMySql(connectionString, new MySqlServerVersion(new Version(8, 0, 36)))
            .AddInterceptors(interceptor)
            .Options);
    }

    // Every ALTER EF sends, with the time limit the command carried.
    private sealed class TimeoutLog : DbCommandInterceptor
    {
        public List<(string Sql, int Timeout)> Alters { get; } = new();

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Note(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }

        private void Note(DbCommand command)
        {
            if (command.CommandText.Contains("ALTER TABLE", StringComparison.Ordinal)) Alters.Add((command.CommandText, command.CommandTimeout));
        }
    }

    private sealed class MemoryCopy : IKeyCopyStore
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.OrdinalIgnoreCase);
        public bool Broken { get; set; }
        public int Reads { get; private set; }
        public void Put(string name, XElement element) => _items[name] = element.ToString();

        public IReadOnlyList<(string Name, XElement Element)> ReadAll()
        {
            Reads++;
            if (Broken) throw new IOException("storage out of reach");
            return _items.Select(kv => (kv.Key, XElement.Parse(kv.Value))).ToList();
        }

        public void Write(string name, XElement element)
        {
            if (Broken) throw new IOException("storage out of reach");
            if (!_items.ContainsKey(name)) _items[name] = element.ToString();
        }

        public int Replace(string name, XElement element)
        {
            if (Broken) throw new IOException("storage out of reach");
            _items[name] = element.ToString();
            return 0;
        }

        public int DeleteEarlierVersions(string name) => 0;
    }

    private static readonly Uri VaultKey = new("https://ipro-test-keys.vault.azure.net/keys/dataprotection");

    // Wrap and unwrap with an RSA key held in memory: what Key Vault does with the key it never lets out
    // (the same stand-in as KeyVault681Tests).
    private sealed class StandInVault : Azure.Core.Cryptography.IKeyEncryptionKeyResolver, Azure.Core.Cryptography.IKeyEncryptionKey
    {
        private readonly RSA _rsa = RSA.Create(2048);
        public string KeyId => VaultKey + "/0123456789abcdef";

        public Azure.Core.Cryptography.IKeyEncryptionKey Resolve(string keyId, CancellationToken cancellationToken = default) => this;
        public Task<Azure.Core.Cryptography.IKeyEncryptionKey> ResolveAsync(string keyId, CancellationToken cancellationToken = default) =>
            Task.FromResult<Azure.Core.Cryptography.IKeyEncryptionKey>(this);

        public byte[] WrapKey(string algorithm, ReadOnlyMemory<byte> key, CancellationToken cancellationToken = default) =>
            _rsa.Encrypt(key.ToArray(), RSAEncryptionPadding.OaepSHA1);

        public Task<byte[]> WrapKeyAsync(string algorithm, ReadOnlyMemory<byte> key, CancellationToken cancellationToken = default) =>
            Task.FromResult(WrapKey(algorithm, key, cancellationToken));

        public byte[] UnwrapKey(string algorithm, ReadOnlyMemory<byte> encryptedKey, CancellationToken cancellationToken = default) =>
            _rsa.Decrypt(encryptedKey.ToArray(), RSAEncryptionPadding.OaepSHA1);

        public Task<byte[]> UnwrapKeyAsync(string algorithm, ReadOnlyMemory<byte> encryptedKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(UnwrapKey(algorithm, encryptedKey, cancellationToken));
    }

    // Never asked anything: these tests register the services and read no key through them.
    private sealed class NoVault : Azure.Core.Cryptography.IKeyEncryptionKeyResolver
    {
        public Azure.Core.Cryptography.IKeyEncryptionKey Resolve(string keyId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("no vault in this test");

        public Task<Azure.Core.Cryptography.IKeyEncryptionKey> ResolveAsync(string keyId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("no vault in this test");
    }
}

// The domain check and the free-address certificate set process-wide seams (DomainCheckService.ResolveHook and
// ProbeHook, AzureDomainAutomationService.SiteNameProvider, FreeAddressCertificateService.Delay ...): in
// ConfigHazardTests' collection, like the other classes that set them.
//   U01-20  decision 51: while domain automation is off, a domain that is not connected yet stays waiting
//   U01-23  TODO 737 (8): a certificate an earlier run uploaded and could not bind is bound before another is ordered,
//           only when Azure lists it for exactly the wildcard name, never over a hand binding, and never in the way
//           of ordering
[Collection(ConfigHazardTests.AzureStatics)]
public class Batch25StartDomainTests : IDisposable
{
    private const string PublicAddress = "40.89.19.0";
    private const string Wildcard = "*.247advisers.com";
    private const string Bought = "ipro-production-CanadaEastwebspace-Linux-250000000000";
    private const string Own1 = "ipro-free-address-20261123-063000";
    private const string Own2 = "ipro-free-address-20270122-063000";

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve = DomainCheckService.ResolveHook;
    private readonly Func<string, CancellationToken, Task<string>>? _probe = DomainCheckService.ProbeHook;
    private readonly Func<string?> _siteName = AzureDomainAutomationService.SiteNameProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = FreeAddressCertificateService.Delay;
    private readonly Func<string, CancellationToken, Task<string?>> _served = FreeAddressCertificateService.ServedThumbprint;

    public Batch25StartDomainTests()
    {
        AzureDomainAutomationService.SiteNameProvider = () => "ipro-prod-web";
        FreeAddressCertificateService.Delay = (_, _) => Task.CompletedTask;
    }

    public void Dispose()
    {
        DomainCheckService.ResolveHook = _resolve;
        DomainCheckService.ProbeHook = _probe;
        AzureDomainAutomationService.SiteNameProvider = _siteName;
        FreeAddressCertificateService.Delay = _delay;
        FreeAddressCertificateService.ServedThumbprint = _served;
    }

    // ---- U01-20 (decision 51) ----------------------------------------------------------------------------------

    [Fact]
    public async Task While_domain_automation_is_off_a_new_domain_that_answers_stays_waiting()
    {
        var azure = new SwitchedOffAzure();
        var probes = AnswerWith("<html><body>The adviser's previous website, still at its old host.</body></html>", "www.new25.example.test");
        var service = new DomainCheckService(new NoHttp(), azure, NullLogger<DomainCheckService>.Instance);
        var domain = NewDomain("new25.example.test");

        Assert.False(await service.CheckAsync(domain));

        Assert.Equal(new[] { "www.new25.example.test" }, probes);   // the page did answer
        Assert.Equal(AgentDomainStatus.DnsReady, domain.DnsStatus);
        Assert.Equal(AgentDomainStatus.BindingPending, domain.AzureBindingStatus);
        Assert.Equal(AgentDomainStatus.BindingPending, domain.SslStatus);
        Assert.Equal(DomainCheckService.WaitingForAutomation, domain.LastError);
        Assert.Null(domain.BoundAt);
    }

    [Fact]
    public async Task With_no_automation_in_this_app_a_binding_already_made_is_never_taken_back()
    {
        // SuperAdmin's app has no automation settings: its Recheck runs this while the portal's automation is on.
        // The portal bound the name minutes ago; its certificate is on its way.
        var azure = new SwitchedOffAzure();
        AnswerWith("<html><body>a page</body></html>", "www.half25.example.test");
        var service = new DomainCheckService(new NoHttp(), azure, NullLogger<DomainCheckService>.Instance);
        var half = NewDomain("half25.example.test");
        half.DnsStatus = half.AzureBindingStatus = AgentDomainStatus.Bound;
        half.SslStatus = AgentDomainStatus.BindingPending;
        var boundAt = half.BoundAt = DateTime.UtcNow.AddMinutes(-3);

        Assert.False(await service.CheckAsync(half));

        Assert.Equal(AgentDomainStatus.Bound, half.AzureBindingStatus);       // not lowered
        Assert.Equal(AgentDomainStatus.Bound, half.DnsStatus);
        Assert.Equal(AgentDomainStatus.BindingPending, half.SslStatus);       // and not raised by a page that answered
        Assert.Equal(boundAt, half.BoundAt);
        Assert.Equal(DomainCheckService.WaitingForAutomation, half.LastError);
        Assert.Empty(azure.Calls);
    }

    [Fact]
    public async Task A_check_that_waits_for_iPros_automation_is_not_counted_as_a_failed_try()
    {
        var azure = new SwitchedOffAzure();
        AnswerWith("<html><body>The adviser's previous website.</body></html>", "www.wait25.example.test");
        var service = new DomainCheckService(new NoHttp(), azure, NullLogger<DomainCheckService>.Instance);
        var domain = NewDomain("wait25.example.test");
        domain.RetryCount = 11;   // one more counted try would move it from every 5 minutes to every 30

        for (var run = 1; run <= 50; run++) Assert.False(await service.CheckAsync(domain));

        Assert.Equal(DomainCheckService.WaitingForAutomation, domain.LastError);
        Assert.Equal(11, domain.RetryCount);
        Assert.Null(domain.NextRetryAt);
        Assert.False(domain.AutoRetryExhausted);

        // A check that fails for the adviser's own reason is still counted (Azure's "not configured" page).
        AnswerWith("404 Web Site not found. Custom domain has not been configured inside Azure.", "www.wait25.example.test");
        Assert.False(await service.CheckAsync(domain));
        Assert.Equal(12, domain.RetryCount);
    }

    [Fact]
    public void The_adviser_reads_the_waiting_sentence_as_it_is_with_no_promise_of_minutes()
    {
        Assert.Equal("Waiting for iPro to finish connecting this domain.", DomainCheckService.WaitingForAutomation);
        // The message after Check now.
        Assert.Equal(DomainCheckService.WaitingForAutomation, DomainErrorTranslator.ToAgentMessage(DomainCheckService.WaitingForAutomation));

        // The set-up guide, step 4: a new domain whose records are seen, and one bound whose certificate is on its way.
        var settings = DomainSetupGuide.Settings.From("ipro-prod-web.azurewebsites.net", PublicAddress, "ASUID25");
        var half = NewDomain("guide25.example.test");
        half.DnsStatus = half.AzureBindingStatus = AgentDomainStatus.Bound;
        half.SslStatus = AgentDomainStatus.BindingPending;
        half.LastError = DomainCheckService.WaitingForAutomation;
        var padlock = DomainSetupGuide.Describe(half, null, settings, DateTime.UtcNow).Finish.Single(p => p.Key == "padlock");
        Assert.Equal(DomainCheckService.WaitingForAutomation, padlock.Detail);

        // Without the waiting sentence the guide says what it always said.
        half.LastError = string.Empty;
        padlock = DomainSetupGuide.Describe(half, null, settings, DateTime.UtcNow).Finish.Single(p => p.Key == "padlock");
        Assert.Equal("Ordered. It usually arrives within a few minutes, and it renews itself.", padlock.Detail);

        var source = File.ReadAllText(RepoFile(@"src\IPRO.Utility\DomainSetupGuide.cs"));
        Assert.Equal(2, source.Split("string.Equals(domain.LastError, DomainCheckService.WaitingForAutomation, StringComparison.Ordinal) ? DomainCheckService.WaitingForAutomation").Length - 1);
    }

    private static string RepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return Path.Combine(dir!, relative);
    }

    [Fact]
    public async Task While_domain_automation_is_off_a_domain_already_connected_is_not_touched()
    {
        var azure = new SwitchedOffAzure();
        AnswerWith("<html><body>The adviser's iPro website.</body></html>", "www.live25.example.test");
        var service = new DomainCheckService(new NoHttp(), azure, NullLogger<DomainCheckService>.Instance);
        var domain = NewDomain("live25.example.test");
        domain.DnsStatus = domain.AzureBindingStatus = domain.SslStatus = AgentDomainStatus.Bound;
        var boundAt = domain.BoundAt = DateTime.UtcNow.AddDays(-40);

        Assert.True(await service.CheckAsync(domain));

        Assert.Equal((AgentDomainStatus.Bound, AgentDomainStatus.Bound, AgentDomainStatus.Bound), (domain.DnsStatus, domain.AzureBindingStatus, domain.SslStatus));
        Assert.Equal(string.Empty, domain.LastError);
        Assert.Equal(boundAt, domain.BoundAt);
        Assert.Empty(azure.Calls);   // connected: Azure is not asked, as before
    }

    [Fact]
    public async Task While_domain_automation_is_off_Azures_own_not_configured_page_still_reads_as_before()
    {
        var azure = new SwitchedOffAzure();
        AnswerWith("<h1>404 Web Site not found.</h1> Custom domain has not been configured inside Azure.", "www.unbound25.example.test");
        var service = new DomainCheckService(new NoHttp(), azure, NullLogger<DomainCheckService>.Instance);
        var domain = NewDomain("unbound25.example.test");

        Assert.False(await service.CheckAsync(domain));
        Assert.Equal(AgentDomainStatus.BindingPending, domain.AzureBindingStatus);
        Assert.Equal("DNS is ready. Azure custom-domain binding is still needed.", domain.LastError);
    }

    // ---- U01-23 (TODO 737 (8)) ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_certificate_uploaded_earlier_and_never_bound_is_bound_before_another_is_ordered()
    {
        var cloud = Use(new CertificateCloud { BoundThumbprint = "OWN1" });
        cloud.Hold(Own1, "OWN1", 20, Wildcard);
        cloud.Hold(Own2, "OWN2", 80, Wildcard);
        cloud.Hold(Bought, "BOUGHT", 49, Wildcard);   // the bought one, kept unbound as the fallback

        var outcome = await Service(cloud, "On").RunAsync(CancellationToken.None);

        Assert.True(outcome.Switched);
        Assert.Equal("OWN2", cloud.BoundThumbprint);
        Assert.Contains(Own2, outcome.Summary);
        Assert.Contains("no new certificate was ordered", outcome.Summary);
        Assert.Equal(new[] { "OWN2" }, cloud.Puts);
        Assert.Equal(0, cloud.ZoneReads);      // nothing was ordered
        Assert.Empty(cloud.Deleted);           // the bought certificate and the one replaced both stay
        // The binding's other properties are kept, as in an ordinary renewal.
        using var put = JsonDocument.Parse(cloud.LastPut!);
        Assert.Equal("Verified", put.RootElement.GetProperty("properties").GetProperty("hostNameType").GetString());
        Assert.Equal("SniEnabled", put.RootElement.GetProperty("properties").GetProperty("sslState").GetString());
    }

    [Fact]
    public async Task A_held_certificate_that_is_not_for_exactly_the_wildcard_name_is_never_bound()
    {
        var notCandidates = new (string Why, Action<CertificateCloud> Hold)[]
        {
            ("a name that only starts the same", c => c.Hold(Own2, "OWN2", 80, "*.247advisers.com.example.org")),
            ("another root", c => c.Hold(Own2, "OWN2", 80, "*.other25.example.test")),
            ("the wildcard and a second name", c => c.Hold(Own2, "OWN2", 80, Wildcard, "www.other25.example.test")),
            ("the bare root, not the wildcard", c => c.Hold(Own2, "OWN2", 80, "247advisers.com")),
            ("no host names Azure can show", c => c.Hold(Own2, "OWN2", 80)),
            ("the test upload", c => c.Hold(FreeAddressCertificateService.TestCertificateName, "OWN2", 80, Wildcard)),
            ("from Let's Encrypt's test service", c => c.Hold(Own2, "OWN2", 80, new[] { Wildcard }, issuer: "(STAGING) Counterfeit Cashew R10")),
            ("good for 30 days or fewer", c => c.Hold(Own2, "OWN2", 29, Wildcard)),
            ("not uploaded by this job", c => c.Hold("some-other-upload-20270122", "OWN2", 80, Wildcard)),
        };

        foreach (var (why, hold) in notCandidates)
        {
            var cloud = Use(new CertificateCloud { BoundThumbprint = "OWN1" });
            cloud.Hold(Own1, "OWN1", 20, Wildcard);
            hold(cloud);

            // The run goes on to order, as it always has (here the fake zone is missing, which ends it).
            var ordering = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(cloud, "On").RunAsync(CancellationToken.None));
            Assert.True(ordering.Message.Contains("acme-dns.247advisers.com does not exist", StringComparison.Ordinal), why + ": " + ordering.Message);
            Assert.True(cloud.Puts.Count == 0, why);
            Assert.Equal("OWN1", cloud.BoundThumbprint);
            Assert.Empty(cloud.Deleted);
        }

        // The rule itself: the whole name, never how it starts; with no list, the subject must be the name.
        static FreeAddressCertificateService.HeldCertificate Held(string[]? names, string? subject = null) =>
            new(Own2, "OWN2", DateTime.UtcNow.AddDays(80), names, subject);
        Assert.True(FreeAddressCertificateService.IsForExactly(Held(new[] { "*.247ADVISERS.com" }), Wildcard));
        Assert.True(FreeAddressCertificateService.IsForExactly(Held(null, "CN=*.247advisers.com"), Wildcard));
        Assert.True(FreeAddressCertificateService.IsForExactly(Held(Array.Empty<string>(), "*.247advisers.com"), Wildcard));
        Assert.False(FreeAddressCertificateService.IsForExactly(Held(new[] { "*.247advisers.com.example.org" }), Wildcard));
        Assert.False(FreeAddressCertificateService.IsForExactly(Held(new[] { "*.247advisers.co" }), Wildcard));
        Assert.False(FreeAddressCertificateService.IsForExactly(Held(null, "CN=*.247advisers.com.example.org"), Wildcard));
        Assert.False(FreeAddressCertificateService.IsForExactly(Held(new[] { "*.other25.example.test" }, "*.247advisers.com"), Wildcard));
        Assert.False(FreeAddressCertificateService.IsForExactly(Held(null), Wildcard));
    }

    [Fact]
    public async Task When_Azure_will_not_bind_the_held_certificate_the_run_goes_on_to_order_a_new_one()
    {
        // Azure refuses the binding outright.
        var refusing = Use(new CertificateCloud { BoundThumbprint = "OWN1", RefusePut = true });
        refusing.Hold(Own1, "OWN1", 20, Wildcard);
        refusing.Hold(Own2, "OWN2", 80, Wildcard);

        var ordering = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(refusing, "On").RunAsync(CancellationToken.None));

        Assert.Contains("acme-dns.247advisers.com does not exist", ordering.Message);   // it reached the order
        Assert.Equal(new[] { "OWN2" }, refusing.Puts);                                    // after one try, not a loop
        Assert.Equal(1, refusing.ZoneReads);
        Assert.Equal("OWN1", refusing.BoundThumbprint);
        Assert.Empty(refusing.Deleted);

        // Azure takes the request and the host name still shows the old certificate: the same.
        var ignoring = Use(new CertificateCloud { BoundThumbprint = "OWN1", PutChangesNothing = true });
        ignoring.Hold(Own1, "OWN1", 20, Wildcard);
        ignoring.Hold(Own2, "OWN2", 80, Wildcard);

        ordering = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(ignoring, "On").RunAsync(CancellationToken.None));

        Assert.Contains("acme-dns.247advisers.com does not exist", ordering.Message);
        Assert.Equal(1, ignoring.ZoneReads);
        Assert.Equal("OWN1", ignoring.BoundThumbprint);
    }

    [Fact]
    public async Task A_certificate_a_person_bound_by_hand_is_not_replaced_by_a_held_one()
    {
        // The owner bound the bought certificate back by hand; the job's own upload is held, good for 80 days.
        var cloud = Use(new CertificateCloud { BoundThumbprint = "BOUGHT" });
        cloud.Hold(Bought, "BOUGHT", 49, Wildcard);
        cloud.Hold(Own2, "OWN2", 80, Wildcard);

        // As before this change: with the switch On the run orders a new certificate (the fake zone is missing).
        var ordering = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(cloud, "On").RunAsync(CancellationToken.None));

        Assert.Contains("acme-dns.247advisers.com does not exist", ordering.Message);
        Assert.Empty(cloud.Puts);
        Assert.Equal("BOUGHT", cloud.BoundThumbprint);
        Assert.Empty(cloud.Deleted);

        // A binding whose certificate is not in the resource group at all: the same.
        var unknown = Use(new CertificateCloud { BoundThumbprint = "ELSEWHERE" });
        unknown.Hold(Own2, "OWN2", 80, Wildcard);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(unknown, "On").RunAsync(CancellationToken.None));
        Assert.Empty(unknown.Puts);
    }

    [Fact]
    public async Task Test_mode_and_a_fresh_certificate_of_its_own_bind_nothing_that_is_held()
    {
        // Test mode switches nothing, a held certificate included.
        var test = Use(new CertificateCloud { BoundThumbprint = "OWN1" });
        test.Hold(Own1, "OWN1", 20, Wildcard);
        test.Hold(Own2, "OWN2", 80, Wildcard);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(test, "Test").RunAsync(CancellationToken.None));
        Assert.Empty(test.Puts);
        Assert.Equal("OWN1", test.BoundThumbprint);

        // Production today: its own certificate is bound and fresh. Nothing is asked beyond the two reads.
        var fresh = Use(new CertificateCloud { BoundThumbprint = "OWN1" });
        fresh.Hold(Own1, "OWN1", 76, Wildcard);
        fresh.Hold(Own2, "OWN2", 80, Wildcard);
        fresh.Hold(Bought, "BOUGHT", 49, Wildcard);
        var outcome = await Service(fresh, "On").RunAsync(CancellationToken.None);
        Assert.True(outcome.Routine);
        Assert.False(outcome.Switched);
        Assert.Empty(fresh.Puts);
        Assert.Equal(0, fresh.ZoneReads);
        Assert.Empty(fresh.Deleted);
    }

    // ---- harness -----------------------------------------------------------------------------------------------

    // The www name resolves to a public address; what answers there is `page`. Returns the hosts that were probed.
    private static List<string> AnswerWith(string page, string host)
    {
        var probed = new List<string>();
        DomainCheckService.ResolveHook = (name, _) =>
            Task.FromResult(string.Equals(name, host, StringComparison.OrdinalIgnoreCase) ? new[] { IPAddress.Parse(PublicAddress) } : Array.Empty<IPAddress>());
        DomainCheckService.ProbeHook = (name, _) =>
        {
            probed.Add(name);
            return Task.FromResult(page);
        };
        return probed;
    }

    // An adviser's domain whose ownership was proven (592); these tests are about what comes after.
    private static AgentDomain NewDomain(string root) => new()
    {
        DomainName = "www." + root,
        WwwDomain = "www." + root,
        RootDomain = root,
        DnsTarget = "ipro-prod-web.azurewebsites.net",
        OwnershipVerifiedAt = DateTime.UtcNow,
    };

    private CertificateCloud Use(CertificateCloud cloud)
    {
        FreeAddressCertificateService.ServedThumbprint = (_, _) => Task.FromResult(cloud.BoundThumbprint);
        return cloud;
    }

    private static FreeAddressCertificateService Service(CertificateCloud cloud, string mode) =>
        new(cloud, Options.Create(new AzureDomainAutomationOptions
        {
            Enabled = true,
            TenantId = "tenant",
            ClientId = "client",
            ClientSecret = "secret",
            SubscriptionId = "sub",
            ResourceGroup = "ipro-production",
            WebAppName = "ipro-prod-web",
            AppServicePlanResourceId = "/subscriptions/sub/resourceGroups/ipro-production/providers/Microsoft.Web/serverfarms/plan",
            Location = "Canada East"
        }),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FreeAddressCertificate:Mode"] = mode }).Build(),
        NullLogger<FreeAddressCertificateService>.Instance);

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("these tests answer DNS and the probe themselves");
    }

    // Domain automation switched off: nothing is configured, and asking it to bind is skipped.
    private sealed class SwitchedOffAzure : IAzureDomainAutomationService
    {
        public bool IsConfigured => false;
        public List<string> Calls { get; } = new();

        public Task<AzureDomainAutomationResult> EnsureDomainAsync(string hostName, CancellationToken cancellationToken = default)
        {
            Calls.Add(hostName);
            return Task.FromResult(AzureDomainAutomationResult.Skipped("Azure domain automation is disabled."));
        }

        public Task<AzureDomainAutomationResult> EnsureRootDomainAsync(string hostName, CancellationToken cancellationToken = default) =>
            Task.FromResult(AzureDomainAutomationResult.Skipped("Azure domain automation is disabled."));

        public Task<AzureDomainAutomationResult> RemoveDomainAsync(string hostName, CancellationToken cancellationToken = default) =>
            Task.FromResult(AzureDomainAutomationResult.Skipped("Azure domain automation is disabled."));
    }

    // Azure as the certificate job sees it: the sign-in, the certificate list (with what each certificate is for), the
    // wildcard host name's binding, and a DNS zone that is missing, so a run that goes on to ORDER ends there with
    // "does not exist" and never reaches a certificate authority.
    private sealed class CertificateCloud : HttpMessageHandler, IHttpClientFactory
    {
        private const string Certificates = "/subscriptions/sub/resourceGroups/ipro-production/providers/Microsoft.Web/certificates";
        private const string Binding = "/subscriptions/sub/resourceGroups/ipro-production/providers/Microsoft.Web/sites/ipro-prod-web/hostNameBindings/*.247advisers.com";
        private const string Zone = "/subscriptions/sub/resourceGroups/ipro-production/providers/Microsoft.Network/dnsZones/acme-dns.247advisers.com";

        private readonly List<(string Name, string Thumbprint, DateTime Expires, string[]? HostNames, string? Issuer)> _held = new();

        public string? BoundThumbprint { get; set; }
        public bool RefusePut { get; init; }
        public bool PutChangesNothing { get; init; }
        public List<string> Puts { get; } = new();
        public string? LastPut { get; private set; }
        public List<string> Deleted { get; } = new();
        public int ZoneReads { get; private set; }

        public void Hold(string name, string thumbprint, int days, params string[] hostNames) =>
            Hold(name, thumbprint, days, hostNames.Length == 0 ? null : hostNames, issuer: "R11");

        public void Hold(string name, string thumbprint, int days, string[]? hostNames, string issuer) =>
            _held.Add((name, thumbprint, DateTime.UtcNow.AddDays(days), hostNames, issuer));

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            if (uri.Host == "login.microsoftonline.com") return Json("{\"access_token\":\"token\",\"expires_in\":3600}");
            if (uri.Host != "management.azure.com") throw new InvalidOperationException("batch 25: unexpected request to " + uri);

            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (path == Certificates && request.Method == HttpMethod.Get)
            {
                return Json(JsonSerializer.Serialize(new
                {
                    value = _held.Select(c => new
                    {
                        name = c.Name,
                        properties = new
                        {
                            thumbprint = c.Thumbprint,
                            expirationDate = c.Expires.ToString("yyyy-MM-ddTHH:mm:ss+00:00"),
                            hostNames = c.HostNames,
                            issuer = c.Issuer
                        }
                    })
                }));
            }

            if (path.StartsWith(Certificates + "/", StringComparison.Ordinal) && request.Method == HttpMethod.Delete)
            {
                Deleted.Add(path[(Certificates.Length + 1)..]);
                return Json("{}");
            }

            if (path == Binding && request.Method == HttpMethod.Get)
            {
                return Json(JsonSerializer.Serialize(new
                {
                    name = "ipro-prod-web/*.247advisers.com",
                    properties = new { siteName = "ipro-prod-web", hostNameType = "Verified", sslState = "SniEnabled", thumbprint = BoundThumbprint }
                }));
            }

            if (path == Binding && request.Method == HttpMethod.Put)
            {
                using var json = JsonDocument.Parse(body);
                Puts.Add(json.RootElement.GetProperty("properties").GetProperty("thumbprint").GetString() ?? string.Empty);
                LastPut = body;
                if (RefusePut) return Json("{\"error\":{\"code\":\"Conflict\",\"message\":\"The certificate cannot be bound to the host name.\"}}", HttpStatusCode.Conflict);
                if (!PutChangesNothing) BoundThumbprint = Puts[^1];
                return Json(body);
            }

            if (path == Zone && request.Method == HttpMethod.Get)
            {
                ZoneReads++;
                return Json("{\"error\":{\"code\":\"ResourceNotFound\",\"message\":\"not found\"}}", HttpStatusCode.NotFound);
            }

            throw new InvalidOperationException("batch 25: unexpected Azure call " + request.Method + " " + path);
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
