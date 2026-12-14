using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Business.SiteImport;

// TODO 708 (found 2026-12-01 by the review of W08-09; decision 13: deleting a gallery deletes its photos). The page
// editor's two delete doors do that since batch 12 (WebsitePagesController.DeleteGalleryFilesAsync). Three other
// doors remove a gallery too and left its photos in public storage:
//   - SuperAdmin's Rebuild Request Meeting replaces every section of that page. No undo: the photos go at once.
//   - A Template Builder package brought in, and "Start the website again". Both keep the site as it was
//     (SiteSnapshot) so it can be put back, and that copy names the photos: they stay while it does. They go when
//     the copy goes, 90 days on (decision 68, BuilderImportCopyPurgeJob), and only for a copy made by this code
//     (SiteSnapshot.GalleryPhotosGoWithIt). A copy made before it says nothing, and its photos stay: decision 13
//     applies from the day it is built, and clearing up earlier leftovers needs the owner's word (TODO 705).
//   - Putting the previous site back removes the galleries the site had at that moment. No undo of that either.
//
// The rules are the page editor's: asked AFTER the rows (or the copy) are gone, so the gallery itself no longer
// counts; a file anything still names is KEPT (BlobReferences looks across the whole platform); a file storage
// did not confirm deleting is logged at Error with its address, because no row names it any more.
// One rule more, on the safe side: only files in the gallery's own container are ever deleted here. A gallery a
// builder package brought shows pictures of the media library, which has its own delete.
public static class GalleryPhotos
{
    public const string Container = "/website-gallery/";

    public sealed record Outcome(int Asked, int Deleted, int StillUsed, IReadOnlyList<string> NotDeleted);

    // The stored files of the galleries in these sections' settings: each photo's full view and its small copy,
    // each once.
    public static List<string> Files(IEnumerable<string?> gallerySettingsJsons) =>
        gallerySettingsJsons
            .SelectMany(json => WebsiteGallerySettings.FromJson(json).Images ?? new List<WebsiteGalleryImage>())
            .Where(image => image != null)
            .SelectMany(image => new[] { image.Url, image.ThumbUrl })
            .Where(file => !string.IsNullOrWhiteSpace(file) && file.Contains(Container, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList()!;

    public static List<string> Files(IEnumerable<WebsiteContentBlock> sections) =>
        Files(sections.Where(b => b.BlockType == WebsiteBlockTypes.Gallery).Select(b => b.SettingsJson));

    // The galleries of a kept copy of a site, when the copy was made by code that deletes them with it.
    public static List<string> Files(SiteSnapshot? copy) =>
        copy is not { GalleryPhotosGoWithIt: true }
            ? new List<string>()
            : Files(copy.Pages.SelectMany(p => p.Blocks).Where(b => b.BlockType == WebsiteBlockTypes.Gallery).Select(b => b.SettingsJson));

    // Deletes those of the files nothing names any more. Never throws: what went wrong is logged and counted.
    public static async Task<Outcome> DeleteUnusedAsync(IPRODbContext db, IBlobStorageService blob, IReadOnlyCollection<string> files, ILogger? logger, string why)
    {
        if (files.Count == 0) return new Outcome(0, 0, 0, Array.Empty<string>());
        IReadOnlyList<string> unused;
        try
        {
            unused = await BlobReferences.UnreferencedAsync(db, files);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "{Why}: whether its {Count} gallery files are still used could not be checked, so none was deleted. Files: {Files}",
                why, files.Count, string.Join(" ", files));
            return new Outcome(files.Count, 0, 0, files.ToList());
        }

        var notDeleted = new List<string>();
        var deleted = 0;
        foreach (var file in unused)
        {
            try
            {
                // False is "not confirmed": already gone, or storage refused or failed (it answers false for both).
                if (await blob.DeleteAsync(file)) deleted++;
                else notDeleted.Add(file);
            }
            catch (Exception ex)
            {
                notDeleted.Add(file);
                logger?.LogError(ex, "Deleting gallery file {File} failed", file);
            }
        }
        if (notDeleted.Count > 0)
        {
            logger?.LogError("{Why}: storage did not confirm deleting {Count} of its gallery files (a failure, or already gone) and no row names them any more. Files: {Files}",
                why, notDeleted.Count, string.Join(" ", notDeleted));
        }
        return new Outcome(files.Count, deleted, files.Count - unused.Count, notDeleted);
    }
}
