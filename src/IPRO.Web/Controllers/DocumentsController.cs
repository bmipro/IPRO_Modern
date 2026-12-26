using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class DocumentsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IBlobStorageService _blob;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public DocumentsController(IPRODbContext db, IPackageEntitlementService entitlements, IBlobStorageService blob)
    {
        _db = db;
        _entitlements = entitlements;
        _blob = blob;
    }

    public async Task<IActionResult> Index(string? search, string? category)
    {
        ViewBag.AgentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);   // 639: the dates on the page
        var query = _db.AgentDocuments.Where(d => d.AgentUserId == AgentId);

        if (!string.IsNullOrWhiteSpace(search))
        {
            search = search.Trim();
            query = query.Where(d => d.FileName.Contains(search));
        }
        if (!string.IsNullOrWhiteSpace(category))
        {
            query = query.Where(d => d.Category == category);
        }

        var documents = await query.OrderByDescending(d => d.UploadedAt).ToListAsync();
        await FileScans.RefreshAsync(_db, _blob, documents);   // 767
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.FileUploadCapacity);
        // A5-M-DOCUSAGE (fixed 2026-08-20): this page used to show a documents-only figure while
        // uploads were checked against the FULL shared pool -- agents saw "plenty of space" and
        // then got rejected. One number everywhere now.
        var usedBytes = await IPRO.Web.Infrastructure.AgentStorageUsage.TotalBytesAsync(_db, AgentId);

        ViewBag.Search = search;
        ViewBag.Category = category;
        ViewBag.Categories = await _db.AgentDocuments.Where(d => d.AgentUserId == AgentId && d.Category != "").Select(d => d.Category).Distinct().OrderBy(c => c).ToListAsync();
        ViewBag.UsageAccess = access;
        ViewBag.UsedMb = Math.Round(usedBytes / 1024.0 / 1024.0, 1);

        return View(documents);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Upload(IFormFile file, string? category)
    {
        category = category?.Trim() ?? "";

        if (file == null || file.Length == 0)
        {
            TempData["Error"] = "Choose a file to upload.";
            return RedirectToAction(nameof(Index));
        }
        if (file.Length > 20 * 1024 * 1024)
        {
            TempData["Error"] = "That file is larger than the 20 MB per-file upload limit.";
            return RedirectToAction(nameof(Index));
        }

        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.FileUploadCapacity);
        var limitBytes = IPRO.Web.Infrastructure.AgentStorageUsage.LimitBytes(access.LimitValue);
        // Documents and gallery photos share one FileUploadCapacity pool, so this has to count both.
        // Counting documents alone let an agent with a full gallery keep uploading past their limit.
        var usedBytes = await IPRO.Web.Infrastructure.AgentStorageUsage.TotalBytesAsync(_db, AgentId);
        if (limitBytes > 0 && usedBytes + file.Length > limitBytes)
        {
            var usedMb = IPRO.Web.Infrastructure.AgentStorageUsage.ToMb(usedBytes);
            var limitMb = IPRO.Web.Infrastructure.AgentStorageUsage.DisplayLimitMb(access.LimitValue);   // M10
            TempData["Error"] = $"That upload would exceed your storage limit ({usedMb} MB of {limitMb} MB used, counting documents and website photos). Delete unused documents or gallery photos to free up space, or contact us to increase your storage.";
            return RedirectToAction(nameof(Index));
        }

        await using var stream = file.OpenReadStream();
        var validation = await PortalDocumentValidator.ValidateAsync(file.FileName, stream);
        if (!validation.IsValid)
        {
            TempData["Error"] = validation.Error;
            return RedirectToAction(nameof(Index));
        }
        stream.Position = 0;
        var url = await _blob.UploadAsync(stream, file.FileName, "agent-documents", validation.ContentType, isPrivate: true);

        _db.AgentDocuments.Add(new AgentDocument
        {
            AgentUserId = AgentId,
            FileName = IPRO.Web.Infrastructure.KeptFileName.Clip(IPRO.Web.Infrastructure.KeptFileName.Bare(file.FileName)),   // 779-25, 804
            BlobUrl = url,
            ContentType = validation.ContentType,
            FileSizeBytes = file.Length,
            Category = category,
            ScanStatus = IPRO.Web.Infrastructure.FileScans.AtUpload(_blob)   // 767
        });
        await _db.SaveChangesAsync();

        TempData["Success"] = "Document uploaded.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Download(int id, bool anyway = false)
    {
        var document = await _db.AgentDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id && d.AgentUserId == AgentId);
        if (document == null) return NotFound();
        if (await FileScans.WhyNotAsync(_db, _blob, document, anyway) is { } whyNot)   // 767
        {
            TempData["Error"] = whyNot;
            return RedirectToAction(nameof(Index));
        }

        var stream = await _blob.DownloadAsync(document.BlobUrl);
        if (stream == null) return NotFound();

        return File(stream, string.IsNullOrWhiteSpace(document.ContentType) ? "application/octet-stream" : document.ContentType, document.FileName);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var document = await _db.AgentDocuments.FirstOrDefaultAsync(d => d.Id == id && d.AgentUserId == AgentId);
        if (document == null) return NotFound();

        // 683 (audit 2026-11-26, W02-18): a file storage could not remove keeps its row, so nothing stays stored unlisted.
        if (await _blob.RemoveFileAsync(document.BlobUrl) == BlobDeleteOutcome.Failed)
        {
            TempData["Error"] = "The file could not be removed from storage, so the document was kept. Please try again in a few minutes.";
            return RedirectToAction(nameof(Index));
        }
        _db.AgentDocuments.Remove(document);
        await _db.SaveChangesAsync();

        TempData["Success"] = "Document deleted.";
        return RedirectToAction(nameof(Index));
    }
}
