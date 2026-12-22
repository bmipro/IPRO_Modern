using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize(AuthenticationSchemes = "ClientPortal")]
public class ClientPortalDocumentsController : Controller
{
    private const long MaxFileSizeBytes = 20 * 1024 * 1024;

    private readonly IPRODbContext _db;
    private readonly IBlobStorageService _blob;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ClientPortalDocumentsController> _logger;
    private int ClientId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public ClientPortalDocumentsController(IPRODbContext db, IBlobStorageService blob, IPackageEntitlementService entitlements, IEmailService email, IConfiguration configuration, ILogger<ClientPortalDocumentsController> logger)
    {
        _db = db;
        _blob = blob;
        _entitlements = entitlements;
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<IActionResult> Index()
    {
        ViewBag.AgentTimeZone = await IPRO.Web.Infrastructure.AgentTimeZoneHelper.ResolveForClientAsync(_db, ClientId);   // 639: the dates on the page
        var documents = await _db.PortalDocuments
            .AsNoTracking()
            .Where(d => d.ClientId == ClientId)
            .OrderByDescending(d => d.UploadedAt)
            .ToListAsync();
        await IPRO.Web.Infrastructure.FileScans.RefreshAsync(_db, _blob, documents);   // 767
        ViewBag.PortalReadOnly = await IPRO.Web.Infrastructure.ClientPortalActivity.IsReadOnlyAsync(_entitlements, User);
        // 660: what the adviser asked for and is still open, oldest first.
        ViewBag.DocumentRequests = await _db.ClientDocumentRequests.AsNoTracking().Include(r => r.Items)
            .Where(r => r.ClientId == ClientId && r.Status == DocumentRequestStatus.Open)
            .OrderBy(r => r.Id).ToListAsync();
        // What the adviser asked for and accepted is theirs to keep (Delete refuses it), so it shows no delete button.
        ViewBag.AcceptedItemIds = (await _db.ClientDocumentRequestItems.AsNoTracking()
            .Where(i => i.ClientDocumentRequest.ClientId == ClientId && i.Status == DocumentRequestItemStatus.Accepted)
            .Select(i => i.Id).ToListAsync()).ToHashSet();
        return View(documents);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Upload(IFormFile file, int? requestItemId = null)
    {
        // 598: read-only while the adviser's plan has no client portal.
        if (await IPRO.Web.Infrastructure.ClientPortalActivity.IsReadOnlyAsync(_entitlements, User))
        {
            TempData["Error"] = IPRO.Web.Infrastructure.ClientPortalActivity.ReadOnlyMessage;
            return RedirectToAction(nameof(Index));
        }

        if (file == null || file.Length == 0)
        {
            TempData["Error"] = "Choose a file to upload.";
            return RedirectToAction(nameof(Index));
        }
        if (file.Length > MaxFileSizeBytes)
        {
            TempData["Error"] = "That file is larger than the 20 MB upload limit.";
            return RedirectToAction(nameof(Index));
        }

        // 660: a file that answers an item of this client's own open request. An accepted item takes no more files.
        ClientDocumentRequestItem? item = null;
        if (requestItemId is { } itemId)
        {
            item = await OwnOpenItemAsync(itemId);
            if (item == null || item.Status == DocumentRequestItemStatus.Accepted)
            {
                TempData["Error"] = NoLongerAsked;
                return RedirectToAction(nameof(Index));
            }
        }

        // 598: a client's upload counts against the adviser's storage like the adviser's own (the total
        // already counted portal files; only this path never checked it). The message speaks to the client.
        var adviserId = IPRO.Web.Infrastructure.ClientPortalActivity.AdviserId(User);
        if (adviserId is null) return Forbid();
        var capacity = await _entitlements.GetAccessAsync(adviserId.Value, PackageFeatureCodes.FileUploadCapacity);
        var limitBytes = IPRO.Web.Infrastructure.AgentStorageUsage.LimitBytes(capacity.LimitValue);
        var usedBytes = await IPRO.Web.Infrastructure.AgentStorageUsage.TotalBytesAsync(_db, adviserId.Value);
        if (limitBytes > 0 && usedBytes + file.Length > limitBytes)
        {
            TempData["Error"] = "Your advisor's document storage is full, so this file can't be uploaded right now. Please send it to your advisor another way, or let them know so they can make room.";
            return RedirectToAction(nameof(Index));
        }

        // 683 (audit 2026-11-26, W03-23): the name without any folder, cut at a '\' as well as a '/'. On Linux
        // Path.GetFileName keeps a backslash, the storage name then held one, and the file could never be
        // downloaded or removed from storage (blob addresses with a backslash are refused).
        var fileName = IPRO.Web.Infrastructure.KeptFileName.Clip(BareFileName(file.FileName));   // 779-25
        await using var stream = file.OpenReadStream();
        var validation = await PortalDocumentValidator.ValidateAsync(fileName, stream);
        if (!validation.IsValid)
        {
            TempData["Error"] = validation.Error;
            return RedirectToAction(nameof(Index));
        }
        stream.Position = 0;
        var url = await _blob.UploadAsync(stream, fileName, "portal-documents", validation.ContentType, isPrivate: true);

        _db.PortalDocuments.Add(new PortalDocument
        {
            ClientId = ClientId,
            UploadedByClient = true,
            FileName = fileName,
            BlobUrl = url,
            ContentType = validation.ContentType,
            FileSizeBytes = file.Length,
            DocumentRequestItemId = item?.Id,
            ScanStatus = IPRO.Web.Infrastructure.FileScans.AtUpload(_blob)   // 767
        });
        if (item != null)
        {
            item.Status = DocumentRequestItemStatus.Received;
            item.ClientNote = string.Empty;
            DocumentRequests.Settle(item.ClientDocumentRequest, DateTime.UtcNow);
        }
        await _db.SaveChangesAsync();
        await IPRO.Web.Infrastructure.ClientPortalActivity.NotifyAdviserAsync(_db, _email, _configuration, ClientId, IPRO.Web.Infrastructure.ClientPortalActivity.Kind.Document, _logger);

        TempData["Success"] = item == null ? "Document uploaded." : $"Thank you. Your file for \"{item.Name}\" was uploaded.";
        return RedirectToAction(nameof(Index));
    }

    internal const string NoLongerAsked = "Your advisor no longer needs that item, so nothing was changed.";

    private Task<ClientDocumentRequestItem?> OwnOpenItemAsync(int itemId) =>
        _db.ClientDocumentRequestItems.Include(i => i.ClientDocumentRequest).ThenInclude(r => r.Items)
            .FirstOrDefaultAsync(i => i.Id == itemId && i.ClientDocumentRequest.ClientId == ClientId
                && i.ClientDocumentRequest.Status == DocumentRequestStatus.Open);

    // 660: "I don't have this", with an optional word to the adviser. It stops the reminders for the item.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> NotAvailable(int requestItemId, string? note)
    {
        if (await IPRO.Web.Infrastructure.ClientPortalActivity.IsReadOnlyAsync(_entitlements, User))
        {
            TempData["Error"] = IPRO.Web.Infrastructure.ClientPortalActivity.ReadOnlyMessage;
            return RedirectToAction(nameof(Index));
        }
        var item = await OwnOpenItemAsync(requestItemId);
        if (item == null || item.Status != DocumentRequestItemStatus.Waiting)
        {
            TempData["Error"] = NoLongerAsked;
            return RedirectToAction(nameof(Index));
        }
        var words = note?.Trim() ?? string.Empty;
        item.ClientNote = words.Length <= ClientDocumentRequestItem.MaxReason ? words : words[..ClientDocumentRequestItem.MaxReason];
        item.Status = DocumentRequestItemStatus.NotAvailable;
        DocumentRequests.Settle(item.ClientDocumentRequest, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        await IPRO.Web.Infrastructure.ClientPortalActivity.NotifyAdviserAsync(_db, _email, _configuration, ClientId, IPRO.Web.Infrastructure.ClientPortalActivity.Kind.DocumentAnswer, _logger);
        TempData["Success"] = "Your advisor will see that you don't have this one.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Download(int id, bool anyway = false)
    {
        var document = await _db.PortalDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id && d.ClientId == ClientId);
        if (document == null) return NotFound();
        if (await IPRO.Web.Infrastructure.FileScans.WhyNotAsync(_db, _blob, document, anyway) is { } whyNot)   // 767
        {
            TempData["Error"] = whyNot;
            return RedirectToAction(nameof(Index));
        }

        // 683 (audit 2026-11-26, W03-22): a file missing from storage, or a stored address storage refuses (an
        // older upload whose name held a backslash, W03-23), is Not Found, not an error page.
        Stream? stream;
        try
        {
            stream = await _blob.DownloadAsync(document.BlobUrl);
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException { Status: 404 } or ArgumentException or UriFormatException)
        {
            _logger.LogWarning(ex, "Portal document {DocumentId} has no readable file in storage", document.Id);
            return NotFound();
        }
        if (stream == null) return NotFound();

        return File(stream, string.IsNullOrWhiteSpace(document.ContentType) ? "application/octet-stream" : document.ContentType, document.FileName);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        // 598: read-only while the adviser's plan has no client portal.
        if (await IPRO.Web.Infrastructure.ClientPortalActivity.IsReadOnlyAsync(_entitlements, User))
        {
            TempData["Error"] = IPRO.Web.Infrastructure.ClientPortalActivity.ReadOnlyMessage;
            return RedirectToAction(nameof(Index));
        }

        var document = await _db.PortalDocuments.FirstOrDefaultAsync(d => d.Id == id && d.ClientId == ClientId && d.UploadedByClient);
        if (document == null) return NotFound();

        // 660: a file the adviser asked for and accepted is theirs to keep.
        if (document.DocumentRequestItemId is { } answered && await _db.ClientDocumentRequestItems.AsNoTracking()
                .AnyAsync(i => i.Id == answered && i.Status == DocumentRequestItemStatus.Accepted))
        {
            TempData["Error"] = "Your advisor asked for this document and has accepted it, so it can't be deleted here. Please contact your advisor.";
            return RedirectToAction(nameof(Index));
        }
        // 779-10: and so is a file on a request the adviser has closed: closing says the files stay.
        if (document.DocumentRequestItemId is { } onRequest && await (from i in _db.ClientDocumentRequestItems.AsNoTracking()
                join r in _db.ClientDocumentRequests.AsNoTracking() on i.ClientDocumentRequestId equals r.Id
                where i.Id == onRequest && r.Status == DocumentRequestStatus.Closed select i.Id).AnyAsync())
        {
            TempData["Error"] = "Your advisor has closed the request this document answers, so it can't be deleted here. Please contact your advisor.";
            return RedirectToAction(nameof(Index));
        }

        // 683 (audit 2026-11-26, W03-22, as W02-18 for the adviser's documents): a file storage could not remove
        // keeps its row, so the client is never told "deleted" while their file stays stored. A file already gone
        // (an earlier delete whose row was kept) no longer stops the row going.
        if (await _blob.RemoveFileAsync(document.BlobUrl) == BlobDeleteOutcome.Failed)
        {
            TempData["Error"] = "The document could not be deleted just now. Please try again in a few minutes.";
            return RedirectToAction(nameof(Index));
        }
        _db.PortalDocuments.Remove(document);
        await _db.SaveChangesAsync();
        await DocumentRequests.FileRemovedAsync(_db, document.DocumentRequestItemId, DateTime.UtcNow);   // 660

        TempData["Success"] = "Document deleted.";
        return RedirectToAction(nameof(Index));
    }

    // The last part of a file name as a browser sent it: some send a whole path, with '\' or '/'.
    private static string BareFileName(string? name)
    {
        var value = name ?? string.Empty;
        var cut = value.LastIndexOfAny(new[] { '/', '\\' });
        return (cut >= 0 ? value[(cut + 1)..] : value).Trim();
    }
}
