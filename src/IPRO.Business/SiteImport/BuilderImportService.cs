using System.Text.Json;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Business.SiteImport;

// 571: the importer's work on the database and storage. Four steps, each its own call:
//
//   StoreAsync    a package that passed every rule: its new images go into the site's media library,
//                 its template.json into a WebsiteBuilderImport row. The site itself is untouched.
//   PlanAsync     what bringing it in would do (SiteImportPlan), for the review screen and the look.
//   ApplyAsync    writes exactly that plan, after keeping the site as it was.
//   RestoreAsync  puts the site back as it was (DiscardAsync drops a package that never went in).
//
// 572: a package may also be the return of a site iPro handed to the builder (SiteHandoverService).
// It is then held to that hand-over: its section types, its articles and forms as they are NOW, and
// only the site's newest hand-over can come back.
//
// Static with the context passed in, like ClientRecycleBin: the admin app runs it today and the
// portal will when a customer returns from the builder.
public static class BuilderImportService
{
    public const string MediaContainer = "website-media";

    // Where an image the package uses is stored. Created = this import put it in the media library
    // (false: the site already held the same bytes, so the existing image is linked). MediaAssetId is
    // 0 for a picture that is not a row of the media library (a logo the hand-over delivered).
    public sealed record StoredImage(string Ref, string Url, int MediaAssetId, bool Created, string Sha256, long Bytes);

    public sealed record ApplyResult(bool Ok, IReadOnlyList<string> Problems)
    {
        // 576: how many sections of replaced pages were kept though the package did not have them.
        public int KeptSections { get; init; }
        // 581: the rows of the pages at a new address written as the page they were, and those of them
        // whose old address does not arrive at them (PlannedPage.OldAddressNote).
        public IReadOnlyList<int> MovedPageIds { get; init; } = Array.Empty<int>();
        public IReadOnlyList<int> MovedWithoutOldAddress { get; init; } = Array.Empty<int>();
        public static ApplyResult Failed(params string[] problems) => new(false, problems);
        public static ApplyResult Done() => new(true, Array.Empty<string>());
    }

    // What a package for this site is checked against. packageHandoverId is what the package says
    // about itself (BuilderPackageReader.PeekHandoverId): empty for a site built from scratch in the
    // builder, else the hand-over it answers. Only the site's newest hand-over can come back; for any
    // other id the reader says which hand-over the site is waiting for.
    public static async Task<BuilderImportContext> ContextAsync(IPRODbContext db, AgentWebsite site, long storageLimitBytes, string? packageHandoverId = null)
    {
        var known = (await db.WebsiteMediaAssets.AsNoTracking()
            .Where(a => a.AgentWebsiteId == site.Id && a.ContentSha256 != "")
            .Select(a => a.ContentSha256)
            .Distinct()
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);
        // 585: a starter banner is never stored (StoreAsync links the shared file), so it uses no storage.
        known.UnionWith(WebsiteStarterBannerHashes.FileBySha256.Keys);
        // A limit of zero or less means no limit, as in the page editor's own upload.
        var remaining = storageLimitBytes <= 0
            ? long.MaxValue
            : Math.Max(0, storageLimitBytes - await AgentStorage.TotalBytesAsync(db, site.AgentUserId));
        if (string.IsNullOrEmpty(packageHandoverId)) return BuilderImportContext.DesignerTemplate(known, remaining);

        var handover = await SiteHandoverService.LatestAsync(db, site.Id);
        if (handover == null) return BuilderImportContext.DesignerTemplate(known, remaining);
        var allowed = SiteHandoverService.List<string>(handover.AllowedBlockTypesJson).ToHashSet(StringComparer.Ordinal);
        if (handover.HandoverId != packageHandoverId)
        {
            return new BuilderImportContext(handover.HandoverId, allowed, new HashSet<int>(), new HashSet<int>(), known, remaining);
        }
        // 808: the designs a return's `design` may name: every active one, asked again each time the package is read,
        // so a design retired since the adviser chose it is refused with a sentence (section 2.1). The site's own
        // font goes with them: its template is read here where the caller did not load it.
        var designs = await SiteDesigns.CatalogAsync(db, null);
        var presentFont = SiteDesigns.PresentFont(site.Template != null ? site
            : await db.AgentWebsites.AsNoTracking().Include(w => w.Template).FirstOrDefaultAsync(w => w.Id == site.Id) ?? site);

        // The articles and forms the hand-over listed that are STILL the customer's published
        // articles and active forms: one unpublished since cannot be shown, so it is refused (section 7).
        var listedArticles = SiteHandoverService.List<int>(handover.ArticleIdsJson);
        var listedForms = SiteHandoverService.List<int>(handover.FormIdsJson);
        var articles = await db.Articles.AsNoTracking()
            .Where(a => a.AgentUserId == site.AgentUserId && a.IsPublished && listedArticles.Contains(a.Id)).Select(a => a.Id).ToListAsync();
        var forms = await db.WebsiteForms.AsNoTracking()
            .Where(f => f.AgentUserId == site.AgentUserId && f.IsActive && listedForms.Contains(f.Id)).Select(f => f.Id).ToListAsync();
        foreach (var delivered in SiteHandoverService.List<HandoverImage>(handover.DeliveredJson)) known.Add(delivered.Sha256);
        // 576: and the locked boxes it sent out. Only those may come back.
        return new BuilderImportContext(handover.HandoverId, allowed, articles.ToHashSet(), forms.ToHashSet(), known, remaining,
            SiteHandoverService.HostSections(handover).Select(h => h.Id).ToHashSet(), designs, presentFont);
    }

    // status and source (585): a package a customer sent from the builder is stored as theirs at once,
    // and a "See it on my site" look (status Preview) is stored as a look with its key for the hour, in
    // the same write: there is never a moment when either reads as a SuperAdmin's upload. A look's new
    // pictures are files of their own and never rows of the media library: a look writes nothing to the
    // site, and its files go when it is dropped (ReleaseImagesAsync).
    public static async Task<WebsiteBuilderImport> StoreAsync(
        IPRODbContext db, IBlobStorageService blob, AgentWebsite site, BuilderPackage package, string fileName, string uploadedBy,
        string status = WebsiteBuilderImportStatus.Pending, string source = WebsiteBuilderImportSources.Staff)
    {
        if (!package.IsValid) throw new InvalidOperationException("Only a package that passed every rule is stored.");
        if (status is not (WebsiteBuilderImportStatus.Pending or WebsiteBuilderImportStatus.Preview))
            throw new ArgumentException("A package is stored waiting, or as a look.", nameof(status));
        var look = status == WebsiteBuilderImportStatus.Preview;
        var template = package.Template!;

        // Every picture the site already stores, by its content: the media library's, and for a
        // returning package the ones its hand-over delivered (a logo is not a row of the library).
        var byHash = new Dictionary<string, (string Url, int MediaAssetId)>(StringComparer.Ordinal);
        var existing = await db.WebsiteMediaAssets
            .Where(a => a.AgentWebsiteId == site.Id && a.ContentSha256 != "")
            .OrderBy(a => a.Id)
            .ToListAsync();
        foreach (var asset in existing) byHash.TryAdd(asset.ContentSha256, (asset.BlobUrl, asset.Id));
        if (template.HandoverId.Length > 0)
        {
            var handover = await SiteHandoverService.FindAsync(db, site.Id, template.HandoverId);
            foreach (var delivered in SiteHandoverService.List<HandoverImage>(handover?.DeliveredJson ?? "[]"))
            {
                byHash.TryAdd(delivered.Sha256, (delivered.Url, 0));
            }
        }

        // The images and the package's row are recorded together or not at all. Storage is outside
        // the transaction: what was uploaded for a package that was not recorded is taken back out.
        var created = new List<WebsiteMediaAsset>();
        var lookFiles = new List<(string Sha256, string Url, long Bytes)>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            foreach (var image in package.Images.Values.OrderBy(i => i.Ref, StringComparer.Ordinal))
            {
                if (byHash.ContainsKey(image.Sha256)) continue;
                // 585: one of the page editor's own starter banners (the builder offers them too) is
                // linked to the shared file, as the page editor links it, and never stored again.
                if (WebsiteStarterBannerHashes.UrlFor(image.Sha256) is { } banner)
                {
                    byHash[image.Sha256] = (banner, 0);
                    continue;
                }
                using var stream = new MemoryStream(image.Bytes, writable: false);
                var url = await blob.UploadAsync(stream, image.FileName, MediaContainer, image.ContentType, isPrivate: false);
                if (look)
                {
                    lookFiles.Add((image.Sha256, url, image.Length));
                    byHash[image.Sha256] = (url, 0);
                    continue;
                }
                var asset = new WebsiteMediaAsset
                {
                    AgentWebsiteId = site.Id,
                    OriginalFileName = image.FileName,
                    BlobUrl = url,
                    ContentType = image.ContentType,
                    FileSize = image.Length,
                    ContentSha256 = image.Sha256
                };
                db.WebsiteMediaAssets.Add(asset);
                created.Add(asset);
                byHash[image.Sha256] = (url, 0);
            }
            await db.SaveChangesAsync();
            foreach (var asset in created) byHash[asset.ContentSha256] = (asset.BlobUrl, asset.Id);

            var createdHashes = created.Select(a => a.ContentSha256).Concat(lookFiles.Select(f => f.Sha256)).ToHashSet(StringComparer.Ordinal);
            var stored = package.Images.Values
                .OrderBy(i => i.Ref, StringComparer.Ordinal)
                .Select(i => new StoredImage(i.Ref, byHash[i.Sha256].Url, byHash[i.Sha256].MediaAssetId, createdHashes.Contains(i.Sha256), i.Sha256, i.Length))
                .ToList();
            var import = new WebsiteBuilderImport
            {
                AgentUserId = site.AgentUserId,
                AgentWebsiteId = site.Id,
                Status = status,
                Source = source,
                FileName = Clip(Path.GetFileName(fileName), 200),
                PackageSha256 = package.Sha256,
                TemplateName = template.TemplateName,
                Theme = template.Theme,
                HandoverId = template.HandoverId,
                PageCount = template.Pages.Count,
                BlockCount = template.Pages.Sum(p => p.Blocks.Count),
                NewImageCount = created.Count + lookFiles.Count,
                NewImageBytes = created.Sum(a => a.FileSize) + lookFiles.Sum(f => f.Bytes),
                TemplateJson = package.TemplateJson,
                AssetMapJson = JsonSerializer.Serialize(stored),
                UploadedBy = Clip(uploadedBy, 100),
                CreatedAt = DateTime.UtcNow
            };
            if (look)
            {
                import.PreviewKey = NewLookKey();
                import.PreviewKeyExpiresAt = import.CreatedAt.Add(LookLifetime);
            }
            db.WebsiteBuilderImports.Add(import);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return import;
        }
        catch
        {
            await transaction.RollbackAsync();
            foreach (var asset in created)
            {
                db.Entry(asset).State = EntityState.Detached;
                await blob.DeleteAsync(asset.BlobUrl);
            }
            foreach (var file in lookFiles) await blob.DeleteAsync(file.Url);
            throw;
        }
    }

    public static IReadOnlyList<StoredImage> StoredImages(WebsiteBuilderImport import)
    {
        try { return JsonSerializer.Deserialize<List<StoredImage>>(import.AssetMapJson) ?? new List<StoredImage>(); }
        catch (JsonException) { return new List<StoredImage>(); }
    }

    // Handover: the hand-over a returning package answers (null for a site built from scratch).
    public sealed record PlanResult(BuilderPackage Package, SiteImportPlan? Plan, AgentWebsite Site, WebsiteBuilderHandover? Handover = null);

    // The stored package read again and laid over the site as it is now. Plan is null when the
    // package no longer passes (Package.Problems says why).
    // keepSectionIds (576): the sections of replaced pages the operator keeps, by their rows (SectionGoing.BlockId).
    // movedFrom (581): the operator's word on each package page at a new address (ParseMoves).
    public static async Task<PlanResult?> PlanAsync(
        IPRODbContext db, WebsiteBuilderImport import, IReadOnlySet<int>? removePageIds = null, IReadOnlySet<int>? keepPageIds = null,
        IReadOnlySet<int>? keepSectionIds = null, IReadOnlyDictionary<string, int>? movedFrom = null)
    {
        var site = await db.AgentWebsites.AsNoTracking().Include(w => w.AgentUser).Include(w => w.Template)
            .FirstOrDefaultAsync(w => w.Id == import.AgentWebsiteId);
        if (site == null) return null;

        // Storage was settled when the package was stored (its images are already in the library).
        // What the site decides is asked again: for a return, that its hand-over is still the newest
        // and that its articles and forms are still published and active.
        var returned = import.HandoverId.Length > 0;
        var context = returned ? await ContextAsync(db, site, 0, import.HandoverId) : BuilderImportContext.DesignerTemplate();
        var handover = returned ? await SiteHandoverService.FindAsync(db, site.Id, import.HandoverId) : null;
        var package = BuilderPackageReader.ReadStored(import.TemplateJson, context);
        if (package.Template == null) return new PlanResult(package, null, site, handover);

        var pages = await db.WebsitePages.AsNoTracking()
            .Where(p => p.AgentWebsiteId == site.Id)
            .Include(p => p.Blocks)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Title)
            .ToListAsync();

        // A picture of this package that has since been deleted from the media library would be
        // written into the site as a dead picture: said here, so the review shows it and the write refuses.
        var stored = StoredImages(import);
        var problems = new List<string>();
        var assetIds = stored.Where(i => i.MediaAssetId > 0).Select(i => i.MediaAssetId).Distinct().ToList();
        if (assetIds.Count > 0)
        {
            var present = await db.WebsiteMediaAssets.AsNoTracking()
                .Where(a => a.AgentWebsiteId == site.Id && assetIds.Contains(a.Id)).Select(a => a.Id).ToListAsync();
            var gone = stored.Where(i => i.MediaAssetId > 0 && !present.Contains(i.MediaAssetId)).Select(i => i.Ref).Distinct().ToList();
            if (gone.Count > 0)
            {
                problems.Add($"{gone.Count} of this package's pictures {(gone.Count == 1 ? "has" : "have")} been deleted from the media library since it was uploaded " +
                    $"({string.Join(", ", gone.Take(3))}{(gone.Count > 3 ? ", ..." : string.Empty)}). Drop the package and upload it again.");
            }
        }

        var urls = stored.GroupBy(i => i.Ref).ToDictionary(g => g.Key, g => g.First().Url, StringComparer.Ordinal);

        // 574: for a return, the site as it is now is read against what the hand-over recorded.
        HashSet<int>? handedOver = null;
        Dictionary<string, int>? rowBySlug = null;
        HashSet<int>? changed = null;
        // 585: for each page that is the same row it was at the hand-over, the rows of the sections it had then.
        Dictionary<int, IReadOnlySet<int>>? sectionsThen = null;
        var labels = new List<ShortenedLabel>();
        var logoChanged = false;
        // What this package could carry: a hand-over's own list, or (built from scratch) the types
        // that do not point at one adviser's content.
        IReadOnlySet<string> carried = BuilderContract.BlockTypes.Except(BuilderContract.HandoverOnlyTypes).ToHashSet(StringComparer.Ordinal);
        if (handover != null)
        {
            carried = SiteHandoverService.List<string>(handover.AllowedBlockTypesJson).ToHashSet(StringComparer.Ordinal);
            var recorded = SiteHandoverService.List<HandoverPage>(handover.PagesJson);
            var recordedIds = recorded.Select(r => r.Id).ToHashSet();
            var byId = pages.ToDictionary(r => r.Id);
            var today = SiteFingerprint.OfPages(pages);
            var parents = SiteFingerprint.ParentSlugs(pages);
            handedOver = new HashSet<int>();
            rowBySlug = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            changed = new HashSet<int>();
            sectionsThen = new Dictionary<int, IReadOnlySet<int>>();
            // A package of this hand-over already brought in (or put back) wrote every section of its
            // pages again: from then on no section can be told from one added since.
            var rewritten = await db.WebsiteBuilderImports.AsNoTracking().AnyAsync(i => i.AgentWebsiteId == site.Id && i.Id != import.Id
                && i.HandoverId == handover.HandoverId && (i.Status == WebsiteBuilderImportStatus.Applied || i.Status == WebsiteBuilderImportStatus.Restored));
            foreach (var was in recorded)
            {
                // The row the page is today: its own, or -- after a put-back, which gives every page a
                // new row -- the row now at the address it had.
                var row = byId.GetValueOrDefault(was.Id)
                    ?? pages.FirstOrDefault(r => !recordedIds.Contains(r.Id) && string.Equals(r.Slug, was.Slug, StringComparison.OrdinalIgnoreCase));
                if (row == null || !handedOver.Add(row.Id))
                {
                    // 577: a page whose menu label went shortened can come back though the site no longer
                    // has it (or its row is another record's); its own label is then the one it had.
                    if (was.SentLabel != null) labels.Add(new ShortenedLabel(was.Slug, 0, was.Label ?? string.Empty, was.SentLabel));
                    continue;
                }
                rowBySlug[was.Slug] = row.Id;
                // Only on its own row, and only while at least one of its sections then is still there:
                // a put-back, a package brought in or a page rebuilt in SuperAdmin writes the sections of
                // a page again under new rows, and then none of them could be told from one added since.
                var then = was.SectionIds();
                if (!rewritten && then.Count > 0 && row.Id == was.Id && row.Blocks.Any(b => then.Contains(b.Id))) sectionsThen[row.Id] = then;
                var said = was.Fingerprint ?? string.Empty;
                // A hand-over made before fingerprints were kept falls back on the times, sections included.
                var differs = said.Length > 0
                    ? !string.Equals(today[row.Id], said, StringComparison.Ordinal)
                    : row.Blocks.Select(x => x.UpdatedAt).Append(row.UpdatedAt).Max() > handover.IssuedAt;
                if (differs) changed.Add(row.Id);
                if (was.SentLabel != null)
                {
                    // 577: and whether its menu label is all the customer changed since. A label the
                    // builder did not change stays the site's, so then nothing of the change is replaced.
                    var onlyLabel = differs && said.Length > 0
                        && string.Equals(SiteFingerprint.OfPage(row, parents[row.Id], was.Label ?? string.Empty), said, StringComparison.Ordinal);
                    labels.Add(new ShortenedLabel(was.Slug, row.Id, was.Label ?? string.Empty, was.SentLabel, onlyLabel));
                }
            }
            logoChanged = recorded.Any(r => !string.IsNullOrEmpty(r.Fingerprint))
                && !string.Equals(handover.LogoUrl ?? string.Empty, site.LogoUrl ?? string.Empty, StringComparison.Ordinal);
        }

        var plan = SiteImportPlan.Build(package.Template, urls, site, pages, removePageIds ?? new HashSet<int>(), handedOver, keepPageIds, problems,
            rowBySlug, changed, logoChanged, carried, SiteHandoverService.HostSections(handover), keepSectionIds, labels, movedFrom, sectionsThen,
            logoAtHandover: handover?.LogoUrl);
        return new PlanResult(package, plan, site, handover);
    }

    // 581: "about-us:12,team:0" as the operator's word on package pages at a new address: the page at
    // that address of the package is the site's page on row 12; the one at "team" is a new page. Read
    // the same way by the review's address, its form and the look's address. Anything else is ignored.
    public static Dictionary<string, int> ParseMoves(IEnumerable<string?>? choices)
    {
        var moves = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var part in (choices ?? Array.Empty<string?>())
                     .SelectMany(c => (c ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            var colon = part.LastIndexOf(':');
            if (colon <= 0) continue;
            var slug = part[..colon];
            if (slug.Length > BuilderContract.MaxSlug || !BuilderContract.Slug.IsMatch(slug)) continue;
            if (!int.TryParse(part[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var rowId)) continue;
            moves.TryAdd(slug, rowId);
            // A package has at most this many pages; more would only make the review's address longer.
            if (moves.Count == BuilderContract.MaxPages) break;
        }
        return moves;
    }

    public static Dictionary<string, int> ParseMoves(string? list) => ParseMoves(new[] { list });

    // The same choices as one value for an address: "about-us:12,team:0", in the order of the addresses.
    public static string? JoinMoves(IReadOnlyDictionary<string, int> moves) =>
        moves.Count == 0 ? null : string.Join(",", moves.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => $"{m.Key}:{m.Value}"));

    // "12,15" as a set of ids: the pages to remove or to keep, as the review's address and the look's
    // address both carry them. One reading, so the two cannot come to mean different pages.
    public static HashSet<int> ParseIds(string? list) =>
        (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id > 0).ToHashSet();

    // The caller's row must be one this context saves: the kept copy of the site and the closing
    // fields ride on it. A row read without tracking would bring the package in and keep no copy.
    private static void Track(IPRODbContext db, WebsiteBuilderImport import)
    {
        if (db.Entry(import).State == EntityState.Detached) db.WebsiteBuilderImports.Attach(import);
    }

    // One piece of work on a site at a time: bringing a package in, putting one back and dropping one
    // each begin by holding the site's own row until they commit. The claim on the package's row
    // stops the same step running twice; this stops two different steps crossing on one site.
    private static Task HoldSiteAsync(IPRODbContext db, int websiteId) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentWebsites` WHERE `Id` = {websiteId} FOR UPDATE");

    // Brings the package in: the site's pages become the plan's pages. templateId, when given, also
    // switches the site to that design.
    public static async Task<ApplyResult> ApplyAsync(
        IPRODbContext db, WebsiteBuilderImport import, IReadOnlySet<int> removePageIds, int? templateId, string appliedBy, IReadOnlySet<int>? keepPageIds = null,
        string? reviewedPlan = null, IReadOnlySet<int>? keepSectionIds = null, IReadOnlyDictionary<string, int>? movedFrom = null)
    {
        Track(db, import);
        if (templateId.HasValue && !await db.WebsiteTemplates.AnyAsync(t => t.Id == templateId.Value && t.IsActive))
        {
            return ApplyResult.Failed("That design is not available.");
        }

        // One request brings a package in, whatever arrives at the same moment: the row is claimed
        // in the database (Pending becomes Applied only for the first), inside the transaction that
        // does the work, so a second click waits and then finds nothing left to claim. Leaving this
        // method any other way than by Commit gives the claim back.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await HoldSiteAsync(db, import.AgentWebsiteId);
        var claimed = await db.WebsiteBuilderImports
            .Where(i => i.Id == import.Id && i.Status == WebsiteBuilderImportStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, WebsiteBuilderImportStatus.Applied));
        if (claimed != 1) return ApplyResult.Failed("This package has already been brought in or dropped.");
        // 585: a customer's package goes in only while it is the newest they sent (two sends at once can
        // both wait), and only while nothing of its hand-over has gone in (a second package of it could
        // not be told from what the first wrote): the builder's doors refuse such a package too.
        if (import.Source == WebsiteBuilderImportSources.Customer)
        {
            if (await db.WebsiteBuilderImports.AsNoTracking().AnyAsync(i => i.AgentWebsiteId == import.AgentWebsiteId && i.Id > import.Id
                    && i.Source == WebsiteBuilderImportSources.Customer && i.Status == WebsiteBuilderImportStatus.Pending))
                return ApplyResult.Failed("The customer sent a newer version after this one. Bring that one in, or drop this one.");
            if (await db.WebsiteBuilderImports.AsNoTracking().AnyAsync(i => i.AgentWebsiteId == import.AgentWebsiteId && i.Id != import.Id
                    && i.HandoverId == import.HandoverId
                    && (i.Status == WebsiteBuilderImportStatus.Applied || i.Status == WebsiteBuilderImportStatus.Restored)))
                return ApplyResult.Failed("Changes from this same draft already went onto the website. Drop this package: the builder opens the website as it is now next time.");
        }

        var planned = await PlanAsync(db, import, removePageIds, keepPageIds, keepSectionIds, movedFrom);
        if (planned == null) return ApplyResult.Failed("The customer's website no longer exists.");
        if (planned.Plan == null) return new ApplyResult(false, planned.Package.Problems.Select(p => $"{p.Where}: {p.Message}").ToList());
        if (planned.Plan.Problems.Count > 0) return new ApplyResult(false, planned.Plan.Problems);
        var plan = planned.Plan;
        // 574: what is written is what was read. The plan is worked out again here, on the site as it
        // is at this moment; if the customer changed the site after the review was opened (a page
        // added at an address the package takes, a map added to a page about to be replaced), it is no
        // longer the plan the screen showed.
        if (reviewedPlan != null && !string.Equals(reviewedPlan, plan.Fingerprint, StringComparison.Ordinal))
        {
            // 576: a box ticked or cleared on the screen without "update the looks" lands here too,
            // so the sentence covers both; the review is shown again with what would happen now.
            return ApplyResult.Failed("What bringing it in would do is no longer what the screen showed: a choice on the screen was changed, or the site itself changed meanwhile. Nothing was changed. The review now shows what would happen: read it, then bring it in.");
        }

        // 808 (contract section 2.1): the look the adviser chose in the builder goes in with the pages, unless the
        // operator named a design on the screen (templateId), which then decides as before. The reader has already
        // held the choice to the designs offered now; it is looked up here for its own values.
        var chosen = templateId.HasValue ? null : planned.Package.Template?.Design;
        SiteDesignOffer? chosenDesign = null;
        if (chosen != null)
        {
            var catalog = await SiteDesigns.CatalogAsync(db, null);
            chosenDesign = catalog.Find(chosen.Template);
            if (chosenDesign == null) return ApplyResult.Failed("The design chosen in the builder is no longer offered. Nothing was changed.");
            // A choice that is the look the site already has (a control moved and moved back) changes nothing, and
            // the review said nothing of the look: it is "not changed". No look is then kept for putting back, so
            // what the adviser sets on My Website afterwards stays theirs.
            if (SiteDesigns.Changes(SiteDesigns.Current(planned.Site, catalog), chosen, string.Empty, string.Empty).Count == 0)
            {
                chosen = null;
                chosenDesign = null;
            }
        }

        var site = await db.AgentWebsites.FirstAsync(w => w.Id == import.AgentWebsiteId);
        var rows = await db.WebsitePages.Where(p => p.AgentWebsiteId == site.Id).Include(p => p.Blocks).ToListAsync();
        var before = SiteSnapshot.Capture(site, rows);
        // The look is kept only by a package that changes it: putting back one that did not must leave alone what the
        // adviser changed in My Website since.
        // 811 (the review of the door): and the DESIGN is the look's first part. The copy says whether this bringing-in
        // changed the design (a look chosen in the builder, or a design the operator named); only then does a
        // put-back set the design back, with the colours, font and header that went with it. Before, the design was
        // always set back and the rest only sometimes: after a later change of design on My Website, a put-back left
        // the older design wearing the newer colours and font.
        before.DesignChanged = chosen != null || (templateId.HasValue && templateId.Value != site.TemplateId);
        if (before.DesignChanged == true) before.Look = SiteSnapshot.LookSnapshot.Of(site);
        import.SnapshotJson = before.ToJson();

        var now = DateTime.UtcNow;
        var rowById = rows.ToDictionary(r => r.Id);

        // Removals first and on their own, so an address a removed page held is free before another
        // page takes it (the site's pages are unique by address).
        foreach (var gone in plan.Pages.Where(p => p.Change == PageChange.Removed))
        {
            var row = rowById[gone.Page.Id];
            db.WebsiteContentBlocks.RemoveRange(row.Blocks);
            db.WebsitePages.Remove(row);
        }
        // Parents are set once every page has its row; clearing them here keeps the delete above from
        // racing the database's own "set null".
        foreach (var live in plan.Pages.Where(p => p.Change is PageChange.Kept or PageChange.Replaced)) rowById[live.Page.Id].ParentPageId = null;
        // 581: and a replaced page whose address changes steps out of the way first. Two pages can now
        // trade addresses (the designer made About the home page, and the old home page's address is
        // where a moved page goes), and one save of both would meet the site's own "one page per address".
        foreach (var moving in plan.Pages.Where(p => p.Change == PageChange.Replaced && !string.Equals(rowById[p.Page.Id].Slug, p.Page.Slug, StringComparison.Ordinal)))
        {
            // An underscore no page address can hold (the editor and the contract allow a-z, 0-9 and "-"),
            // so the step aside can never meet a real page of the site (581 re-check).
            rowById[moving.Page.Id].Slug = $"_importing_{moving.Page.Id}";
        }
        await db.SaveChangesAsync();

        var idFor = new Dictionary<int, WebsitePage>();
        foreach (var item in plan.Pages.Where(p => p.Change != PageChange.Removed))
        {
            var after = item.Page;
            WebsitePage row;
            if (item.Change == PageChange.Added)
            {
                row = new WebsitePage { AgentWebsiteId = site.Id, CreatedAt = now };
                db.WebsitePages.Add(row);
            }
            else
            {
                row = rowById[after.Id];
            }
            idFor[after.Id] = row;

            if (item.Change == PageChange.Kept)
            {
                if (row.SortOrder != after.SortOrder || row.IsHomePage != after.IsHomePage) row.UpdatedAt = now;
                row.SortOrder = after.SortOrder;
                row.IsHomePage = after.IsHomePage;
                continue;
            }

            row.Title = after.Title;
            row.Slug = after.Slug;
            row.NavigationLabel = after.NavigationLabel;
            row.IsHomePage = after.IsHomePage;
            row.SortOrder = after.SortOrder;
            row.MetaTitle = after.MetaTitle;
            row.MetaDescription = after.MetaDescription;
            row.OldAddresses = after.OldAddresses;
            row.Language = after.Language;
            row.ShowInNavigation = after.ShowInNavigation;
            row.IsPublished = after.IsPublished;
            row.UpdatedAt = now;
            if (item.Change == PageChange.Replaced) db.WebsiteContentBlocks.RemoveRange(row.Blocks);
            foreach (var block in after.Blocks)
            {
                db.WebsiteContentBlocks.Add(new WebsiteContentBlock
                {
                    WebsitePage = row,
                    BlockType = block.BlockType,
                    Heading = block.Heading,
                    Subheading = block.Subheading,
                    Body = block.Body,
                    ImageUrl = block.ImageUrl,
                    ButtonText = block.ButtonText,
                    ButtonUrl = block.ButtonUrl,
                    SettingsJson = block.SettingsJson,
                    LayoutVariant = block.LayoutVariant,
                    SortOrder = block.SortOrder,
                    IsVisible = block.IsVisible,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
        }
        await db.SaveChangesAsync();

        foreach (var item in plan.Pages.Where(p => p.Change != PageChange.Removed))
        {
            idFor[item.Page.Id].ParentPageId = item.Page.ParentPageId.HasValue && idFor.TryGetValue(item.Page.ParentPageId.Value, out var parent)
                ? parent.Id
                : null;
        }

        site.LogoUrl = plan.LogoUrlAfter;
        if (templateId.HasValue) site.TemplateId = templateId.Value;
        if (chosen != null && chosenDesign != null) SiteDesigns.Apply(site, chosenDesign, chosen);   // 808
        site.UpdatedAt = now;
        import.Status = WebsiteBuilderImportStatus.Applied;
        import.AppliedAt = now;
        import.AppliedBy = Clip(appliedBy, 100);
        import.PreviewKey = string.Empty;
        import.PreviewKeyExpiresAt = null;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return ApplyResult.Done() with
        {
            KeptSections = plan.Pages.Sum(p => p.SectionsGoing.Count(g => g.Kept)),
            MovedPageIds = plan.Pages.Where(p => p.IsMoved).Select(p => p.Page.Id).ToList(),
            MovedWithoutOldAddress = plan.Pages.Where(p => p.IsMoved && !p.OldAddressKept).Select(p => p.Page.Id).ToList()
        };
    }

    // The newest package that went in and has not been taken back out: the only one whose "before" is
    // still the site's previous state.
    public static Task<int?> LatestAppliedIdAsync(IPRODbContext db, int websiteId) =>
        db.WebsiteBuilderImports.AsNoTracking()
            .Where(i => i.AgentWebsiteId == websiteId && i.Status == WebsiteBuilderImportStatus.Applied)
            .OrderByDescending(i => i.AppliedAt).ThenByDescending(i => i.Id)
            .Select(i => (int?)i.Id)
            .FirstOrDefaultAsync();

    // Decision 68 (2026-12-14; TODO 633, second half). The kept copy of the site a package replaced
    // (SnapshotJson) is deleted PutBackDays days after the package went on: the nightly
    // BuilderImportCopyPurgeJob empties it, and from then on the site cannot be put back in one step. The
    // package's row and the site itself stay.
    public const int PutBackDays = 90;
    public const string CopyGone = "The copy of the previous site was kept for 90 days and has been deleted, so the site can no longer be put back.";

    // The last whole day a put-back is sure to be there, for the screens that offer it. The copy goes at the
    // first nightly run (08:30 UTC, Program.cs: "30 8 * * *") after the 90 days are over, which is the small
    // hours of that date everywhere in Canada; the day before it is the last one that is whole. A plain
    // date: it is not moved to a time zone again.
    public static readonly TimeSpan NightlyPurgeAtUtc = new(8, 30, 0);

    public static DateTime PutBackLastDay(DateTime appliedAtUtc)
    {
        var over = appliedAtUtc.AddDays(PutBackDays);
        var purged = over.TimeOfDay < NightlyPurgeAtUtc ? over.Date : over.Date.AddDays(1);
        return purged.AddDays(-1);
    }

    // The package LatestAppliedIdAsync names, while its kept copy is still there: what the screens offer a
    // put-back for. (An older package's copy went earlier still, so none behind it can be put back either.)
    public static async Task<int?> PutBackableIdAsync(IPRODbContext db, int websiteId)
    {
        var latest = await LatestAppliedIdAsync(db, websiteId);
        if (latest == null) return null;
        return await db.WebsiteBuilderImports.AsNoTracking()
            .AnyAsync(i => i.Id == latest.Value && i.SnapshotJson != null && i.SnapshotJson != "") ? latest : null;
    }

    // Puts the site back as it was the moment before this package was brought in. Anything changed
    // on the site since then goes with it, so the screen asks first.
    // blob (574): when given, the pictures the package brought that nothing uses any more leave the
    // media library with it, as they do when a package is dropped.
    public static async Task<ApplyResult> RestoreAsync(IPRODbContext db, WebsiteBuilderImport import, IBlobStorageService? blob = null,
        Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        Track(db, import);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await HoldSiteAsync(db, import.AgentWebsiteId);
        var latest = await LatestAppliedIdAsync(db, import.AgentWebsiteId);
        var current = await db.WebsiteBuilderImports.AsNoTracking().Where(i => i.Id == import.Id)
            .Select(i => new { i.Status, i.SnapshotJson }).FirstOrDefaultAsync();
        if (current == null || current.Status != WebsiteBuilderImportStatus.Applied)
        {
            return ApplyResult.Failed("This package is not on the site, so there is nothing to put back.");
        }
        // Decision 68: on the site, and its kept copy was deleted after the 90 days.
        if (string.IsNullOrWhiteSpace(current.SnapshotJson)) return ApplyResult.Failed(CopyGone);
        if (latest != import.Id)
        {
            return ApplyResult.Failed("A newer package has been brought in since. Put that one back first.");
        }
        var snapshot = SiteSnapshot.FromJson(current.SnapshotJson);
        if (snapshot == null) return ApplyResult.Failed("The record of the previous site cannot be read.");
        // 584: a site started again when it had no page would be left with none.
        if (snapshot.StartedAgain != null && snapshot.Pages.Count == 0)
        {
            return ApplyResult.Failed("The website had no pages before it was started again, so putting them back would leave it empty. Nothing was changed.");
        }

        // Claimed in the database, as in ApplyAsync: of two requests to put it back, one does.
        var claimed = await db.WebsiteBuilderImports
            .Where(i => i.Id == import.Id && i.Status == WebsiteBuilderImportStatus.Applied)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, WebsiteBuilderImportStatus.Restored));
        if (claimed != 1) return ApplyResult.Failed("This package is not on the site, so there is nothing to put back.");

        var site = await db.AgentWebsites.FirstOrDefaultAsync(w => w.Id == import.AgentWebsiteId);
        if (site == null) return ApplyResult.Failed("The customer's website no longer exists.");
        var rows = await db.WebsitePages.Where(p => p.AgentWebsiteId == site.Id).Include(p => p.Blocks).ToListAsync();
        var now = DateTime.UtcNow;
        var wanted = snapshot.Pages.Select(p => p.Id).ToHashSet();
        // TODO 708: the galleries the site has at this moment all go (every section is removed or replaced below).
        // Their photos are asked about once the previous site is back: one the previous site shows too is kept.
        var galleryFilesNow = GalleryPhotos.Files(rows.SelectMany(r => r.Blocks));

        foreach (var row in rows.Where(r => !wanted.Contains(r.Id)))
        {
            db.WebsiteContentBlocks.RemoveRange(row.Blocks);
            db.WebsitePages.Remove(row);
        }
        foreach (var row in rows.Where(r => wanted.Contains(r.Id)))
        {
            row.ParentPageId = null;
            // Out of the way of every address the old pages are about to take back.
            row.Slug = $"_restoring_{row.Id}";   // 581 re-check: an address no real page can have
        }
        await db.SaveChangesAsync();

        var rowById = rows.Where(r => wanted.Contains(r.Id)).ToDictionary(r => r.Id);
        var rowFor = new Dictionary<int, WebsitePage>();
        foreach (var page in snapshot.Pages)
        {
            if (!rowById.TryGetValue(page.Id, out var row))
            {
                row = new WebsitePage { AgentWebsiteId = site.Id };
                db.WebsitePages.Add(row);
            }
            else
            {
                db.WebsiteContentBlocks.RemoveRange(row.Blocks);
            }
            rowFor[page.Id] = row;
            row.Title = page.Title;
            row.Slug = page.Slug;
            row.NavigationLabel = page.NavigationLabel;
            row.MetaTitle = page.MetaTitle;
            row.MetaDescription = page.MetaDescription;
            row.OldAddresses = page.OldAddresses;
            row.Language = page.Language;
            row.IsHomePage = page.IsHomePage;
            row.ShowInNavigation = page.ShowInNavigation;
            row.IsPublished = page.IsPublished;
            row.SortOrder = page.SortOrder;
            row.CreatedAt = page.CreatedAt;
            row.UpdatedAt = now;
            foreach (var block in page.Blocks)
            {
                db.WebsiteContentBlocks.Add(new WebsiteContentBlock
                {
                    WebsitePage = row,
                    BlockType = block.BlockType,
                    Heading = block.Heading,
                    Subheading = block.Subheading,
                    Body = block.Body,
                    ImageUrl = block.ImageUrl,
                    ButtonText = block.ButtonText,
                    ButtonUrl = block.ButtonUrl,
                    SettingsJson = block.SettingsJson,
                    LayoutVariant = block.LayoutVariant,
                    SortOrder = block.SortOrder,
                    IsVisible = block.IsVisible,
                    CreatedAt = block.CreatedAt,
                    UpdatedAt = now
                });
            }
        }
        await db.SaveChangesAsync();

        foreach (var page in snapshot.Pages)
        {
            rowFor[page.Id].ParentPageId = page.ParentPageId.HasValue && rowFor.TryGetValue(page.ParentPageId.Value, out var parent) ? parent.Id : null;
        }
        if (snapshot.StartedAgain == null)
        {
            site.LogoUrl = snapshot.LogoUrl;
            // 811: the design goes back only when that bringing-in changed it (a copy made before 811 does not say,
            // and is put back as it always was).
            if (snapshot.DesignChanged != false)
            {
                if (await db.WebsiteTemplates.AnyAsync(t => t.Id == snapshot.TemplateId)) site.TemplateId = snapshot.TemplateId;
                snapshot.Look?.PutBack(site);   // 808: the colours, font, sizes, buttons, spacing, hero and header the site had
            }
        }
        else
        {
            // 584: starting a site again changed its pages and articles only; its logo and design stay
            // as they are now, and its articles get back the state they had.
            await PutArticlesBackAsync(db, site.AgentUserId, snapshot.StartedAgain, now);
        }
        site.UpdatedAt = now;
        import.Status = WebsiteBuilderImportStatus.Restored;
        import.ClosedAt = now;
        // The site is its own record again: the kept copy has done its work, and while it stayed it
        // would keep every picture it names from ever being cleaned up (BlobReferences reads it).
        import.SnapshotJson = null;
        await db.SaveChangesAsync();
        var freed = blob == null ? new List<string>() : await ReleaseImagesAsync(db, import);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        // 683 (W09-03): every freed file asked about at once (BlobReferences.UnreferencedAsync), not one by one.
        foreach (var url in freed.Count == 0 ? freed : await BlobReferences.UnreferencedAsync(db, freed)) await blob!.DeleteAsync(url);
        // TODO 708 (decision 13): there is no undo of a put-back, so the photos of the galleries it removed go too.
        if (blob != null) await GalleryPhotos.DeleteUnusedAsync(db, blob, galleryFilesNow, logger, $"The previous site was put back (import {import.Id})");
        return ApplyResult.Done();
    }

    // 584: the articles a start-again took off the website go back on it, and those it added or
    // published for the new pack come off it (they stay among the adviser's articles). Only the
    // adviser's own rows, and only those still in the state the start-again left them in.
    private static async Task PutArticlesBackAsync(IPRODbContext db, int agentId, SiteSnapshot.StartAgainRecord started, DateTime now)
    {
        var unpublished = started.UnpublishedArticleIds;
        var added = started.AddedArticleIds.Concat(started.RepublishedArticleIds).ToList();
        if (unpublished.Count == 0 && added.Count == 0) return;
        var rows = await db.Articles.Where(a => a.AgentUserId == agentId && (unpublished.Contains(a.Id) || added.Contains(a.Id))).ToListAsync();
        foreach (var article in rows)
        {
            var publish = unpublished.Contains(article.Id);
            if (article.IsPublished == publish) continue;
            article.IsPublished = publish;
            article.UpdatedAt = now;
        }
    }

    // Drops a package that was never brought in, and takes back out of the media library the images
    // it added that nothing uses. Rows first, files second, and a file only when nothing references it
    // (the rule the page editor's own delete follows).
    public static async Task<bool> DiscardAsync(IPRODbContext db, IBlobStorageService blob, WebsiteBuilderImport import)
    {
        Track(db, import);
        var freed = new List<string>();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await HoldSiteAsync(db, import.AgentWebsiteId);
            // Claimed in the database: a "bring it in" arriving at the same moment gets the row or
            // this does, never both (dropping would delete pictures the other is about to use).
            var claimed = await db.WebsiteBuilderImports
                .Where(i => i.Id == import.Id && i.Status == WebsiteBuilderImportStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, WebsiteBuilderImportStatus.Discarded));
            if (claimed != 1) return false;

            freed = await ReleaseImagesAsync(db, import);

            import.Status = WebsiteBuilderImportStatus.Discarded;
            import.ClosedAt = DateTime.UtcNow;
            import.PreviewKey = string.Empty;
            import.PreviewKeyExpiresAt = null;
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        // A file goes only when nothing references it any more: not a page, not an article, and not
        // the kept copy of a site that another package replaced (BlobReferences reads those too).
        foreach (var url in freed.Count == 0 ? freed : await BlobReferences.UnreferencedAsync(db, freed)) await blob.DeleteAsync(url);
        return true;
    }

    // 585: drops a "See it on my site" look (status Preview), the way a waiting package is dropped: its
    // pictures leave the media library unless something still uses them. False when it is not a look.
    public static async Task<bool> DropPreviewAsync(IPRODbContext db, IBlobStorageService blob, WebsiteBuilderImport import)
    {
        Track(db, import);
        var freed = new List<string>();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await HoldSiteAsync(db, import.AgentWebsiteId);
            var claimed = await db.WebsiteBuilderImports
                .Where(i => i.Id == import.Id && i.Status == WebsiteBuilderImportStatus.Preview)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Status, WebsiteBuilderImportStatus.Discarded));
            if (claimed != 1) return false;
            freed = await ReleaseImagesAsync(db, import);
            import.Status = WebsiteBuilderImportStatus.Discarded;
            import.ClosedAt = DateTime.UtcNow;
            import.PreviewKey = string.Empty;
            import.PreviewKeyExpiresAt = null;
            // Decision 50 (2026-12-07; 683, audit 2026-11-26, W09-06): a closed look's stored copy goes at once.
            // Every "See it on my site" used to leave a whole copy of the site in this table for good, and nothing
            // reads a closed look again. The row itself (who, when, what it was) stays.
            ClearStoredCopy(import);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        foreach (var url in freed.Count == 0 ? freed : await BlobReferences.UnreferencedAsync(db, freed)) await blob.DeleteAsync(url);
        return true;
    }

    // Decision 50 (2026-12-07): what "the stored copy" of a look or a package is: its template.json and its list of
    // pictures, set back to the values of a row that holds none. Only for a row that is closed (ReleaseImagesAsync
    // has already dealt with its pictures); a waiting package and one on the site need both.
    public const string NoTemplate = "";
    public const string NoImages = "[]";
    public static void ClearStoredCopy(WebsiteBuilderImport import)
    {
        import.TemplateJson = NoTemplate;
        import.AssetMapJson = NoImages;
    }

    // 585: the looks whose hour is over, dropped (a job runs this; a new look or a send drops the old
    // ones at once). Returns how many went.
    public static async Task<int> DropStalePreviewsAsync(IPRODbContext db, IBlobStorageService blob, DateTime now)
    {
        var stale = await db.WebsiteBuilderImports
            .Where(i => i.Status == WebsiteBuilderImportStatus.Preview && (i.PreviewKeyExpiresAt == null || i.PreviewKeyExpiresAt < now))
            .ToListAsync();
        var dropped = 0;
        foreach (var import in stale)
        {
            if (await DropPreviewAsync(db, blob, import)) dropped++;
        }
        return dropped;
    }

    // The pictures this package added to the media library that nothing uses: their rows go here, and
    // the caller deletes each file afterwards if nothing references it. Used when a package is
    // dropped and when one is put back. 585: a look's own files (never rows of the media library) go
    // the same way. A picture this package added that another package of the site still links becomes
    // that package's own, so it leaves with the last of them rather than staying for ever.
    private static async Task<List<string>> ReleaseImagesAsync(IPRODbContext db, WebsiteBuilderImport import)
    {
        var freed = new List<string>();
        var site = await db.AgentWebsites.AsNoTracking().FirstOrDefaultAsync(w => w.Id == import.AgentWebsiteId);
        var mine = StoredImages(import).Where(i => i.Created).ToList();
        // Other packages of this site that link the same image (they arrived with identical bytes).
        // 683 (audit 2026-11-26, W09-02): only each one's id and picture list are read, and each list is parsed once.
        // This used to load every such package whole and tracked (its template and its kept copy of the site, a
        // whole site each) and parse each list again for every picture, inside the hold on the site's row: a site
        // published forty times read forty sites to drop one look.
        var others = (await db.WebsiteBuilderImports.AsNoTracking()
                .Where(i => i.AgentWebsiteId == import.AgentWebsiteId && i.Id != import.Id
                            && (i.Status == WebsiteBuilderImportStatus.Pending || i.Status == WebsiteBuilderImportStatus.Applied
                                || i.Status == WebsiteBuilderImportStatus.Preview))
                .OrderBy(i => i.Id)
                .Select(i => new { i.Id, i.AssetMapJson })
                .ToListAsync())
            .Select(other => new OtherPackage(other.Id, ParseStoredImages(other.AssetMapJson)))
            .ToList();
        var inherited = new List<OtherPackage>();

        foreach (var image in mine)
        {
            var heir = others.FirstOrDefault(other => other.Images.Any(i => i.Url == image.Url));
            if (heir != null)
            {
                for (var at = 0; at < heir.Images.Count; at++)
                {
                    if (heir.Images[at].Url == image.Url) heir.Images[at] = heir.Images[at] with { Created = true, MediaAssetId = image.MediaAssetId };
                }
                if (!inherited.Contains(heir)) inherited.Add(heir);
                continue;
            }
            if (site != null && string.Equals(site.LogoUrl, image.Url, StringComparison.Ordinal)) continue;
            if (await db.WebsiteContentBlocks.AnyAsync(b => b.WebsitePage.AgentWebsiteId == import.AgentWebsiteId && b.ImageUrl == image.Url)) continue;
            if (image.MediaAssetId == 0)
            {
                // A look's own file.
                freed.Add(image.Url);
                continue;
            }
            var asset = await db.WebsiteMediaAssets.FirstOrDefaultAsync(a => a.Id == image.MediaAssetId && a.AgentWebsiteId == import.AgentWebsiteId);
            if (asset == null) continue;
            db.WebsiteMediaAssets.Remove(asset);
            freed.Add(asset.BlobUrl);
        }

        // 683 (W09-02): only a package that inherits a picture is loaded, to have its list written by the caller's save.
        foreach (var heir in inherited)
        {
            var row = await db.WebsiteBuilderImports.FirstOrDefaultAsync(i => i.Id == heir.Id);
            if (row != null) row.AssetMapJson = JsonSerializer.Serialize(heir.Images);
        }
        return freed;
    }

    private sealed record OtherPackage(int Id, List<StoredImage> Images);

    private static List<StoredImage> ParseStoredImages(string? assetMapJson)
    {
        try { return JsonSerializer.Deserialize<List<StoredImage>>(assetMapJson ?? "[]") ?? new List<StoredImage>(); }
        catch (JsonException) { return new List<StoredImage>(); }
    }

    // ---- the look ----
    //
    // A SuperAdmin looks at a package on the portal's host, where they are not signed in. The link
    // carries a random key kept on the import's row for an hour; the portal shows the look only to a
    // request that names the row and carries its key. No shared secret between the two apps: the
    // database they already share is the channel.
    public static readonly TimeSpan LookLifetime = TimeSpan.FromHours(1);

    // The key for this import's look, made (or renewed) when it has none or it is about to lapse.
    public static async Task<string> LookKeyAsync(IPRODbContext db, WebsiteBuilderImport import)
    {
        var now = DateTime.UtcNow;
        if (import.PreviewKey.Length == 0 || import.PreviewKeyExpiresAt == null || import.PreviewKeyExpiresAt < now.AddMinutes(20))
        {
            import.PreviewKey = NewLookKey();
            import.PreviewKeyExpiresAt = now.Add(LookLifetime);
            await db.SaveChangesAsync();
        }
        return import.PreviewKey;
    }

    private static string NewLookKey() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public static bool LookKeyLooksRight(string? key) =>
        key is { Length: 48 } && key.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    // Only a package still waiting has a look; once it is brought in the site itself is the look.
    // 585: and a customer's "See it on my site" (status Preview), which is nothing but a look.
    public static bool LookIsOpen(WebsiteBuilderImport import, string? key, DateTime utcNow) =>
        (import.Status == WebsiteBuilderImportStatus.Pending || import.Status == WebsiteBuilderImportStatus.Preview)
        && LookKeyLooksRight(key)
        && import.PreviewKey.Length == key!.Length
        && import.PreviewKeyExpiresAt.HasValue && import.PreviewKeyExpiresAt.Value >= utcNow
        && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(import.PreviewKey), System.Text.Encoding.ASCII.GetBytes(key));

    private static string Clip(string? value, int length)
    {
        value = value?.Trim() ?? string.Empty;
        return value.Length <= length ? value : value[..length];
    }
}

// The whole site as it was before a package went in: enough to put every page, section and the logo
// back. Kept as JSON on the import's row.
public sealed class SiteSnapshot
{
    public string LogoUrl { get; set; } = string.Empty;
    public int TemplateId { get; set; }
    public List<PageSnapshot> Pages { get; set; } = new();
    // 584: set when the site was started again from a starter pack (SiteStartAgainService) rather than
    // changed by a package; absent from every Template Builder snapshot.
    public StartAgainRecord? StartedAgain { get; set; }
    // 808: the look the site had, kept only when the package changed it (contract section 2.1). Absent from every
    // other copy, and from every copy made before 808: putting such a one back leaves the look as it is.
    public LookSnapshot? Look { get; set; }
    // 811: whether the bringing-in this copy was made for changed the site's design. Null in a copy made before 811.
    public bool? DesignChanged { get; set; }

    public sealed class LookSnapshot
    {
        public string ThemeColor { get; set; } = string.Empty;
        public string FontFamilyOverride { get; set; } = string.Empty;
        public int HeadingFontSizeOverride { get; set; }
        public int BodyFontSizeOverride { get; set; }
        public string BackgroundColorOverride { get; set; } = string.Empty;
        public string ButtonStyleOverride { get; set; } = string.Empty;
        public string SectionSpacingOverride { get; set; } = string.Empty;
        public string HeroStyleOverride { get; set; } = string.Empty;
        public string HeaderStyle { get; set; } = string.Empty;
        public string LogoPosition { get; set; } = string.Empty;
        public string LogoSize { get; set; } = string.Empty;

        public static LookSnapshot Of(AgentWebsite site)
        {
            var header = WebsiteHeaderSettings.FromJson(site.HeaderSettingsJson);
            return new LookSnapshot
            {
                ThemeColor = site.ThemeColor ?? string.Empty,
                FontFamilyOverride = site.FontFamilyOverride ?? string.Empty,
                HeadingFontSizeOverride = site.HeadingFontSizeOverride,
                BodyFontSizeOverride = site.BodyFontSizeOverride,
                BackgroundColorOverride = site.BackgroundColorOverride ?? string.Empty,
                ButtonStyleOverride = site.ButtonStyleOverride ?? string.Empty,
                SectionSpacingOverride = site.SectionSpacingOverride ?? string.Empty,
                HeroStyleOverride = site.HeroStyleOverride ?? string.Empty,
                HeaderStyle = header.Style,
                LogoPosition = header.LogoPosition,
                LogoSize = header.LogoSize
            };
        }

        // The design itself (TemplateId) is put back by the caller, which checks that it still exists. Of the header's
        // settings only the three a design choice touches go back: its links, announcement bar and pop-up, which the
        // adviser may have changed since, stay as they are now.
        public void PutBack(AgentWebsite site)
        {
            if (ThemeColor.Length > 0) site.ThemeColor = ThemeColor;
            site.FontFamilyOverride = FontFamilyOverride;
            site.HeadingFontSizeOverride = HeadingFontSizeOverride;
            site.BodyFontSizeOverride = BodyFontSizeOverride;
            site.BackgroundColorOverride = BackgroundColorOverride;
            site.ButtonStyleOverride = ButtonStyleOverride;
            site.SectionSpacingOverride = SectionSpacingOverride;
            site.HeroStyleOverride = HeroStyleOverride;
            if (HeaderStyle.Length == 0) return;
            var header = WebsiteHeaderSettings.FromJson(site.HeaderSettingsJson);
            if (header.Style == HeaderStyle && header.LogoPosition == LogoPosition && header.LogoSize == LogoSize) return;
            header.Style = HeaderStyle;
            header.LogoPosition = LogoPosition;
            header.LogoSize = LogoSize;
            site.HeaderSettingsJson = header.ToJson();
        }
    }
    // TODO 708: written true by every copy made from 708 on. When such a copy is deleted after its 90 days, the
    // photos of the galleries it names go with it unless something still uses them (GalleryPhotos). Absent
    // (false) on every copy made before: the photos of those stay in storage (decision 13 applies from the day
    // it is built; TODO 705).
    public bool GalleryPhotosGoWithIt { get; set; }

    public sealed class StartAgainRecord
    {
        public string BusinessType { get; set; } = string.Empty;
        // The adviser's articles it took off the website (another pack's), those it added, and those it
        // already had that it published because the new pages show them.
        public List<int> UnpublishedArticleIds { get; set; } = new();
        public List<int> AddedArticleIds { get; set; } = new();
        public List<int> RepublishedArticleIds { get; set; } = new();
        // The forms it added (the meeting form); they stay among the adviser's forms.
        public List<int> AddedFormIds { get; set; } = new();
        // What the confirm screen showed (SiteStartAgainService.Plan.Fingerprint), so a second press of
        // the same screen is known for what it is.
        public string ReviewedPlan { get; set; } = string.Empty;
    }

    public sealed class PageSnapshot
    {
        public int Id { get; set; }
        public int? ParentPageId { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Slug { get; set; } = string.Empty;
        public string NavigationLabel { get; set; } = string.Empty;
        public string MetaTitle { get; set; } = string.Empty;
        public string MetaDescription { get; set; } = string.Empty;
        public string OldAddresses { get; set; } = string.Empty;
        // 578: a page's own language. Absent from snapshots taken before 578, which read as "the website's".
        public string Language { get; set; } = string.Empty;
        public bool IsHomePage { get; set; }
        public bool ShowInNavigation { get; set; }
        public bool IsPublished { get; set; }
        public int SortOrder { get; set; }
        public DateTime CreatedAt { get; set; }
        public List<BlockSnapshot> Blocks { get; set; } = new();
    }

    public sealed class BlockSnapshot
    {
        public string BlockType { get; set; } = string.Empty;
        public string Heading { get; set; } = string.Empty;
        public string Subheading { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public string ImageUrl { get; set; } = string.Empty;
        public string ButtonText { get; set; } = string.Empty;
        public string ButtonUrl { get; set; } = string.Empty;
        public string SettingsJson { get; set; } = "{}";
        public string LayoutVariant { get; set; } = string.Empty;
        public int SortOrder { get; set; }
        public bool IsVisible { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public static SiteSnapshot Capture(AgentWebsite site, IEnumerable<WebsitePage> pages) => new()
    {
        LogoUrl = site.LogoUrl ?? string.Empty,
        TemplateId = site.TemplateId,
        GalleryPhotosGoWithIt = true,
        Pages = pages.OrderBy(p => p.SortOrder).ThenBy(p => p.Id).Select(p => new PageSnapshot
        {
            Id = p.Id,
            ParentPageId = p.ParentPageId,
            Title = p.Title,
            Slug = p.Slug,
            NavigationLabel = p.NavigationLabel,
            MetaTitle = p.MetaTitle,
            MetaDescription = p.MetaDescription,
            OldAddresses = p.OldAddresses,
            Language = p.Language,
            IsHomePage = p.IsHomePage,
            ShowInNavigation = p.ShowInNavigation,
            IsPublished = p.IsPublished,
            SortOrder = p.SortOrder,
            CreatedAt = p.CreatedAt,
            Blocks = p.Blocks.OrderBy(b => b.SortOrder).ThenBy(b => b.Id).Select(b => new BlockSnapshot
            {
                BlockType = b.BlockType,
                Heading = b.Heading,
                Subheading = b.Subheading,
                Body = b.Body,
                ImageUrl = b.ImageUrl,
                ButtonText = b.ButtonText,
                ButtonUrl = b.ButtonUrl,
                SettingsJson = b.SettingsJson,
                LayoutVariant = b.LayoutVariant,
                SortOrder = b.SortOrder,
                IsVisible = b.IsVisible,
                CreatedAt = b.CreatedAt
            }).ToList()
        }).ToList()
    };

    // Addresses are written as they are (574): the default writer turns an accent, an apostrophe or
    // an ampersand into an escape, and the "is this file still used?" check looks for the address as
    // text. A picture called "Bob's office.png" was not protected by the copy that named it.
    public string ToJson() => JsonSerializer.Serialize(this, SiteHandoverService.AddressesAsWritten);

    public static SiteSnapshot? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<SiteSnapshot>(json); }
        catch (JsonException) { return null; }
    }
}
