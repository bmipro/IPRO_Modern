using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Business.SiteImport;

// 572: the reading and record keeping around SiteHandoverBuilder. Reads a customer's site, articles
// and forms, fetches the site's pictures from storage, and -- when a package is actually handed out --
// records the hand-over so the package that comes back can be checked against it.
public static class SiteHandoverService
{
    // The public containers a website's pictures live in. A page's image address is text a customer
    // can type, so the hand-over reads a picture only from these: never from the private containers
    // (documents, portal files) that share the storage account.
    private static readonly string[] ImageContainers = { "website-media", "agent-logos", "article-media", "starter-content", "agent-photos" };

    // The section types this customer's package includes: the five every site has, and the three that
    // follow a paid feature (the same three gates the page editor's "add section" applies).
    public static IReadOnlySet<string> AllowedBlockTypes(bool articles, bool blog, bool customForms)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            WebsiteBlockTypes.Hero, WebsiteBlockTypes.Text, WebsiteBlockTypes.Services, WebsiteBlockTypes.CallToAction, WebsiteBlockTypes.ContactForm
        };
        if (articles) allowed.Add(WebsiteBlockTypes.ArticleContent);
        if (blog) allowed.Add(WebsiteBlockTypes.Blog);
        if (customForms) allowed.Add(WebsiteBlockTypes.Form);
        return allowed;
    }

    // The package for this site as it is now, or the reasons it cannot be handed over. Nothing is
    // written: call RecordAsync when the package is given out.
    // readStarterBanner (574): the bytes of one of the page editor's own starter banners, by file
    // name. Those are files of the portal, not of storage; without a reader such a picture cannot be
    // read and the site is not handed over.
    public static async Task<SiteHandover> BuildAsync(
        IPRODbContext db, IBlobStorageService blob, AgentWebsite site, IReadOnlySet<string> allowedBlockTypes, long storageLimitBytes,
        Func<string, Task<byte[]?>>? readStarterBanner = null,
        Func<string, Task<byte[]?>>? readPortalImage = null,
        bool hostWords = false,
        bool businessKinds = false)
    {
        var agent = site.AgentUser ?? await db.AgentUsers.AsNoTracking().FirstAsync(a => a.Id == site.AgentUserId);
        var template = site.Template ?? await db.WebsiteTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == site.TemplateId);
        var pages = await db.WebsitePages.AsNoTracking()
            .Where(p => p.AgentWebsiteId == site.Id)
            .Include(p => p.Blocks)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Title)
            .ToListAsync();

        var articles = allowedBlockTypes.Contains(WebsiteBlockTypes.ArticleContent) || allowedBlockTypes.Contains(WebsiteBlockTypes.Blog)
            ? await db.Articles.AsNoTracking()
                .Where(a => a.AgentUserId == site.AgentUserId && a.IsPublished)
                .OrderByDescending(a => a.PublishedAt ?? a.CreatedAt).ThenByDescending(a => a.Id)
                .Select(a => new Article { Id = a.Id, Title = a.Title, Summary = a.Summary, ImageUrl = a.ImageUrl, PublishedAt = a.PublishedAt, CreatedAt = a.CreatedAt })
                .ToListAsync()
            : new List<Article>();

        var forms = new List<HandoverForm>();
        if (allowedBlockTypes.Contains(WebsiteBlockTypes.Form))
        {
            var rows = await db.WebsiteForms.AsNoTracking().Where(f => f.AgentUserId == site.AgentUserId && f.IsActive).OrderBy(f => f.Title).ToListAsync();
            var formIds = rows.Select(f => f.Id).ToList();
            var fields = await db.WebsiteFormFields.AsNoTracking().Where(x => formIds.Contains(x.WebsiteFormId)).ToListAsync();
            var fieldIds = fields.Select(x => x.Id).ToList();
            var options = (await db.WebsiteFormFieldOptions.AsNoTracking().Where(o => fieldIds.Contains(o.WebsiteFormFieldId)).ToListAsync())
                .GroupBy(o => o.WebsiteFormFieldId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.OrderBy(o => o.SortOrder).ThenBy(o => o.Id).Select(o => o.Text).ToList());
            forms = rows.Select(f => new HandoverForm(f, fields.Where(x => x.WebsiteFormId == f.Id).ToList(), options)).ToList();
        }

        var remaining = storageLimitBytes <= 0
            ? long.MaxValue
            : Math.Max(0, storageLimitBytes - await AgentStorage.TotalBytesAsync(db, site.AgentUserId));
        var businessName = !string.IsNullOrWhiteSpace(agent.CompanyName) ? agent.CompanyName
            : !string.IsNullOrWhiteSpace(site.SiteTitle) ? site.SiteTitle
            : $"{agent.FirstName} {agent.LastName}";

        var input = new SiteHandoverBuilder.Input(site, businessName, agent.BusinessType ?? string.Empty, template?.TemplateKey ?? string.Empty,
            pages, allowedBlockTypes, articles, forms, remaining, DateTime.UtcNow) { HostWords = hostWords, BusinessKinds = businessKinds, Profession = agent.Profession ?? string.Empty };
        try
        {
            return await SiteHandoverBuilder.BuildAsync(input, url =>
                StarterBannerFile(url) is { } banner
                    ? (readStarterBanner == null ? Task.FromResult<byte[]?>(null) : readStarterBanner(banner))
                    : StockPictureFile(url) is { } stock
                        ? (readPortalImage == null ? Task.FromResult<byte[]?>(null) : readPortalImage(stock))
                        : FetchImageAsync(blob, url));
        }
        catch (StorageDidNotAnswerException)
        {
            // 683 (W09-17): one plain reason, and a flag the caller can answer "try again in a minute" on.
            return new SiteHandover { Blockers = new[] { StorageDidNotAnswerMessage }, StorageDidNotAnswer = true };
        }
    }

    // The hand-over is on record from the moment its package is given out. Each delivered picture
    // that is a row of the site's media library gets its content hash, which is how the returning
    // package's unchanged pictures are recognized.
    public static async Task<WebsiteBuilderHandover> RecordAsync(IPRODbContext db, AgentWebsite site, SiteHandover handover, string issuedBy)
    {
        if (!handover.CanHandOver) throw new InvalidOperationException("Only a package that was made is recorded.");

        var byUrl = handover.Delivered.GroupBy(d => d.Url).ToDictionary(g => g.Key, g => g.First().Sha256, StringComparer.Ordinal);
        var urls = byUrl.Keys.ToList();
        var assets = await db.WebsiteMediaAssets.Where(a => a.AgentWebsiteId == site.Id && urls.Contains(a.BlobUrl)).ToListAsync();
        foreach (var asset in assets.Where(a => string.IsNullOrEmpty(a.ContentSha256))) asset.ContentSha256 = byUrl[asset.BlobUrl];

        // 574: only the newest hand-over can come back, so only its pictures need keeping. An older
        // one lets go of the list that holds them (BlobReferences reads DeliveredJson).
        foreach (var older in await db.WebsiteBuilderHandovers
                     .Where(h => h.AgentWebsiteId == site.Id && (h.DeliveredJson != "[]" || h.HostSectionsJson != null)).ToListAsync())
        {
            older.DeliveredJson = "[]";
            // 576: and of the sections it sent out as locked boxes (their pictures are held the same way).
            older.HostSectionsJson = null;
        }

        var row = new WebsiteBuilderHandover
        {
            AgentUserId = site.AgentUserId,
            AgentWebsiteId = site.Id,
            HandoverId = handover.HandoverId,
            IssuedAt = handover.IssuedAt,
            SessionExpiresAt = handover.SessionExpiresAt,
            // 683 (W09-15): kept for the record only; nothing in iPro verifies it (SiteHandoverBuilder says why).
            SessionTokenSha256 = BuilderPackageReader.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(handover.SessionToken))),
            IssuedBy = issuedBy.Length <= 100 ? issuedBy : issuedBy[..100],
            TemplateName = handover.TemplateName,
            PackageSha256 = BuilderPackageReader.Hex(SHA256.HashData(handover.Zip)),
            PageCount = handover.Pages.Count,
            ImageCount = handover.Delivered.Count,
            AllowedBlockTypesJson = JsonSerializer.Serialize(handover.AllowedBlockTypes),
            ArticleIdsJson = JsonSerializer.Serialize(handover.ArticleIds),
            FormIdsJson = JsonSerializer.Serialize(handover.FormIds),
            PagesJson = JsonSerializer.Serialize(handover.Pages),
            // Written as the addresses are (an accent or an apostrophe is not turned into an escape):
            // the "is this file still used?" check looks for the address as text.
            DeliveredJson = JsonSerializer.Serialize(handover.Delivered, AddressesAsWritten),
            LogoUrl = handover.LogoUrl.Length <= 500 ? handover.LogoUrl : string.Empty,
            NotesJson = JsonSerializer.Serialize(handover.Notes),
            // 576: each locked box's section as it was, addresses written as they are (see DeliveredJson).
            HostSectionsJson = handover.HostSections.Count == 0 ? null : JsonSerializer.Serialize(handover.HostSections, AddressesAsWritten)
        };
        db.WebsiteBuilderHandovers.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    public static readonly JsonSerializerOptions AddressesAsWritten = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // 810 (found in the owner's local test, 2026-12-28): a stock picture that ships with the portal
    // ("/images/stock/<file>", or its banner strip "/images/stock/banner/<file>"; StockPictureSeed, December 2026).
    // Like the starter banners it is a file of the portal, not of storage, and nothing read it: a site with one on a
    // page could not be opened in the builder at all ("could not be read from iPro's storage"). Returns its place
    // under the portal's images folder ("stock/<file>"), else null. Only a plain picture file name passes.
    public static string? StockPictureFile(string? url)
    {
        const string root = "/images/stock/";
        var address = (url ?? string.Empty).Trim();
        if (!address.StartsWith(root, StringComparison.Ordinal)) return null;
        var rest = address[root.Length..];
        var folder = "stock/";
        if (rest.StartsWith("banner/", StringComparison.Ordinal)) { rest = rest["banner/".Length..]; folder = "stock/banner/"; }
        return System.Text.RegularExpressions.Regex.IsMatch(rest, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,120}\.(jpg|jpeg|png|webp|gif)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            && !rest.Contains("..", StringComparison.Ordinal)
            ? folder + rest
            : null;
    }

    // "/images/starter-banners/<file>" for a file the page editor really offers: its name, else null.
    public static string? StarterBannerFile(string? url) =>
        WebsiteStarterBannerCatalog.All.FirstOrDefault(b => string.Equals(b.Url, url?.Trim(), StringComparison.Ordinal))?.FileName;

    public static Task<WebsiteBuilderHandover?> FindAsync(IPRODbContext db, int websiteId, string handoverId) =>
        db.WebsiteBuilderHandovers.AsNoTracking().FirstOrDefaultAsync(h => h.AgentWebsiteId == websiteId && h.HandoverId == handoverId);

    // The newest hand-over of a site: the only one whose package may come back, because every later
    // hand-over carries a later state of the site.
    public static Task<WebsiteBuilderHandover?> LatestAsync(IPRODbContext db, int websiteId) =>
        db.WebsiteBuilderHandovers.AsNoTracking()
            .Where(h => h.AgentWebsiteId == websiteId)
            .OrderByDescending(h => h.IssuedAt).ThenByDescending(h => h.Id)
            .FirstOrDefaultAsync();

    // 576: the sections a hand-over sent out as locked boxes (none for a row made before they existed).
    public static IReadOnlyList<HandoverHostSection> HostSections(WebsiteBuilderHandover? handover) =>
        string.IsNullOrWhiteSpace(handover?.HostSectionsJson) ? Array.Empty<HandoverHostSection>() : List<HandoverHostSection>(handover.HostSectionsJson);

    public static IReadOnlyList<T> List<T>(string json)
    {
        try { return JsonSerializer.Deserialize<List<T>>(json) ?? new List<T>(); }
        catch (JsonException) { return new List<T>(); }
    }

    // A picture's bytes, only when its address is a file in one of the public image containers.
    // Null for anything else: an address on another site, a path on this one, a private container.
    public static async Task<byte[]?> FetchImageAsync(IBlobStorageService blob, string url)
    {
        // 574: and only under the address storage itself gave the file. The list below reads the path;
        // storage reads the path its own way, and the two did not agree on every address.
        if (!IsSiteImageAddress(url) || !blob.IsOwnAddress(url.Trim())) return null;
        try
        {
            await using var stream = await blob.DownloadAsync(url);
            if (stream == null) return null;
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk)) > 0)
            {
                // One byte over the limit is enough to know it is too large; the builder says so.
                // (574: it used to stop SHORT of the limit and pass a cut-off picture as whole.)
                buffer.Write(chunk, 0, (int)Math.Min(read, BuilderContract.MaxAssetBytes + 1 - buffer.Length));
                if (buffer.Length > BuilderContract.MaxAssetBytes) break;
            }
            return buffer.ToArray();
        }
        // 683 (audit 2026-11-26, W09-17): storage itself not answering is not "this picture cannot be read". Every
        // such failure used to come back as null, and the hand-over then told the adviser, picture by picture, to
        // choose each one again in the page editor, when nothing was wrong with any of them.
        catch (Exception ex) when (StorageDidNotAnswer(ex))
        {
            throw new StorageDidNotAnswerException(ex);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or Azure.RequestFailedException)
        {
            return null;
        }
    }

    // 683 (W09-17): only a failure that says nothing about the picture: the connection broke or timed out, storage
    // gave no answer at all (status 0), asked to wait (408, 429) or failed itself (500 and above). Any other answer
    // (400, 403, 404, 409 ...) is about that one file: it is named, as before, so the adviser can replace it. Told
    // "try again in a minute" for those, the adviser would be refused on every try and never learn which picture.
    private static bool StorageDidNotAnswer(Exception ex) => ex switch
    {
        Azure.RequestFailedException failed => failed.Status is 0 or 408 or 429 or >= 500,
        IOException or TimeoutException or TaskCanceledException => true,
        _ => false
    };

    // 683 (W09-17): iPro's file storage failed while a picture was being read (not "no such file": that is null).
    public sealed class StorageDidNotAnswerException : Exception
    {
        public StorageDidNotAnswerException(Exception inner) : base("iPro's file storage did not answer.", inner) { }
    }

    public const string StorageDidNotAnswerMessage =
        "iPro's file storage did not answer just now, so the website's pictures could not be read. Nothing is wrong with the pictures and nothing was changed. Try again in a minute.";

    // "https://<account>.blob.core.windows.net/<container>/<name>", or the local emulator's
    // "http://127.0.0.1:10000/<account>/<container>/<name>": the container is the first or the second
    // part of the path. No part may climb ("..") and nothing may still be percent-encoded after one
    // decode (the trick that walked past the media proxy's list in August).
    public static bool IsSiteImageAddress(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (path.Contains('%') || path.Contains('\\')) return false;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(part => part is ".." or ".")) return false;
        // On the real storage host the container is the first part. Only the local emulator puts the
        // account name before it; anywhere else a second-place match would be a private container
        // with a public one's name inside the file name.
        var at = uri.IsLoopback && parts.Length > 1 && !ImageContainers.Contains(parts[0], StringComparer.Ordinal) ? 1 : 0;
        return parts.Length > at + 1 && ImageContainers.Contains(parts[at], StringComparer.Ordinal);
    }
}
