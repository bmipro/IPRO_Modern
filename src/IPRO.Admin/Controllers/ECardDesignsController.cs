using System.Security.Claims;
using System.Text.RegularExpressions;
using IPRO.Admin.Infrastructure;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IPRO.Admin.Controllers;

// SuperAdmin management for the e-card artwork library. Modelled on NewsletterTemplatesController
// -- same list/edit/deactivate/restore shape -- with artwork upload on top.
//
// Deliberately no hard Delete action, unlike Newsletter Templates: every sent e-card resolves its
// thumbnail and layout through the design Key, so deleting one would blank the artwork on all of
// that agent's history. Deactivate is the only way to take a design out of circulation.
[Authorize(Policy = "SuperAdmin")]
public class ECardDesignsController : Controller
{
    private const string ArtworkContainer = "ecard-art";

    private readonly IPRODbContext _db;
    private readonly IServiceProvider _services;
    private readonly IAdminAuditLogService _auditLog;
    private readonly IConfiguration _configuration;

    // Blob storage is resolved lazily rather than injected. Its client throws on construction when
    // the storage connection string isn't configured, and that would take down this whole screen --
    // including listing and retiring designs, which need no storage at all. Resolving it only on
    // the upload path keeps the page usable and turns a misconfiguration into a clear message.
    public ECardDesignsController(IPRODbContext db, IServiceProvider services,
        IAdminAuditLogService auditLog, IConfiguration configuration)
    {
        _db = db;
        _services = services;
        _auditLog = auditLog;
        _configuration = configuration;
    }

    // Seeded artwork lives in IPRO.Web's wwwroot, so admin thumbnails have to point at the web
    // app's host. Resolving against admin's own host is what left every thumbnail blank.
    private string WebBaseUrl => WebAppUrlHelper.GetWebAppBaseUrl(_configuration);

    private int CurrentAdminId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
    private string CurrentAdminUsername => User.Identity?.Name ?? "unknown";

    public async Task<IActionResult> Index()
    {
        var designs = await _db.ECardDesigns.AsNoTracking()
            .OrderBy(d => d.SortOrder).ThenBy(d => d.Id)
            .ToListAsync();
        ViewBag.WebBaseUrl = WebBaseUrl;
        ViewBag.ActiveCount = designs.Count(d => d.IsActive);
        return View(designs);
    }

    public IActionResult Create()
    {
        ViewBag.WebBaseUrl = WebBaseUrl;
        return View("Edit", new ECardDesign { IsActive = true, Kind = ECardArtKinds.Image, IsDark = true, SortOrder = 100 });
    }

    public async Task<IActionResult> Edit(int id)
    {
        var design = await _db.ECardDesigns.FirstOrDefaultAsync(d => d.Id == id);
        if (design == null) return NotFound();
        ViewBag.WebBaseUrl = WebBaseUrl;
        return View(design);
    }

    [HttpPost, ValidateAntiForgeryToken]
    [RequestSizeLimit(12 * 1024 * 1024)]
    public async Task<IActionResult> Edit(ECardDesign model, IFormFile? artwork)
    {
        model.Name = model.Name?.Trim() ?? string.Empty;
        model.Occasion = model.Occasion?.Trim() ?? string.Empty;
        model.DefaultHeaderText = model.DefaultHeaderText?.Trim() ?? string.Empty;
        model.DefaultMessage = model.DefaultMessage?.Trim() ?? string.Empty;
        model.Accent = model.Accent?.Trim() ?? string.Empty;
        model.Emoji = model.Emoji?.Trim() ?? string.Empty;
        // 683 (A03-03): "Permanent", the screen says under the Key box, and the box could be changed: every card
        // already scheduled with the old key then failed ("references unknown design"), and sent cards lost their
        // name and picture in the history. An emptied box did it too, by making the key again from the name. A
        // saved design keeps the key it has; only a new one gets a key from the form.
        if (model.Id != 0)
        {
            var storedKey = await _db.ECardDesigns.Where(d => d.Id == model.Id).Select(d => d.Key).FirstOrDefaultAsync();
            if (storedKey == null) return NotFound();
            model.Key = storedKey;
            ModelState.Remove(nameof(model.Key));
        }
        else
        {
            model.Key = NormaliseKey(model.Key, model.Occasion, model.Name);
        }
        if (!ECardArtKinds.All.Contains(model.Kind)) model.Kind = ECardArtKinds.Image;
        // 546: a Simple card has no picture to hold any words.
        if (!ECardGreetingStyles.All.Contains(model.GreetingStyle) || model.Kind != ECardArtKinds.Image)
            model.GreetingStyle = ECardGreetingStyles.Below;

        if (string.IsNullOrWhiteSpace(model.Name))
            ModelState.AddModelError(nameof(model.Name), "Design name is required.");
        if (string.IsNullOrWhiteSpace(model.Occasion))
            ModelState.AddModelError(nameof(model.Occasion), "Occasion is required — it groups the design in the agent's picker.");
        if (string.IsNullOrWhiteSpace(model.Key))
            ModelState.AddModelError(nameof(model.Key), "Key is required.");

        var isNew = model.Id == 0;

        // The key is the join between a sent e-card and its artwork, so a collision would make an
        // old card start rendering someone else's design.
        var keyTaken = await _db.ECardDesigns.AnyAsync(d => d.Key == model.Key && d.Id != model.Id);
        if (keyTaken)
            ModelState.AddModelError(nameof(model.Key), "Another design already uses that key.");

        if (model.Kind == ECardArtKinds.Generated)
        {
            if (!Regex.IsMatch(model.Accent, "^#[0-9a-fA-F]{6}$"))
                ModelState.AddModelError(nameof(model.Accent), "Enter a colour as a six-digit hex value, e.g. #1e3a8a.");
            if (string.IsNullOrWhiteSpace(model.Emoji))
                ModelState.AddModelError(nameof(model.Emoji), "Pick an emoji for the card face.");
        }

        // 683 (audit 2026-11-26, A03-15): a value longer than its column failed the save with an error page; the
        // form now says which field is too long (shown in the form's summary, which lists form-wide messages).
        foreach (var problem in ContentFieldLimits.Problems(
                     ("Occasion", model.Occasion, 80), ("Design name", model.Name, 120), ("Default header", model.DefaultHeaderText, 200),
                     ("Default message", model.DefaultMessage, 600), ("Colour", model.Accent, 20), ("Emoji", model.Emoji, 20)))
            ModelState.AddModelError(string.Empty, problem);

        string? uploadedUrl = null;
        int uploadedWidth = 0, uploadedHeight = 0;
        if (artwork is { Length: > 0 })
        {
            var (ok, error, url) = await TryUploadArtworkAsync(artwork);
            if (!ok) ModelState.AddModelError("artwork", error!);
            else
            {
                uploadedUrl = url;
                // 683 (audit 2026-11-26, A03-18): the size came only from hidden fields the page's script fills once
                // the picture shows; submitted before that (or with the script failing) a new picture kept the old
                // size, or 0 x 0. The size is now read from the file itself; the form's numbers are used only for a
                // file whose header cannot be read.
                (uploadedWidth, uploadedHeight) = await ArtworkSizeAsync(artwork, model.Width, model.Height);
            }
        }
        // 631: a new design's picture is the one uploaded here; the form has no picture address to type.
        else if (model.Kind == ECardArtKinds.Image && (isNew || string.IsNullOrWhiteSpace(model.ImageUrl)))
        {
            ModelState.AddModelError("artwork", "Upload the card artwork.");
        }

        if (!ModelState.IsValid) { ViewBag.WebBaseUrl = WebBaseUrl; return View(model); }

        var changes = new List<string>();
        if (isNew)
        {
            if (model.SendAfterUnsubscribe) changes.Add("sends to unsubscribed clients: ON");
            // 631: the new design is the fields the form shows, nothing else the request names.
            var now = DateTime.UtcNow;
            _db.ECardDesigns.Add(new ECardDesign
            {
                Key = model.Key,
                Occasion = model.Occasion,
                Name = model.Name,
                Kind = model.Kind,
                DefaultHeaderText = model.DefaultHeaderText,
                DefaultMessage = model.DefaultMessage,
                ImageUrl = uploadedUrl ?? string.Empty,
                Width = uploadedUrl != null ? uploadedWidth : 0,
                Height = uploadedUrl != null ? uploadedHeight : 0,
                Accent = model.Accent,
                Emoji = model.Emoji,
                IsDark = model.IsDark,
                IsActive = model.IsActive,
                SendAfterUnsubscribe = model.SendAfterUnsubscribe,
                GreetingStyle = model.GreetingStyle,
                SortOrder = model.SortOrder,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        else
        {
            var existing = await _db.ECardDesigns.FirstOrDefaultAsync(d => d.Id == model.Id);
            if (existing == null) return NotFound();

            // 683 (audit 2026-11-26, A03-16): the audit entry said only "updated", so turning on sends to unsubscribed
            // clients (a consent question under CASL) left no record of who did it or when. The switches that
            // change who receives a design are now named in the entry, before and after.
            if (existing.SendAfterUnsubscribe != model.SendAfterUnsubscribe)
                changes.Add($"sends to unsubscribed clients: {OnOff(existing.SendAfterUnsubscribe)} -> {OnOff(model.SendAfterUnsubscribe)}");
            if (existing.IsActive != model.IsActive)
                changes.Add($"offered to advisers: {OnOff(existing.IsActive)} -> {OnOff(model.IsActive)}");

            existing.Occasion = model.Occasion;
            existing.Name = model.Name;
            existing.Kind = model.Kind;
            existing.DefaultHeaderText = model.DefaultHeaderText;
            existing.DefaultMessage = model.DefaultMessage;
            existing.Accent = model.Accent;
            existing.Emoji = model.Emoji;
            existing.IsDark = model.IsDark;
            existing.IsActive = model.IsActive;
            existing.SendAfterUnsubscribe = model.SendAfterUnsubscribe;
            existing.GreetingStyle = model.GreetingStyle;
            existing.SortOrder = model.SortOrder;
            if (uploadedUrl != null)
            {
                existing.ImageUrl = uploadedUrl;
                existing.Width = uploadedWidth;
                existing.Height = uploadedHeight;
            }
            existing.UpdatedAt = DateTime.UtcNow;
        }

        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername,
            isNew ? "ECardDesignCreate" : "ECardDesignEdit",
            $"E-card design '{model.Name}' ({model.Key}) {(isNew ? "created" : "updated")}" +
            (changes.Count > 0 ? "; " + string.Join("; ", changes) : string.Empty));
        TempData["Success"] = "E-card design saved.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Deactivate(int id) => await SetActiveAsync(id, false);

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Restore(int id) => await SetActiveAsync(id, true);

    private async Task<IActionResult> SetActiveAsync(int id, bool active)
    {
        var design = await _db.ECardDesigns.FirstOrDefaultAsync(d => d.Id == id);
        if (design == null) return NotFound();

        design.IsActive = active;
        design.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername,
            active ? "ECardDesignRestore" : "ECardDesignDeactivate",
            $"E-card design '{design.Name}' {(active ? "restored" : "deactivated")}");
        TempData["Success"] = active
            ? $"{design.Name} is available to agents again."
            : $"{design.Name} is no longer offered to agents. Cards already sent with it are unaffected.";
        return RedirectToAction(nameof(Index));
    }

    // Delegates to the one image-upload path every SuperAdmin screen shares. This screen used to
    // carry its own copy of the extension/content-type/magic-byte checks; Starter Content needed the
    // same thing on 2026-08-15, so the logic moved to AdminImageUpload and this call replaced the
    // copy rather than a second one being made.
    private async Task<(bool Ok, string? Error, string? Url)> TryUploadArtworkAsync(IFormFile file)
    {
        var result = await AdminImageUpload.TryUploadAsync(file, _services, ArtworkContainer, "design");
        return (result.Ok, result.Error, result.Url);
    }

    // 683 (audit 2026-11-26, A03-18): the picture's width and height from its own header (the importer's reader,
    // no decoding); the form's numbers only when the header cannot be read. The file is at most 8 MB
    // (AdminImageUpload refused anything larger before this runs).
    private static async Task<(int Width, int Height)> ArtworkSizeAsync(IFormFile file, int postedWidth, int postedHeight)
    {
        await using var stream = file.OpenReadStream();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        var bytes = buffer.ToArray();
        var kind = UploadedPicture.Of(bytes.AsSpan(0, Math.Min(bytes.Length, UploadedPicture.HeaderLength)));
        if (kind != null && IPRO.Business.SiteImport.ImageDimensions.TryRead(bytes, kind.Extension, out var width, out var height) && width > 0 && height > 0)
            return ChooseArtworkSize(width, height, postedWidth, postedHeight);
        return (Math.Max(0, postedWidth), Math.Max(0, postedHeight));
    }

    // A phone photo's header can hold the sensor's size while its orientation tag tells viewers to turn it. When the
    // form's numbers are exactly the header's, swapped, the browser has already turned it: those are the size people see.
    internal static (int Width, int Height) ChooseArtworkSize(int headerWidth, int headerHeight, int postedWidth, int postedHeight) =>
        postedWidth > 0 && postedHeight > 0 && headerWidth != headerHeight
            && postedWidth == headerHeight && postedHeight == headerWidth
            ? (postedWidth, postedHeight)
            : (headerWidth, headerHeight);

    private static string OnOff(bool value) => value ? "ON" : "OFF";

    // Keys are URL-ish and stable. If the admin didn't type one, derive it from occasion + name.
    private static string NormaliseKey(string? key, string occasion, string name)
    {
        var source = string.IsNullOrWhiteSpace(key) ? $"{occasion} {name}" : key;
        var slug = Regex.Replace(source.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length > 80 ? slug[..80] : slug;
    }
}
