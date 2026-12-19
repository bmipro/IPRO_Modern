using System.Security.Claims;
using IPRO.Admin.Infrastructure;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Admin.Controllers;

// 780 (2026-12-19; the owner, decision 73: "make it easy so we could upload a picture from superadmin and it will
// appear for all agents"). The stock-picture library every adviser chooses from. SuperAdmin only, like Starter
// Content: a picture added here is offered on every account at once.
//
// There is no delete. A picture an adviser has put in a newsletter or on a page is shown from the library's own file,
// so removing the file would blank it in mail already delivered; Hide takes it off the choosers and breaks nothing.
[Authorize(Policy = "SuperAdmin")]
public class StockPicturesController : Controller
{
    public const int MostFilesAtOnce = 20;
    // Kept with Starter Content's artwork: the same kind of file (shared imagery, public by design), and the
    // container the storage service already knows.
    private const string Container = "starter-content";

    private readonly IPRODbContext _db;
    private readonly IAdminAuditLogService _auditLog;
    private readonly IServiceProvider _services;
    private readonly IConfiguration _configuration;

    public StockPicturesController(IPRODbContext db, IAdminAuditLogService auditLog, IServiceProvider services, IConfiguration configuration)
    {
        _configuration = configuration;
        _db = db;
        _auditLog = auditLog;
        _services = services;
    }

    private int CurrentAdminId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
    private string CurrentAdminUsername => User.Identity?.Name ?? "unknown";

    public async Task<IActionResult> Index()
    {
        var pictures = await _db.StockPictures.AsNoTracking()
            .OrderBy(p => p.Category).ThenBy(p => p.Name).ThenBy(p => p.Id)
            .ToListAsync();
        // The pictures that came with iPro are the portal's files; the list shows them from there.
        ViewData["PortalBaseUrl"] = WebAppUrlHelper.GetWebAppBaseUrl(_configuration);
        return View(pictures);
    }

    [HttpPost, ValidateAntiForgeryToken]
    [RequestSizeLimit(MostFilesAtOnce * AdminImageUpload.MaxBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = MostFilesAtOnce * AdminImageUpload.MaxBytes + 1024 * 1024)]
    public async Task<IActionResult> Upload(List<IFormFile>? pictures, string? category, string? source)
    {
        var group = Clean(category, StockPicture.CategoryMax);
        var from = Clean(source, StockPicture.SourceMax);
        var files = (pictures ?? new List<IFormFile>()).Where(f => f != null && f.Length > 0).ToList();

        if (files.Count == 0) return Refuse("Choose at least one picture to upload.");
        if (files.Count > MostFilesAtOnce) return Refuse($"Upload {MostFilesAtOnce} pictures at most in one go.");
        if (group.Length == 0) return Refuse("Give the group these pictures belong to, such as Business or Family and lifestyle.");
        // Decision 61: nothing joins the library without a known source and licence.
        if (from.Length == 0) return Refuse("Say where these pictures came from and under which licence, for example \"Unsplash free licence\" or \"Our own photograph\".");

        IBlobStorageService blobs;
        try
        {
            blobs = _services.GetRequiredService<IBlobStorageService>();
        }
        catch (Exception)
        {
            return Refuse("Image storage isn't configured for the admin app. Set the Azure__StorageConnectionString and Azure__StorageAccountName app settings on ipro-prod-admin, then try again.");
        }

        var added = new List<string>();
        var refused = new List<string>();
        foreach (var file in files)
        {
            var label = Path.GetFileName(file.FileName ?? "picture");
            if (file.Length > AdminImageUpload.MaxBytes) { refused.Add($"{label}: larger than 8 MB."); continue; }

            byte[] bytes;
            await using (var stream = file.OpenReadStream())
            using (var copy = new MemoryStream())
            {
                await stream.CopyToAsync(copy);
                bytes = copy.ToArray();
            }
            if (UploadedPicture.Of(bytes.AsSpan(0, Math.Min(bytes.Length, 16))) == null)
            {
                refused.Add($"{label}: {UploadedPicture.Refusal(bytes.AsSpan(0, Math.Min(bytes.Length, 16)))}");
                continue;
            }

            var (made, problem) = StockPictureRenditions.Make(bytes);
            if (made == null) { refused.Add($"{label}: {problem}"); continue; }

            string url, stripUrl;
            try
            {
                var stem = Path.GetFileNameWithoutExtension(label);
                using (var full = new MemoryStream(made.Full))
                    url = await blobs.UploadAsync(full, $"stock-{stem}.jpg", Container, "image/jpeg", isPrivate: false);
                using (var strip = new MemoryStream(made.Strip))
                    stripUrl = await blobs.UploadAsync(strip, $"stock-banner-{stem}.jpg", Container, "image/jpeg", isPrivate: false);
            }
            catch (Exception ex)
            {
                refused.Add($"{label}: could not be saved to storage ({ex.Message}).");
                continue;
            }

            _db.StockPictures.Add(new StockPicture
            {
                Url = url, BannerUrl = stripUrl, Name = NameFrom(label), Category = group, Source = from,
                CreatedAt = DateTime.UtcNow, AddedBy = Clean(CurrentAdminUsername, 100)
            });
            await _db.SaveChangesAsync();
            added.Add(label);
        }

        if (added.Count > 0)
        {
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "StockPictureUpload",
                $"Added {added.Count} stock picture(s) to group '{group}': {string.Join(", ", added)}");
            TempData["Success"] = added.Count == 1
                ? "1 picture added. Every adviser can choose it now."
                : $"{added.Count} pictures added. Every adviser can choose them now.";
        }
        if (refused.Count > 0) TempData["Error"] = "Not added: " + string.Join(" ", refused);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(int id, string? name, string? category, string? source)
    {
        var picture = await _db.StockPictures.FirstOrDefaultAsync(p => p.Id == id);
        if (picture == null) return NotFound();

        var newName = Clean(name, StockPicture.NameMax);
        var group = Clean(category, StockPicture.CategoryMax);
        var from = Clean(source, StockPicture.SourceMax);
        if (newName.Length == 0 || group.Length == 0 || from.Length == 0)
            return Refuse("A picture needs a name, a group and a source.");

        picture.Name = newName;
        picture.Category = group;
        picture.Source = from;
        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "StockPictureEdit", $"Edited stock picture id {id} ('{newName}', group '{group}')");
        TempData["Success"] = $"\"{newName}\" saved.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetHidden(int id, bool hidden)
    {
        var picture = await _db.StockPictures.FirstOrDefaultAsync(p => p.Id == id);
        if (picture == null) return NotFound();

        picture.IsHidden = hidden;
        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, hidden ? "StockPictureHide" : "StockPictureShow", $"Stock picture id {id} ('{picture.Name}')");
        TempData["Success"] = hidden
            ? $"\"{picture.Name}\" is hidden. Advisers are no longer offered it; newsletters and pages that already use it keep it."
            : $"\"{picture.Name}\" is offered to advisers again.";
        return RedirectToAction(nameof(Index));
    }

    private IActionResult Refuse(string why)
    {
        TempData["Error"] = why;
        return RedirectToAction(nameof(Index));
    }

    private static string Clean(string? text, int max)
    {
        var clean = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length <= max ? clean : clean[..max].TrimEnd();
    }

    // "toronto-skyline_2.JPG" is offered as "Toronto skyline 2"; the SuperAdmin can change it on the list.
    public static string NameFrom(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName ?? string.Empty).Replace('-', ' ').Replace('_', ' ');
        var name = Clean(stem, StockPicture.NameMax);
        if (name.Length == 0) return "Picture";
        return char.ToUpperInvariant(name[0]) + name[1..];
    }
}
