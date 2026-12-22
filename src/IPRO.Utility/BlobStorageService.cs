using System.Collections.Concurrent;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPRO.Utility;

public interface IBlobStorageService
{
    Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate);
    Task<bool> DeleteAsync(string blobUrl);
    // 573: true when this is exactly the address the service gives a file (not merely one that
    // resolves to it). The real service checks; a fake has one spelling per file and says yes.
    bool IsOwnAddress(string? blobUrl) => true;
    Task<Stream?> DownloadAsync(string blobUrl);
    // Full public URLs of every blob in a container. Exists for the Admin orphan REPORT only --
    // nothing that deletes may be built on top of an enumeration (the rejected A5-H11 sweep design).
    Task<List<string>> ListAsync(string containerName);
    string GetPublicUrl(string containerName, string fileName);
    Task EnsureContainerAccessAsync(string containerName, bool isPrivate);

    // 767: is each new private file scanned for viruses (FileScanning:Enabled, set when the scanner is switched on in
    // Azure), and the scanner's answer for one file. The defaults are "no scanner": local work and the tests' fakes.
    bool ScansFiles => false;
    Task<FileScanAnswer> ReadScanAsync(string blobUrl) => Task.FromResult(FileScanAnswer.None);

    // 476: names with sizes and creation times. The default maps ListAsync so fakes and older
    // implementations keep working; the real service overrides it with the blob properties.
    async Task<List<BlobFileInfo>> ListDetailedAsync(string containerName)
    {
        var urls = await ListAsync(containerName);
        return urls.Select(u => new BlobFileInfo(u, u.Split('/').Last(), null, null)).ToList();
    }
}

// 767: None = no answer yet, or it could not be read just now.
public enum FileScanAnswer { None, Clean, Malicious, NotScanned }

// 476 (2026-09-11): one file in a container as the Backups page needs it.
public sealed record BlobFileInfo(string Url, string Name, long? SizeBytes, DateTimeOffset? CreatedOn);

public class AzureBlobStorageService : IBlobStorageService, IBlobDeleteWithOutcome
{
    private readonly BlobServiceClient _client;
    private readonly ILogger<AzureBlobStorageService> _logger;
    private readonly string _accountName;

    public AzureBlobStorageService(IConfiguration config, ILogger<AzureBlobStorageService> logger)
    {
        var connStr = config["Azure:StorageConnectionString"]!;
        _client = new BlobServiceClient(connStr);
        _accountName = config["Azure:StorageAccountName"]!;
        ScansFiles = string.Equals(config["FileScanning:Enabled"], "true", StringComparison.OrdinalIgnoreCase);
        _logger = logger;
    }

    public bool ScansFiles { get; }

    // 767: the scanner writes its answer on the file as an index tag, "Malware Scanning scan result". Only this
    // storage account's own key and the scanner can write tags, so an uploader cannot. An answer that is neither
    // "no threats" nor "malicious" (Error, Not scanned, or a word Microsoft adds later) is not a clean one.
    public static FileScanAnswer AnswerFrom(IDictionary<string, string>? tags)
    {
        var value = tags?.FirstOrDefault(t => t.Key.Contains("malware", StringComparison.OrdinalIgnoreCase)
            && t.Key.Contains("scan result", StringComparison.OrdinalIgnoreCase)).Value?.Trim();
        if (string.IsNullOrEmpty(value)) return FileScanAnswer.None;
        if (value.Equals("No threats found", StringComparison.OrdinalIgnoreCase)) return FileScanAnswer.Clean;
        return value.Equals("Malicious", StringComparison.OrdinalIgnoreCase) ? FileScanAnswer.Malicious : FileScanAnswer.NotScanned;
    }

    public async Task<FileScanAnswer> ReadScanAsync(string blobUrl)
    {
        if (!ScansFiles) return FileScanAnswer.None;
        try
        {
            var (containerName, blobName) = ParseBlobUrl(blobUrl);
            var tags = await _client.GetBlobContainerClient(containerName).GetBlobClient(blobName).GetTagsAsync();
            return AnswerFrom(tags.Value.Tags);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The virus scan result of {Url} could not be read", ForLog(blobUrl));
            return FileScanAnswer.None;
        }
    }

    // 683 (audit 2026-11-26, U01-13): the one table of the containers this storage uploads to and whether each is
    // private. A container's privacy was whatever the last caller's isPrivate said, re-set on every upload: one
    // caller passing the wrong flag would have made a private container (client documents, backups) public.
    public static readonly IReadOnlyDictionary<string, bool> ContainerIsPrivate = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["agent-photos"] = false,
        ["agent-logos"] = false,
        ["article-media"] = false,
        ["website-media"] = false,
        ["website-gallery"] = false,
        ["ecard-art"] = false,
        ["starter-content"] = false,
        ["agent-documents"] = true,
        ["portal-documents"] = true,
        ["db-backups"] = true
    };

    // 683 (audit 2026-11-26, U01-13): a container not in the table, or a flag that disagrees with it, is refused
    // before anything is stored or changed.
    public static bool CheckedAccess(string containerName, bool isPrivate)
    {
        if (!ContainerIsPrivate.TryGetValue(containerName ?? string.Empty, out var tablePrivate))
        {
            throw new InvalidOperationException($"'{containerName}' is not one of this storage's containers, so nothing was stored there.");
        }
        if (tablePrivate != isPrivate)
        {
            throw new InvalidOperationException($"The container '{containerName}' is {(tablePrivate ? "private" : "public")}; a caller asked for it {(isPrivate ? "private" : "public")}, so nothing was stored or changed.");
        }
        return tablePrivate;
    }

    // 683 (audit 2026-11-26, U01-13): the containers this process has already created and set, so an upload makes
    // its two storage calls the first time only (they were made before every file: about 80 for 20 gallery photos).
    private readonly ConcurrentDictionary<string, bool> _ensured = new(StringComparer.Ordinal);

    public async Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate)
    {
        CheckedAccess(containerName, isPrivate);
        if (!_ensured.ContainsKey(containerName))
        {
            await EnsureContainerAccessAsync(containerName, isPrivate);
        }

        var container = _client.GetBlobContainerClient(containerName);
        var safeName = $"{Guid.NewGuid():N}_{StoredFileName(fileName)}";
        var blob = container.GetBlobClient(safeName);

        await blob.UploadAsync(fileStream, new BlobHttpHeaders { ContentType = contentType });
        _logger.LogInformation("Uploaded blob {Name} to {Container}", safeName[..32], containerName);   // 779-21: the id, not the name the person gave the file
        return blob.Uri.ToString();
    }

    public async Task EnsureContainerAccessAsync(string containerName, bool isPrivate)
    {
        var accessType = CheckedAccess(containerName, isPrivate) ? PublicAccessType.None : PublicAccessType.Blob;
        var container = _client.GetBlobContainerClient(containerName);
        await container.CreateIfNotExistsAsync(accessType);
        await container.SetAccessPolicyAsync(accessType);
        _ensured[containerName] = true;
    }

    // The longest file name kept after the "{guid}_" prefix; the extension is kept when a name is cut.
    public const int MaxStoredFileNameLength = 150;

    // 683 (audit 2026-11-26, W03-23): cut at '\' as well as '/'. On Linux Path.GetFileName keeps a backslash,
    // and ParseBlobUrl refuses such a name, so the file could never be downloaded or deleted.
    // 683 (audit 2026-11-26, U01-11): and the rest of what can strand a file: a control character becomes '_',
    // trailing dots and spaces go (storage does not keep them, so the address handed back no longer finds the
    // file), and a very long name is cut to MaxStoredFileNameLength, keeping its extension. Nothing left: "file".
    public static string StoredFileName(string? fileName)
    {
        var name = fileName ?? string.Empty;
        var cut = name.LastIndexOfAny(new[] { '/', '\\' });
        if (cut >= 0) name = name[(cut + 1)..];
        name = new string(name.Select(c => char.IsControl(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        if (name.Length > MaxStoredFileNameLength)
        {
            var extension = Path.GetExtension(name);
            if (extension.Length > 20) extension = string.Empty;
            var keep = MaxStoredFileNameLength - extension.Length;
            if (char.IsHighSurrogate(name[keep - 1])) keep--;   // never half of a two-part character
            name = name[..keep].TrimEnd('.', ' ') + extension;
        }
        return name.Length == 0 ? "file" : name;
    }

    // 573: a file is deleted only under the exact address this service gives it. An address is
    // resolved by its path alone (ParseBlobUrl), so many spellings reach one file: another host, a
    // ?query, a #fragment, an escaped letter. The "is this file still used?" checks compare stored
    // addresses as text, so a second spelling of somebody's file looks unused. Refusing every
    // spelling but our own closes that for every caller at once. A refusal keeps the file.
    public bool IsOwnAddress(string? blobUrl)
    {
        if (string.IsNullOrWhiteSpace(blobUrl)) return false;
        try
        {
            var (containerName, blobName) = ParseBlobUrl(blobUrl);
            var own = _client.GetBlobContainerClient(containerName).GetBlobClient(blobName).Uri.ToString();
            return string.Equals(own, blobUrl, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return false;
        }
    }

    // 779-21: a stored name is "<32 hex digits>_<the name the person gave the file>". The log keeps the address up to the
    // hex id, which finds the file, and leaves out the person's own name for it ("2026 tax return - J Smith.pdf").
    public static string ForLog(string? blobUrl)
    {
        var value = blobUrl ?? string.Empty;
        var query = value.IndexOf('?');
        if (query >= 0) value = value[..query];
        var slash = value.LastIndexOf('/');
        var name = value[(slash + 1)..];
        var mark = name.IndexOf('_');
        return mark == 32 ? value[..(slash + 1)] + name[..32] + "_(name left out)" : value[..(slash + 1)] + "(name left out)";
    }

    public async Task<bool> DeleteAsync(string blobUrl)
    {
        if (!IsOwnAddress(blobUrl))
        {
            _logger.LogWarning("Refused to delete {Url}: it is not an address this storage gave a file", ForLog(blobUrl));
            return false;
        }

        try
        {
            var (containerName, blobName) = ParseBlobUrl(blobUrl);
            var container = _client.GetBlobContainerClient(containerName);
            var blob = container.GetBlobClient(blobName);
            return await blob.DeleteIfExistsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete blob {Url}", ForLog(blobUrl));
            return false;
        }
    }

    // 683 (audit 2026-11-26, W02-18): the same delete, telling "already gone" apart from a storage error, so a
    // screen keeps its row when the file may still be stored. An address that is not this storage's own holds
    // nothing of ours to remove, so it counts as already gone (as DeleteAsync's false did) and its row can go.
    public async Task<BlobDeleteOutcome> DeleteWithOutcomeAsync(string blobUrl)
    {
        if (!IsOwnAddress(blobUrl))
        {
            _logger.LogWarning("Not deleting {Url}: it is not an address this storage gave a file", ForLog(blobUrl));
            return BlobDeleteOutcome.AlreadyGone;
        }

        try
        {
            var (containerName, blobName) = ParseBlobUrl(blobUrl);
            bool deleted = await _client.GetBlobContainerClient(containerName).GetBlobClient(blobName).DeleteIfExistsAsync();
            return deleted ? BlobDeleteOutcome.Deleted : BlobDeleteOutcome.AlreadyGone;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete blob {Url}", ForLog(blobUrl));
            return BlobDeleteOutcome.Failed;
        }
    }

    public async Task<Stream?> DownloadAsync(string blobUrl)
    {
        var (containerName, blobName) = ParseBlobUrl(blobUrl);
        var container = _client.GetBlobContainerClient(containerName);
        var blob = container.GetBlobClient(blobName);
        // 683 (audit 2026-11-26, W02-18, W03-22): a missing file is null (the callers answer 404), not a 500.
        try
        {
            var response = await blob.DownloadAsync();
            return response.Value.Content;
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public string GetPublicUrl(string containerName, string fileName) =>
        $"https://{_accountName}.blob.core.windows.net/{containerName}/{fileName}";

    public async Task<List<string>> ListAsync(string containerName)
    {
        var container = _client.GetBlobContainerClient(containerName);
        var urls = new List<string>();
        if (!await container.ExistsAsync()) return urls;
        await foreach (var blob in container.GetBlobsAsync())
        {
            // Built through the container client's own Uri (not GetPublicUrl) so Azurite's
            // path-style addressing in local dev produces the same URLs the app stored at upload.
            urls.Add(ListedAddress(container, blob.Name));
        }
        return urls;
    }

    // 476: the same enumeration with each blob's size and creation time, for the Backups page.
    public async Task<List<BlobFileInfo>> ListDetailedAsync(string containerName)
    {
        var container = _client.GetBlobContainerClient(containerName);
        var files = new List<BlobFileInfo>();
        if (!await container.ExistsAsync()) return files;
        await foreach (var blob in container.GetBlobsAsync())
        {
            files.Add(new BlobFileInfo(ListedAddress(container, blob.Name), blob.Name, blob.Properties.ContentLength, blob.Properties.CreatedOn));
        }
        return files;
    }

    // 683 (audit 2026-11-26, U01-12): a listed file's address is spelled the way UploadAsync returned it (the blob
    // client's Uri, which keeps a '#', '%' or '?' in the name escaped). The raw name was pasted in, so the orphan
    // report compared "Invoice #12.pdf" with the stored "Invoice %2312.pdf" and listed a file in use as unused.
    public static string ListedAddress(BlobContainerClient container, string blobName) =>
        container.GetBlobClient(blobName).Uri.ToString();

    // Azurite uses path-style URLs (account name as a path segment) while real Azure Storage
    // uses virtual-hosted-style URLs (account name in the host). Strip the service client's own
    // base path so both formats resolve to the same {container}/{blob} split.
    private (string ContainerName, string BlobName) ParseBlobUrl(string blobUrl)
    {
        var uri = new Uri(blobUrl);
        var basePath = _client.Uri.AbsolutePath.TrimEnd('/');
        var relativePath = uri.AbsolutePath;
        if (basePath.Length > 0 && relativePath.StartsWith(basePath, StringComparison.Ordinal))
        {
            relativePath = relativePath[basePath.Length..];
        }
        var parts = relativePath.TrimStart('/').Split('/', 2);
        if (parts.Length != 2)
        {
            // A URL with no blob segment. DeleteAsync used to swallow the resulting
            // IndexOutOfRangeException while DownloadAsync turned it into a 500; fail the same
            // recognisable way in both.
            throw new ArgumentException($"Blob URL has no blob segment: {blobUrl}", nameof(blobUrl));
        }

        // AbsolutePath is percent-ENCODED, but the Azure SDK expects the blob's real name. Without
        // decoding, an upload called "logo-mobile copy.png" is looked up as "logo-mobile%20copy.png"
        // and simply isn't found -- DeleteIfExistsAsync returns false with no exception, and downloads
        // 404, so it fails silently in both directions. Found 2026-08-04 when an agent deletion
        // reported "2 uploaded files" against a preview that listed 3.
        //
        // Splitting BEFORE decoding is deliberate: a '/' inside a blob name arrives as %2F and must
        // survive the split, then decode back to a slash rather than being treated as a separator.
        var containerName = Uri.UnescapeDataString(parts[0]);
        var blobName = Uri.UnescapeDataString(parts[1]);

        // ROOT-CAUSE GUARD for the 2026-08-05 media-proxy traversal. This decode is the second one
        // a proxied path goes through (ASP.NET already decoded the request path once), so a
        // double-encoded "%252e%252e" arrives here as "%2e%2e" and becomes ".." right at this line.
        // GetBlobClient then resolves the dot segment and silently moves to ANOTHER container --
        // which is how an allowlisted public container reached agent-documents. No legitimate blob
        // name this system creates contains a dot segment or a leading slash (names are
        // "{guid:N}_{filename}"), so rejecting them here kills the whole class for every caller
        // rather than only the one that was noticed.
        if (HasTraversal(blobName) || HasTraversal(containerName))
        {
            throw new ArgumentException("Blob URL contains a path traversal segment.", nameof(blobUrl));
        }

        return (containerName, blobName);
    }

    private static bool HasTraversal(string value)
    {
        if (value.StartsWith('/') || value.StartsWith('\\')) return true;
        if (value.Contains('\\', StringComparison.Ordinal)) return true;
        return value.Split('/').Any(segment => segment == ".." || segment == ".");
    }
}
