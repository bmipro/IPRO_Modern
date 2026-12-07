using System.Xml;
using System.Xml.Linq;
using Azure.Core.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.KeyManagement.Internal;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace IPRO.Web.Infrastructure;

// 681 (audit 2026-11-24 F-5; the owner, 2026-11-25: "yes go ahead with Key Vault"). The keys that seal the portal's
// sign-in cookies and lock two-step secrets and Google tokens (Data Protection) were plain XML in two places: Azure's
// folder on the app's own storage and, since 635, a copy in iPro's storage account beside the database dumps. Whoever
// held that one storage key could read every two-step secret and Google token in a dump, and put a key of their own in
// the copy that the app took in and then accepted cookies made with it.
//
// Now, when the app setting Azure__DataProtectionKeyId names a key in Azure Key Vault, every key is locked with it: a
// new key as it is made (ProtectKeysWithAzureKeyVault), the keys made before by KeyRingLockService soon after start-up
// (each one read back by Data Protection itself, through the vault, before the plain file is replaced, in the folder
// and in the copy, whose earlier plain versions are deleted). The app reaches the vault with its own Azure identity: there is no password to leak.
// MirroredKeyRepository takes keys from the copy only into an empty folder (the disaster 635 is for), never beside keys.
//
// Without the setting nothing is locked and nothing changes, but keys already locked still open: the vault's reader is
// registered either way, so removing the setting later stops locking new keys without locking anyone out.
public static class KeyRingVault
{
    public const string Setting = "Azure:DataProtectionKeyId";

    // https://<vault>.vault.azure.net/keys/<name>, or with /<version>; anything else is no key address.
    public static Uri? KeyUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.Host.EndsWith(".vault.azure.net", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length is < 2 or > 3 || !string.Equals(parts[0], "keys", StringComparison.OrdinalIgnoreCase) || parts.Any(string.IsNullOrWhiteSpace)) return null;
        return uri;
    }

    // 683 (audit 2026-11-26, W10-13): a setting that is there but is not a key address (a typing mistake in the
    // portal) printed one line and the app started with its keys unlocked, for as long as nobody read that line. Now
    // the app does not start, as with an unsafe staging setting (StagingGuard): the mistake shows at once. No setting
    // at all still means "not locked", on purpose.
    public static Uri? KeyUriOrThrow(string? value)
    {
        var uri = KeyUri(value);
        if (uri == null && !string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException(
                "Azure__DataProtectionKeyId is set but is not a Key Vault key address (https://<vault>.vault.azure.net/keys/<name>). " +
                "The app does not start with a key ring it was told to lock and cannot: correct the setting, or remove it to run without the lock.");
        return uri;
    }

    // 683 (W10-13): on App Service the whole key-ring block is skipped when the site name or the storage setting is
    // missing, and nothing said so: no second copy, and no lock even with the vault setting there. One plain line for
    // the container log (production keeps warnings only), null when there is nothing to say.
    public static string? SkippedWarning(bool onAppService, string? siteName, string? storageSetting, string? vaultSetting)
    {
        if (!onAppService || (!string.IsNullOrWhiteSpace(siteName) && !string.IsNullOrWhiteSpace(storageSetting))) return null;
        var missing = string.IsNullOrWhiteSpace(storageSetting) ? "Azure__StorageConnectionString" : "WEBSITE_SITE_NAME";
        return $"[KeyRing] WARNING: {missing} is not set, so the key ring has no second copy in storage"
            + (string.IsNullOrWhiteSpace(vaultSetting) ? "." : " and is NOT locked with Key Vault, although Azure__DataProtectionKeyId is set.");
    }

    public static void Use(IDataProtectionBuilder dataProtection, Uri? keyUri, IKeyEncryptionKeyResolver vault)
    {
        if (keyUri == null)
        {
            dataProtection.Services.TryAddSingleton<IKeyEncryptionKeyResolver>(vault);
            return;
        }
        dataProtection.ProtectKeysWithAzureKeyVault(keyUri, vault);
        // Decision 53 (2026-12-07): registered before the lock step, so a refused ring stops the start first.
        dataProtection.Services.AddHostedService<KeyRingRefusalService>();
        dataProtection.Services.AddHostedService<KeyRingLockService>();
    }
}

// Decision 53 (2026-12-07; audit 2026-11-26, KEY-6). With Key Vault set, the portal's key folder lost and an unlocked
// key in the storage copy, MirroredKeyRepository takes nothing and refuses the read. Data Protection only logs a ring
// it cannot read at start-up, and the portal would come up answering an error on every sign-in and form; the owner
// chose a portal that does not start, with the reason in the log. This step reads the ring once as the host starts
// (only when nothing has read it yet) and stops the start on that one refusal. Anything else (storage out of reach,
// a vault that does not answer) is left exactly as it was: logged elsewhere, tried again, never fatal here.
public sealed class KeyRingRefusalService : IHostedService
{
    private readonly IOptions<KeyManagementOptions> _options;

    public KeyRingRefusalService(IOptions<KeyManagementOptions> options) => _options = options;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.Value.XmlRepository is not MirroredKeyRepository ring) return Task.CompletedTask;
        // Under the ring's own lock (review, batch 25): a read still under way on another thread is waited for.
        if (ring.RefusalAfterRead() is { } refused)
        {
            Console.Error.WriteLine("[KeyRing] REFUSED, the portal does not start: " + refused.Message);
            throw refused;
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

// The steps Data Protection takes when it locks a new key (the element marked requiresEncryption is replaced by an
// encryptedSecret holding what the encryptor made of it), applied to a key made before the vault was set. Whether the
// result is right is never judged here: Data Protection's own reader opens it (ReadsBackTheSame) before it is kept.
public static class KeyRingLocking
{
    private const string DataProtectionXmlns = "http://schemas.asp.net/2015/03/dataProtection";
    private static readonly XName RequiresEncryption = XName.Get("requiresEncryption", DataProtectionXmlns);
    private static readonly XName EncryptedSecret = XName.Get("encryptedSecret", DataProtectionXmlns);
    private static readonly XName DecryptorType = "decryptorType";

    public static bool HoldsPlainSecret(XElement element) => element.DescendantsAndSelf().Any(MarkedSecret);

    public static bool HoldsLockedSecret(XElement element) => element.DescendantsAndSelf(EncryptedSecret).Any();

    // The decryptor Azure's Key Vault encryptor names on what it locks (the type's full name; the attribute holds the
    // assembly-qualified name, which begins with it). ProtectKeysWithAzureKeyVault and Lock below both write it.
    public const string VaultDecryptorType = "Azure.Extensions.AspNetCore.DataProtection.Keys.AzureKeyVaultXmlDecryptor";

    // Decision 53 (2026-12-07): a key element that is NOT locked with Key Vault. Locked means all of: no secret marked
    // plain, no master key written in plain XML (a key written by hand need not carry the mark), at least one locked
    // secret, and every locked secret names the Key Vault decryptor. "Any encryptedSecret" was not enough: Data
    // Protection opens whatever decryptor the element names, and one of its own (NullXmlDecryptor) needs no key at
    // all, so a planted key could be dressed as locked.
    public static bool IsUnlockedKey(XElement key)
    {
        if (HoldsPlainSecret(key)) return true;
        if (key.Descendants().Any(e => e.Name.LocalName == "masterKey")) return true;
        var locked = key.DescendantsAndSelf(EncryptedSecret).ToList();
        return locked.Count == 0 || locked.Any(secret => !NamesVaultDecryptor(secret));
    }

    private static bool NamesVaultDecryptor(XElement encryptedSecret)
    {
        var named = ((string?)encryptedSecret.Attribute(DecryptorType) ?? string.Empty).Split(',')[0].Trim();
        return string.Equals(named, VaultDecryptorType, StringComparison.Ordinal);
    }

    public static XElement Lock(XElement element, IXmlEncryptor encryptor)
    {
        var locked = new XElement(element);
        while (locked.DescendantsAndSelf().FirstOrDefault(MarkedSecret) is { } secret)
        {
            if (secret == locked) throw new InvalidOperationException("681: a whole key element marked secret is not a shape Data Protection makes");
            var info = encryptor.Encrypt(new XElement(secret));
            secret.ReplaceWith(new XElement(EncryptedSecret,
                new XAttribute(DecryptorType, info.DecryptorType.AssemblyQualifiedName!),
                info.EncryptedElement));
        }
        return locked;
    }

    public static bool SameXml(XElement a, XElement b) =>
        XNode.DeepEquals(XElement.Parse(a.ToString(SaveOptions.DisableFormatting)), XElement.Parse(b.ToString(SaveOptions.DisableFormatting)));

    // What Data Protection itself reads a key element as (opening what is locked, through the vault), written out
    // again in plain XML: the same for a plain key and that key locked, or the locked one is not kept.
    public static XElement ReadByDataProtection(IKeyManager keys, XElement keyElement) =>
        ((IInternalXmlKeyManager)keys).DeserializeDescriptorFromKeyElement(keyElement).ExportToXml().SerializedDescriptorElement;

    private static bool MarkedSecret(XElement e) =>
        e.Attribute(RequiresEncryption) is { } a && XmlConvert.ToBoolean(a.Value);
}

public sealed record KeyLockReport(int LockedNow, int AlreadyLocked, int CopiesReplaced, int OldVersionsDeleted, int SharedFolderLocked = 0)
{
    public string Line() =>
        $"[KeyRing] locked with Key Vault: {LockedNow} key(s) locked now, {AlreadyLocked} already locked; " +
        $"{CopiesReplaced} plain cop(ies) in storage replaced, {OldVersionsDeleted} earlier version(s) deleted; " +
        $"{SharedFolderLocked} left in the shared folder locked.";
}

// Locks the keys made before the vault was set, soon after start-up, and says so on one plain line in the container
// log (production keeps warnings only). The vault may not answer yet (a new role takes minutes to apply): it tries
// again every few minutes for an hour, then on the next start. Until then the keys stay as they were and work.
public sealed class KeyRingLockService : BackgroundService
{
    public static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(5);
    public const int Tries = 12;

    private readonly IOptions<KeyManagementOptions> _options;
    private readonly IServiceProvider _services;
    private readonly ILogger<KeyRingLockService> _logger;

    public KeyRingLockService(IOptions<KeyManagementOptions> options, IServiceProvider services, ILogger<KeyRingLockService> logger)
    {
        _options = options;
        _services = services;
        _logger = logger;
    }

    public KeyLockReport? LockNow()
    {
        var options = _options.Value;
        if (options.XmlRepository is not MirroredKeyRepository ring || options.XmlEncryptor is not { } encryptor) return null;
        var keys = _services.GetRequiredService<IKeyManager>();
        return ring.LockPlainKeys(encryptor, key => KeyRingLocking.ReadByDataProtection(keys, key));
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        RunAsync(attempt => attempt == 1 ? TimeSpan.FromSeconds(20) : RetryEvery, stoppingToken);

    public static readonly string GaveUpLine =
        $"[KeyRing] NOT locked with Key Vault: the lock step gave up after {Tries} tries. The keys stay as they were and keep working; " +
        "it is tried again at the next start. The warnings above this line say why.";

    // The tries, with the wait before each one given by the caller (a test waits no time). Returns the line written to
    // the container log, or null when the app is stopping.
    // 683 (audit 2026-11-26, KEY-8): two silent ends. A vault call that timed out is a cancelled call too, and was taken
    // for the app stopping: the step ended on its first try with nothing said. And after the last try it ended with
    // warnings only, no line saying the keys are still not locked.
    public async Task<string?> RunAsync(Func<int, TimeSpan> waitBefore, CancellationToken stoppingToken)
    {
        for (var attempt = 1; attempt <= Tries; attempt++)
        {
            try
            {
                await Task.Delay(waitBefore(attempt), stoppingToken);
                var report = LockNow();
                var line = report?.Line() ?? "[KeyRing] nothing to lock: this app has no key ring of its own to lock with Key Vault.";
                Console.WriteLine(line);
                return line;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "681: the key ring could not be locked with Key Vault (try {Attempt} of {Tries}); the keys stay as they were and keep working", attempt, Tries);
            }
        }
        Console.WriteLine(GaveUpLine);
        return GaveUpLine;
    }
}
