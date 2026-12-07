using System.Text.RegularExpressions;
using System.Xml.Linq;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;

namespace IPRO.Web.Infrastructure;

// 635 (593's deferred item; built 2026-11-08 on the owner's word). The keys that protect two-step sign-in
// secrets and the Google Calendar tokens (ASP.NET Core Data Protection) have only ever been in one place:
// the folder Azure App Service gives every app for them, %HOME%/ASP.NET/DataProtection-Keys on the app's
// own storage (two files on ipro-prod-web on 2026-11-08, the newest made 2026-09-25). Lose that folder --
// the app deleted and made again, moved, its storage replaced -- and every adviser has to set up two-step
// and connect Google again, because nothing stored can be read.
//
// The folder stays where it is and stays the ring the app reads first: what it reads and writes there is
// unchanged. A second copy of every key goes to a private container in iPro's own storage account
// (data-protection-keys/<app name>/, the account keeps deleted files 30 days). Each time the ring is read
// (at start-up, then about once a day) a key in the folder the copy lacks is copied (the keys made before
// 635 included), and a key in the copy the folder lacks is put back into the folder and used. If storage
// cannot be reached the app goes on with the folder alone, as it always has, and logs a warning.
// Only on Azure App Service (KeyRingCopy.AzureKeyFolder), and only where a storage account is configured:
// nowhere else does anything change.
//
// 681 (audit 2026-11-24 F-5): a key in the copy the folder lacks is put back only when the folder holds no key at all
// (the lost folder this is for); beside keys it is a key nobody made here, so it is logged and never used. With Key
// Vault set (KeyRingVault), LockPlainKeys locks the keys made before it, in the folder and in the copy.
//
// 681, the app's own folder (2026-11-26). Azure's file tool for the app (Kudu, the scm site) is an ASP.NET Core app too
// and keeps its own key ring in Data Protection's default folder on the same storage, the one the portal used. Once the
// portal's keys there were locked (Kudu cannot reach the vault) Kudu made a plain key of its own beside them, which the
// portal took in as its newest key (staging, 2026-11-26 14:29 UTC). The portal's ring now lives in a folder nothing else
// uses (AzureKeyFolder); the first time, it takes the keys from the old shared folder (SharedKeyFolder) and leaves a note
// there; its own keys left there are locked like the rest.
//
// 683 (the whole-code audit of 2026-11-26, KEY-1, KEY-4, KEY-5, KEY-7). The storage copy is read before anything is
// decided. A folder with no key is filled from the copy and from nothing else; with the copy out of reach the read
// fails and is tried again (no new key is made: it would shut out the real ones); the shared folder is looked at only
// when the copy can be read and holds no key, so neither a rebuilt app nor a deleted note brings Kudu's key in. Every
// lock pass deletes the earlier versions of every copy, and a file in the shared folder that cannot be read is skipped.
public interface IKeyCopyStore
{
    IReadOnlyList<(string Name, XElement Element)> ReadAll();

    // Never replaces a copy already there.
    void Write(string name, XElement element);

    // 681: the one write that replaces a copy (a plain key by the same key locked); earlier versions the storage
    // account keeps are deleted. Returns how many were.
    int Replace(string name, XElement element);

    // 683 (KEY-4): the earlier versions of one copy deleted, on their own. Replace uploads and then deletes; if that was
    // cut short, the copy was already locked at the next pass and nobody came back for the plain versions before it.
    // Asked for every key on every pass: with nothing to delete it only lists. Returns how many were deleted.
    int DeleteEarlierVersions(string name);
}

public static class KeyRingCopy
{
    public const string Container = "data-protection-keys";

    // 683 (audit 2026-11-26, KEY-3): the copy is read inside start-up (and again, under the ring's lock, about
    // once a day) with the storage library's own patience: 100 seconds a call and three more tries, so a
    // storage account that does not answer could hold the app's start for minutes. The copy's files are a
    // few kilobytes: 10 seconds a call and two more tries is ample, and when they run out the ring goes on
    // with the folder alone, as it always has (SettleRing).
    public static readonly TimeSpan CopyCallTimeout = TimeSpan.FromSeconds(10);
    public const int CopyCallRetries = 2;

    public static BlobContainerClient CopyContainer(string storageConnectionString)
    {
        var options = new BlobClientOptions();
        options.Retry.NetworkTimeout = CopyCallTimeout;
        options.Retry.MaxRetries = CopyCallRetries;
        options.Retry.MaxDelay = TimeSpan.FromSeconds(2);
        return new BlobContainerClient(storageConnectionString, Container, options);
    }

    // The portal's own folder on Azure App Service, beside the one Data Protection uses by default: only when
    // WEBSITE_INSTANCE_ID and HOME are both set. Null anywhere else, and then nothing here is used.
    public static DirectoryInfo? AzureKeyFolder(Func<string, string?> environment) => HomeFolder(environment, "iPro-DataProtection-Keys");

    // The folder Data Protection itself uses on Azure App Service (DefaultKeyStorageDirectories), which Kudu uses too: the
    // portal's ring was there until 681's own folder, and is taken from it once.
    public static DirectoryInfo? SharedKeyFolder(Func<string, string?> environment) => HomeFolder(environment, "DataProtection-Keys");

    private static DirectoryInfo? HomeFolder(Func<string, string?> environment, string name)
    {
        if (string.IsNullOrEmpty(environment("WEBSITE_INSTANCE_ID"))) return null;
        var home = environment("HOME");
        return string.IsNullOrEmpty(home) ? null : new DirectoryInfo(Path.Combine(home, "ASP.NET", name));
    }

    // A key's file name is its friendly name (key-<guid>, revocation-<time>); nothing else is ever written
    // from a copy into the folder.
    private static readonly Regex SafeName = new("^[A-Za-z0-9][A-Za-z0-9-]{0,99}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static bool IsSafeName(string name) => SafeName.IsMatch(name);
}

public sealed class BlobKeyCopyStore : IKeyCopyStore
{
    private readonly BlobContainerClient _container;
    private readonly string _prefix;

    public BlobKeyCopyStore(BlobContainerClient container, string appName)
    {
        _container = container;
        _prefix = appName.Trim().Trim('/') + "/";
    }

    public IReadOnlyList<(string Name, XElement Element)> ReadAll()
    {
        _container.CreateIfNotExists(PublicAccessType.None);
        var found = new List<(string, XElement)>();
        foreach (var item in _container.GetBlobs(prefix: _prefix))
        {
            var name = item.Name[_prefix.Length..];
            if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
            using var stream = _container.GetBlobClient(item.Name).OpenRead();
            found.Add((name[..^4], XElement.Load(stream)));
        }
        return found;
    }

    public void Write(string name, XElement element)
    {
        _container.CreateIfNotExists(PublicAccessType.None);
        using var stream = new MemoryStream();
        element.Save(stream);
        stream.Position = 0;
        try
        {
            _container.GetBlobClient(_prefix + name + ".xml").Upload(stream, overwrite: false);
        }
        catch (RequestFailedException e) when (e.Status == 409)
        {
            // Already copied.
        }
    }

    // Production's account keeps every earlier version of a file (and deleted ones 30 days): the plain key would
    // stay readable as an earlier version, so each is deleted (then gone after the account's 30 days).
    public int Replace(string name, XElement element)
    {
        _container.CreateIfNotExists(PublicAccessType.None);
        var blobName = _prefix + name + ".xml";
        var blob = _container.GetBlobClient(blobName);
        using (var stream = new MemoryStream())
        {
            element.Save(stream);
            stream.Position = 0;
            blob.Upload(stream, overwrite: true);
        }
        return DeleteEarlierVersions(name);
    }

    public int DeleteEarlierVersions(string name)
    {
        var blobName = _prefix + name + ".xml";
        var blob = _container.GetBlobClient(blobName);
        var deleted = 0;
        foreach (var item in _container.GetBlobs(BlobTraits.None, BlobStates.Version, blobName))
        {
            if (item.Name != blobName || string.IsNullOrEmpty(item.VersionId) || item.IsLatestVersion == true) continue;
            if (blob.WithVersion(item.VersionId).DeleteIfExists().Value) deleted++;
        }
        return deleted;
    }
}

// Decision 53 (2026-12-07): the portal's key folder holds no key, Key Vault is set, and the copy in storage holds a key
// that is not locked. Nothing is taken from the copy and the portal does not start (KeyRingRefusalService).
public sealed class KeyRingRefusedException : InvalidOperationException
{
    public KeyRingRefusedException(IReadOnlyList<string> unlockedKeys)
        : base("Decision 53: the portal's key folder holds no key, Key Vault is set (Azure__DataProtectionKeyId), and the second copy of " +
               "the key ring in storage holds " + unlockedKeys.Count + " key(s) NOT locked with Key Vault (" + string.Join(", ", unlockedKeys) + "). " +
               "An unlocked key is never taken from storage while the vault is set, so nothing was put back and the portal does not start. " +
               "What to do is in the Key Vault runbook (KEY_VAULT_RUNBOOK.md, 'If something goes wrong').")
    {
        UnlockedKeys = unlockedKeys;
    }

    public IReadOnlyList<string> UnlockedKeys { get; }
}

public sealed class MirroredKeyRepository : IXmlRepository
{
    // Left in the shared folder once the portal's keys are taken from it (not *.xml: Data Protection never reads it).
    public const string MovedNote = "ipro-keys-moved-to-own-folder.txt";

    private readonly DirectoryInfo _folder;
    private readonly DirectoryInfo? _sharedFolder;
    private readonly FileSystemXmlRepository _folderRepository;
    private readonly IKeyCopyStore _copy;
    private readonly ILogger _log;
    private readonly object _gate = new();
    private readonly bool _vaultIsSet;

    public MirroredKeyRepository(DirectoryInfo folder, IKeyCopyStore copy, ILoggerFactory loggerFactory, DirectoryInfo? sharedFolder = null)
        : this(folder, copy, vaultIsSet: false, loggerFactory, sharedFolder)
    {
    }

    // Decision 53 (2026-12-07; audit 2026-11-26, KEY-6): vaultIsSet says that Azure__DataProtectionKeyId names a Key
    // Vault key. Then an empty folder is never filled from a copy that holds an unlocked key (SettleRing).
    public MirroredKeyRepository(DirectoryInfo folder, IKeyCopyStore copy, bool vaultIsSet, ILoggerFactory loggerFactory, DirectoryInfo? sharedFolder = null)
    {
        _vaultIsSet = vaultIsSet;
        _folder = folder;
        _sharedFolder = sharedFolder;
        _folderRepository = new FileSystemXmlRepository(folder, loggerFactory);
        _copy = copy;
        _log = loggerFactory.CreateLogger<MirroredKeyRepository>();
    }

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        lock (_gate) return ReadRing();
    }

    // Decision 53: the refusal of the last read, or null. KeyRingRefusalService stops the start on it.
    public KeyRingRefusedException? Refused { get; private set; }

    // True once a read of the ring has ENDED in this process (it was read, refused, or the read failed).
    public bool WasRead { get; private set; }

    // Decision 53: the refusal, asked for under the ring's lock. Reads the ring once if no read has ended yet (any
    // failure other than the refusal is not judged here), and waits for a read that is under way on another thread.
    public KeyRingRefusedException? RefusalAfterRead()
    {
        lock (_gate)
        {
            if (!WasRead)
            {
                try
                {
                    ReadRing();
                }
                catch (Exception)
                {
                    // The refusal is kept in Refused; storage out of reach and the like are tried again elsewhere.
                }
            }
            return Refused;
        }
    }

    private List<XElement> ReadRing()
    {
        try
        {
            return SettleRing(out _, out _).Select(f => f.Element).ToList();
        }
        finally
        {
            WasRead = true;   // at the END of the read: Refused is settled by now
        }
    }

    // The ring as the portal's own folder holds it, once it is where it belongs. `copied` is the storage copy as read, or
    // null when storage is out of reach (copyProblem says why).
    //
    // 683 (the audit of 2026-11-26, KEY-1 and KEY-5). The copy is read FIRST, and a folder with no key in it is filled:
    //   - from the copy, when the copy holds keys, and then from nothing else. Before, the shared folder was looked at
    //     first: on a rebuilt app it already holds a key Kudu made, that key was taken in, the folder then "held keys",
    //     and every real key in the copy was refused -- in the one disaster the copy exists for;
    //   - from nowhere, when the copy cannot be read: the read fails and is tried again, because making a new key now
    //     (which Data Protection does for an empty ring) would shut the real keys out for good once storage is back;
    //   - from the shared folder only when the copy can be read and is empty (an app that never had a copy).
    // The note left in the shared folder is for people; nothing depends on it any more, so deleting it changes nothing.
    private List<(string Name, XElement Element)> SettleRing(
        out IReadOnlyList<(string Name, XElement Element)>? copied, out Exception? copyProblem)
    {
        Refused = null;
        var inFolder = ReadFolder(_folder);
        copyProblem = null;
        try
        {
            copied = _copy.ReadAll();
        }
        catch (Exception e)
        {
            copied = null;
            copyProblem = e;
        }

        if (!inFolder.Any(IsKey))
        {
            if (copied == null)
            {
                throw new IOException(
                    "681: the portal's key folder holds no key and the second copy of the key ring cannot be read. No new key is made " +
                    "(the copy may hold the real ones); the read is tried again.", copyProblem);
            }

            // Decision 53 (2026-12-07; audit 2026-11-26, KEY-6): with Key Vault set, every key this portal made is locked
            // in the copy (KeyRingLockService says so in the log). A key there that is NOT locked is one somebody with
            // the storage key put in, or the copy from before the lock: it was taken into the empty folder and trusted.
            // Now nothing is taken and the read is refused; KeyRingRefusalService stops the start. A copy whose keys are
            // all locked is put back as before, and without the vault setting nothing changes.
            if (_vaultIsSet)
            {
                var unlocked = copied
                    .Where(c => KeyRingCopy.IsSafeName(c.Name) && IsKey(c) && KeyRingLocking.IsUnlockedKey(c.Element))
                    .Select(c => c.Name)
                    .ToList();
                if (unlocked.Count > 0)
                {
                    Refused = new KeyRingRefusedException(unlocked);
                    throw Refused;
                }
            }

            // Everything the copy holds that the folder lacks comes back (keys, and the revocations beside them). A key
            // that cannot be written into the folder is still used from the copy for this read.
            foreach (var (name, element) in copied)
            {
                if (!KeyRingCopy.IsSafeName(name) || inFolder.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
                inFolder.Add((name, new XElement(element)));
                try
                {
                    _folderRepository.StoreElement(new XElement(element), name);
                    _log.LogWarning("635: key {Name} was missing from the folder and was put back from the second copy", name);
                }
                catch (Exception e)
                {
                    _log.LogWarning(e, "635: key {Name} is used from the second copy but could not be put back into the folder", name);
                }
            }

            // Still no key: the copy held none, so this app never had one there. Only then is the shared folder looked at.
            if (!inFolder.Any(IsKey)) inFolder = TakeFromSharedFolder(inFolder);
        }
        else if (copied == null)
        {
            _log.LogWarning(copyProblem, "635: the second copy of the key ring could not be read; going on with the folder's {Count} keys", inFolder.Count);
        }

        if (copied != null)
        {
            var copy = copied;
            foreach (var (name, element) in inFolder)
            {
                if (copy.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
                TryCopy(name, element);
            }
            foreach (var (name, _) in copy)
            {
                if (!KeyRingCopy.IsSafeName(name) || inFolder.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
                _log.LogWarning("681: the second copy of the key ring holds {Name}, which the folder lacks; it is not used (only an empty folder is filled from the copy)", name);
            }
        }
        return inFolder;
    }

    private static bool IsKey((string Name, XElement Element) file) => file.Element.Name.LocalName == "key";

    public void StoreElement(XElement element, string friendlyName)
    {
        lock (_gate)
        {
            _folderRepository.StoreElement(element, friendlyName);
            TryCopy(friendlyName, element);
        }
    }

    // 681: every key in the folder still holding its secret in plain XML is locked with the encryptor (Key Vault);
    // readKey (Data Protection's own reader) must read the locked key exactly as it reads the plain one before the
    // file is replaced; then each copy still plain (or missing) is replaced by the locked key. Stops at the first key
    // that does not read back the same, leaving it as it was. Run again, it finds nothing to do. A copy out of reach
    // is reported after the folder is done.
    public KeyLockReport LockPlainKeys(IXmlEncryptor encryptor, Func<XElement, XElement> readKey)
    {
        lock (_gate)
        {
            // The ring settled first (an empty folder filled, or the read refused: see SettleRing), so what is locked is
            // the ring the portal uses.
            var own = SettleRing(out var copied, out var copyProblem);

            int lockedNow = 0, alreadyLocked = 0, copiesReplaced = 0, versionsDeleted = 0;
            foreach (var (name, element) in own)
            {
                if (element.Name.LocalName != "key") continue;   // a revocation holds no secret
                var locked = element;
                if (KeyRingLocking.HoldsPlainSecret(element))
                {
                    locked = KeyRingLocking.Lock(element, encryptor);
                    if (!KeyRingLocking.SameXml(readKey(locked), readKey(element)))
                        throw new InvalidOperationException($"681: key {name} did not read back the same through Key Vault; it was left as it was");
                    ReplaceInFolder(_folder, name, locked);
                    lockedNow++;
                }
                else
                {
                    alreadyLocked++;
                }

                if (copied == null) continue;
                try
                {
                    var inCopy = copied.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)).Element;
                    if (inCopy != null && !KeyRingLocking.HoldsPlainSecret(inCopy))
                    {
                        // 683 (KEY-4): already locked, but a pass cut short may have left plain versions behind it.
                        versionsDeleted += _copy.DeleteEarlierVersions(name);
                        continue;
                    }
                    versionsDeleted += _copy.Replace(name, new XElement(locked));
                    copiesReplaced++;
                }
                catch (Exception e)
                {
                    copyProblem ??= e;   // reported after the folder is done; the next try finishes the copies
                }
            }

            // The portal's own keys still plain in the shared folder it took them from are locked there too (each read back
            // the same first). A key only Kudu has there is Kudu's: never touched. A file there that cannot be read is not
            // the portal's concern and does not stop the rest (KEY-7).
            var sharedLocked = 0;
            if (_sharedFolder != null)
            {
                foreach (var (name, element) in ReadFolderLeniently(_sharedFolder))
                {
                    if (!own.Any(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
                    if (element.Name.LocalName != "key" || !KeyRingLocking.HoldsPlainSecret(element)) continue;
                    var locked = KeyRingLocking.Lock(element, encryptor);
                    if (!KeyRingLocking.SameXml(readKey(locked), readKey(element)))
                        throw new InvalidOperationException($"681: key {name} in the shared folder did not read back the same through Key Vault; it was left as it was");
                    ReplaceInFolder(_sharedFolder, name, locked);
                    sharedLocked++;
                }
            }

            if (copyProblem != null)
                throw new IOException("681: the folder's keys are locked, but the second copy could not be read or written to finish its keys", copyProblem);
            return new KeyLockReport(lockedNow, alreadyLocked, copiesReplaced, versionsDeleted, sharedLocked);
        }
    }

    // 681: an app that never had a copy in storage takes the key files of the shared folder it used before (the ring as
    // it was), and leaves a note there for whoever looks. Called only for a folder with no key and a copy that can be
    // read and is empty (SettleRing); a file already in the own folder is never replaced.
    private List<(string Name, XElement Element)> TakeFromSharedFolder(List<(string Name, XElement Element)> inFolder)
    {
        if (_sharedFolder == null) return inFolder;
        // 683 (audit 2026-11-26, W11-11): the files this pass wrote. When a write fails part-way they are taken out again
        // and the read fails (it is tried again, and no new key is made meanwhile). Before, the part-filled folder was
        // returned as the ring: it "held keys" from then on, so the rest was never taken, and what the missing keys had
        // sealed (two-step secrets, Google tokens, sessions) did not open.
        var written = new List<string>();
        var allIn = false;
        try
        {
            var taken = 0;
            // Review fix (batch 24, W11-11): a key file that cannot be READ for the moment (Kudu holding it open) fails the
            // pass as a failed write does. Skipped, the rest was taken, the folder "held keys", and that key never came.
            foreach (var (name, element) in ReadFolderLeniently(_sharedFolder, unreadableFails: true))
            {
                if (!KeyRingCopy.IsSafeName(name) || inFolder.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
                if (WriteNewInFolder(_folder, name, element))
                {
                    written.Add(name);
                    taken++;
                }
            }
            if (taken == 0) return inFolder;
            allIn = true;   // every file is in: a failure below (the note for people) undoes nothing
            Directory.CreateDirectory(_sharedFolder.FullName);
            File.WriteAllText(Path.Combine(_sharedFolder.FullName, MovedNote),
                $"The iPro portal's Data Protection keys were taken from this folder on {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC into {_folder.FullName}, " +
                "which nothing else uses (TODO 681). The portal does not take keys from this folder again; its keys left here are locked " +
                "once Key Vault is set (Azure__DataProtectionKeyId). Other keys here are Kudu's.\n");
            Console.WriteLine($"[KeyRing] the key ring now lives in its own folder {_folder.FullName}: {taken} key file(s) taken from {_sharedFolder.FullName}, which Kudu uses too.");
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "681: the keys could not all be taken from {Shared} into the portal's own folder; tried again at the next read", _sharedFolder.FullName);
            if (!allIn)
            {
                var left = 0;
                foreach (var name in written)
                {
                    try
                    {
                        File.Delete(Path.Combine(_folder.FullName, name + ".xml"));
                    }
                    catch (Exception undo) when (undo is IOException or UnauthorizedAccessException)
                    {
                        left++;
                    }
                }
                if (left > 0)
                    Console.WriteLine($"[KeyRing] WARNING: {left} of {written.Count} key file(s) taken from {_sharedFolder.FullName} could not be taken out of {_folder.FullName} again after the move failed part-way; the key ring there may be incomplete.");
                throw new IOException(
                    "681: the key ring could not all be taken from the shared folder into the portal's own folder. No part of it is used and no new key is made; the read is tried again.", e);
            }
        }
        return ReadFolder(_folder);
    }

    // A new file only (written beside, then moved without replacing): false when the name is already there.
    private static bool WriteNewInFolder(DirectoryInfo folder, string name, XElement element)
    {
        Directory.CreateDirectory(folder.FullName);
        var final = Path.Combine(folder.FullName, name + ".xml");
        if (File.Exists(final)) return false;
        var temp = Path.Combine(folder.FullName, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = File.Create(temp)) element.Save(stream);
            File.Move(temp, final, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(final))
        {
            return false;   // another instance wrote it first
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    // Written beside it, then moved over it: a reader sees the old file or the new one, never half of one.
    private static void ReplaceInFolder(DirectoryInfo folder, string name, XElement element)
    {
        var final = Path.Combine(folder.FullName, name + ".xml");
        var temp = Path.Combine(folder.FullName, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = File.Create(temp)) element.Save(stream);
            File.Move(temp, final, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private void TryCopy(string name, XElement element)
    {
        try
        {
            _copy.Write(name, new XElement(element));
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "635: key {Name} could not be copied to the second copy of the key ring", name);
        }
    }

    // The shared folder is Kudu's as well: a file there that is not XML is skipped, not an error. A file that cannot be
    // opened is skipped too (the lock pass: not the portal's concern, KEY-7), unless unreadableFails: the one-time take
    // must not go on without a key it could not read, so there the IOException / UnauthorizedAccessException is let out.
    private List<(string Name, XElement Element)> ReadFolderLeniently(DirectoryInfo folder, bool unreadableFails = false)
    {
        folder.Refresh();
        var found = new List<(string, XElement)>();
        if (!folder.Exists) return found;
        foreach (var file in folder.EnumerateFiles("*.xml", SearchOption.TopDirectoryOnly))
        {
            try
            {
                found.Add((Path.GetFileNameWithoutExtension(file.Name), XElement.Load(file.FullName)));
            }
            catch (Exception e) when (e is System.Xml.XmlException || (!unreadableFails && e is IOException or UnauthorizedAccessException))
            {
                _log.LogWarning(e, "681: {File} in the shared key folder could not be read; it is left alone", file.Name);
            }
        }
        return found;
    }

    // What FileSystemXmlRepository reads (every *.xml in the folder), with each file's name.
    private static List<(string Name, XElement Element)> ReadFolder(DirectoryInfo folder)
    {
        folder.Refresh();
        if (!folder.Exists) return new List<(string, XElement)>();
        return folder.EnumerateFiles("*.xml", SearchOption.TopDirectoryOnly)
            .Select(f => (Path.GetFileNameWithoutExtension(f.Name), XElement.Load(f.FullName)))
            .ToList();
    }
}
