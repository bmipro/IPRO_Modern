using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

// 660: the adviser's side of document requests. Part of the client portal, so the portal's package gate covers it.
[Authorize]
public class DocumentRequestsController : Controller
{
    public sealed class CreateForm
    {
        public int ClientId { get; set; }
        public string? Title { get; set; }
        public string? ItemsText { get; set; }
        public DateTime? DueDate { get; set; }
        public string? Note { get; set; }
        public string? SaveAs { get; set; }
    }

    public sealed record CreatePage(Client Client, CreateForm Form, IReadOnlyList<DocumentRequestLists.ReadyList> ReadyLists, List<DocumentRequestTemplate> OwnLists);
    public sealed record DetailsPage(ClientDocumentRequest Request, List<PortalDocument> Files, string? TimeZone);

    internal const string TooSoon = "This client was emailed about documents a moment ago. Please wait two minutes before sending another email.";

    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IConfiguration _configuration;
    private readonly IPRO.Utility.IBlobStorageService _blob;
    private readonly ILogger<DocumentRequestsController> _logger;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public DocumentRequestsController(IPRODbContext db, IEmailService email, IPackageEntitlementService entitlements,
        IConfiguration configuration, IPRO.Utility.IBlobStorageService blob, ILogger<DocumentRequestsController> logger)
    {
        _db = db;
        _email = email;
        _entitlements = entitlements;
        _configuration = configuration;
        _blob = blob;
        _logger = logger;
    }

    // "3 of 5 answered" (a file, or "I don't have this"), or how it ended.
    public static string Progress(ClientDocumentRequest request) => request.Status switch
    {
        DocumentRequestStatus.Completed => "Completed",
        DocumentRequestStatus.Closed => "Closed",
        _ => $"{request.Items.Count(i => i.Status != DocumentRequestItemStatus.Waiting)} of {request.Items.Count} answered"
    };

    // 769: what came in and waits for the adviser to accept it or ask again.
    public static int ToCheck(ClientDocumentRequest request) =>
        request.Status == DocumentRequestStatus.Open ? request.Items.Count(i => i.Status == DocumentRequestItemStatus.Received) : 0;

    private async Task<IActionResult?> RequireClientPortalAccessAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }

    public async Task<IActionResult> Index(string status = "open")
    {
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return gate;

        status = status == "all" ? "all" : "open";
        ViewBag.Status = status;
        ViewBag.AgentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        var requests = _db.ClientDocumentRequests.AsNoTracking().Include(r => r.Client).Include(r => r.Items)
            .Where(r => r.Client.AgentUserId == AgentId);
        if (status == "open") requests = requests.Where(r => r.Status == DocumentRequestStatus.Open);
        return View(await requests.OrderByDescending(r => r.Id).Take(200).ToListAsync());
    }

    // `list` is a ready-made list's key, `own` the id of one of the adviser's own: the form opens filled in.
    [HttpGet]
    public async Task<IActionResult> Create(int clientId, string? list = null, int? own = null)
    {
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return gate;
        var client = await ClientAsync(clientId);
        if (client == null) return NotFound();

        var form = new CreateForm { ClientId = clientId };
        if (DocumentRequestLists.All.FirstOrDefault(l => l.Key == list) is { } ready)
        {
            form.Title = ready.Name;
            form.ItemsText = string.Join("\n", ready.Items);
        }
        else if (own is { } ownId && await _db.DocumentRequestTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == ownId && t.AgentUserId == AgentId) is { } saved)
        {
            form.Title = saved.Name;
            form.ItemsText = saved.ItemsText;
        }
        return await CreateViewAsync(client, form);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateForm form)
    {
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return gate;
        var client = await ClientAsync(form.ClientId);
        if (client == null) return NotFound();

        var now = DateTime.UtcNow;
        var title = form.Title?.Trim() ?? string.Empty;
        var note = (form.Note ?? string.Empty).Replace("\r\n", "\n").Trim();
        var saveAs = form.SaveAs?.Trim() ?? string.Empty;
        var items = DocumentRequestLists.ParseItems(form.ItemsText);
        var today = AgentTimeZoneHelper.FromUtc(now, await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId)).Date;

        if (title.Length == 0) ModelState.AddModelError("", "Give the request a name, for example \"Personal tax return\".");
        if (title.Length > ClientDocumentRequest.MaxTitle) ModelState.AddModelError("", $"The name can be at most {ClientDocumentRequest.MaxTitle} characters.");
        if (items.Count == 0) ModelState.AddModelError("", "List at least one document.");
        if (items.Count > ClientDocumentRequest.MaxItems) ModelState.AddModelError("", $"A request can list at most {ClientDocumentRequest.MaxItems} documents.");
        if (note.Length > ClientDocumentRequest.MaxNote) ModelState.AddModelError("", $"The note can be at most {ClientDocumentRequest.MaxNote} characters.");
        if (form.DueDate is { } due && due.Date < today) ModelState.AddModelError("", "The due date has already passed.");
        if (saveAs.Length > DocumentRequestTemplate.MaxName) ModelState.AddModelError("", $"The name of a saved list can be at most {DocumentRequestTemplate.MaxName} characters.");
        if (DocumentRequestEmails.WhyNot(client) is { } whyNot) ModelState.AddModelError("", whyNot);
        if (!ModelState.IsValid) return await CreateViewAsync(client, form);

        // The same two limits as a portal invitation: two minutes between emails to one client, and the account's hour.
        if (await RefusalAsync(client.Id, now) is { } refusal)
        {
            ModelState.AddModelError("", refusal);
            return await CreateViewAsync(client, form);
        }

        var request = new ClientDocumentRequest
        {
            ClientId = client.Id, Title = title, Note = note, DueDate = form.DueDate?.Date, CreatedAt = now,
            Items = items.Select((name, i) => new ClientDocumentRequestItem { Name = name, SortOrder = i }).ToList()
        };
        _db.ClientDocumentRequests.Add(request);
        if (saveAs.Length > 0) await SaveListAsync(saveAs, items);
        await _db.SaveChangesAsync();

        await SendAsync(request, client, DocumentRequestEmails.Kind.First, now, "Request sent to");
        return RedirectToAction(nameof(Details), new { id = request.Id });
    }

    public async Task<IActionResult> Details(int id)
    {
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return gate;
        var request = await _db.ClientDocumentRequests.AsNoTracking().Include(r => r.Client).Include(r => r.Items)
            .FirstOrDefaultAsync(r => r.Id == id && r.Client.AgentUserId == AgentId);
        if (request == null) return NotFound();
        var itemIds = request.Items.Select(i => i.Id).ToList();
        var files = await _db.PortalDocuments.AsNoTracking()
            .Where(d => d.ClientId == request.ClientId && d.DocumentRequestItemId != null && itemIds.Contains(d.DocumentRequestItemId.Value))
            .OrderBy(d => d.Id).ToListAsync();
        await FileScans.RefreshAsync(_db, _blob, files);   // 767
        return View(new DetailsPage(request, files, await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId)));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Accept(int itemId)
    {
        var (item, gate) = await ItemAsync(itemId);
        if (item == null) return gate!;
        var request = item.ClientDocumentRequest;
        if (request.Status == DocumentRequestStatus.Closed || item.Status is not (DocumentRequestItemStatus.Received or DocumentRequestItemStatus.Waiting))
            return Back(request.Id, error: "This item was already answered, so nothing was changed.");
        // A waiting item can be accepted too: the client may have handed the paper over in person.
        item.Status = DocumentRequestItemStatus.Accepted;
        DocumentRequests.Settle(request, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        return Back(request.Id, request.Status == DocumentRequestStatus.Completed ? "Accepted. Everything is in, and the request is completed." : "Accepted.");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AskAgain(int itemId, string? reason)
    {
        var (item, gate) = await ItemAsync(itemId);
        if (item == null) return gate!;
        var request = item.ClientDocumentRequest;
        if (request.Status == DocumentRequestStatus.Closed || item.Status == DocumentRequestItemStatus.Waiting)
            return Back(request.Id, error: "This item is not one that can be asked for again, so nothing was changed.");
        DocumentRequests.AskAgain(request, item, reason, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        return Back(request.Id, request.RemindersPaused
            ? "Marked as needed again. Reminders are paused, so press Send reminder now to tell the client."
            : $"Marked as needed again. iPro emails the client in about {DocumentRequestSchedule.AskedAgainEmailAfterMinutes} minutes, or press Send reminder now to send it right away.");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Remind(int id)
    {
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return gate;
        var request = await OwnAsync(id);
        if (request == null) return NotFound();
        if (request.Status != DocumentRequestStatus.Open || request.Items.All(i => i.Status != DocumentRequestItemStatus.Waiting))
            return Back(id, error: "Nothing is missing on this request, so no email was sent.");
        var now = DateTime.UtcNow;
        if (DocumentRequestEmails.WhyNot(request.Client) is { } whyNot) return Back(id, error: whyNot);
        // 779-11: as the morning's run. The reminder would have carried a new invitation without saying so.
        if (request.Client.PortalActivatedAt == null && string.IsNullOrWhiteSpace(request.Client.PortalInviteToken))
            return Back(id, error: "This client's portal access was removed, so no email was sent. Invite them to the portal again from the client's page first.");
        if (await RefusalAsync(request.ClientId, now) is { } refusal) return Back(id, error: refusal);
        await SendAsync(request, request.Client, DocumentRequestEmails.Kind.Reminder, now, "Reminder sent to");
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Pause(int id, bool paused)
    {
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return gate;
        var request = await OwnAsync(id);
        if (request == null) return NotFound();
        request.RemindersPaused = paused;
        if (!paused) request.EmailError = string.Empty;
        await _db.SaveChangesAsync();
        return Back(id, paused ? "Reminders paused." : "Reminders are on again.");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Close(int id)
    {
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return gate;
        var request = await OwnAsync(id);
        if (request == null) return NotFound();
        request.Status = DocumentRequestStatus.Closed;
        await _db.SaveChangesAsync();
        return Back(id, "Request closed. No more reminders go out, and the files stay under Portal Documents.");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteList(int id, int clientId)
    {
        // 804 (PT1-2): say so only when a list of this adviser's was deleted.
        var deleted = await _db.DocumentRequestTemplates.Where(t => t.Id == id && t.AgentUserId == AgentId).ExecuteDeleteAsync();
        if (deleted > 0) TempData["Success"] = "Saved list deleted.";
        else TempData["Error"] = "That saved list was not found. It may already have been deleted.";
        return RedirectToAction(nameof(Create), new { clientId });
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private Task<Client?> ClientAsync(int clientId) =>
        _db.Clients.Include(c => c.AgentUser).FirstOrDefaultAsync(c => c.Id == clientId && c.AgentUserId == AgentId);

    private Task<ClientDocumentRequest?> OwnAsync(int id) =>
        _db.ClientDocumentRequests.Include(r => r.Items).Include(r => r.Client).ThenInclude(c => c.AgentUser)
            .FirstOrDefaultAsync(r => r.Id == id && r.Client.AgentUserId == AgentId);

    private async Task<(ClientDocumentRequestItem? Item, IActionResult? Answer)> ItemAsync(int itemId)
    {
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return (null, gate);
        var item = await _db.ClientDocumentRequestItems.Include(i => i.ClientDocumentRequest).ThenInclude(r => r.Items)
            .FirstOrDefaultAsync(i => i.Id == itemId && i.ClientDocumentRequest.Client.AgentUserId == AgentId);
        return item == null ? (null, NotFound()) : (item, null);
    }

    private IActionResult Back(int id, string? success = null, string? error = null)
    {
        if (success != null) TempData["Success"] = success;
        if (error != null) TempData["Error"] = error;
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task<IActionResult> CreateViewAsync(Client client, CreateForm form) =>
        View("Create", new CreatePage(client, form, DocumentRequestLists.For(client.AgentUser.BusinessType),
            await _db.DocumentRequestTemplates.AsNoTracking().Where(t => t.AgentUserId == AgentId).OrderBy(t => t.Name).ToListAsync()));

    private async Task<string?> RefusalAsync(int clientId, DateTime now)
    {
        var last = await _db.ClientDocumentRequests.AsNoTracking().Where(r => r.ClientId == clientId).MaxAsync(r => r.LastEmailedAt);
        if (AdviserSendAllowances.TooSoonForSameRecipient(last, now)) return TooSoon;
        return await AdviserSendAllowances.TryTakeHourlyAsync(_db, AgentId, AdviserSendAllowances.DocumentRequest, AdviserSendAllowances.DocumentRequestsAnHour, now)
            ? null
            : AdviserSendAllowances.HourlyRefusal(AdviserSendAllowances.DocumentRequestsAnHour, "document request emails");
    }

    private async Task SendAsync(ClientDocumentRequest request, Client client, DocumentRequestEmails.Kind kind, DateTime now, string done)
    {
        var result = await DocumentRequestEmails.SendAsync(_db, _email, _configuration, request, client, kind, now);
        if (result.Success)
        {
            request.LastEmailedAt = now;
            request.EmailOwed = false;
        }
        request.EmailError = result.Success ? string.Empty : DocumentRequestEmails.Clip(result.Message);
        await _db.SaveChangesAsync();
        if (result.Success)
        {
            TempData["Success"] = $"{done} {client.Email}.";
            return;
        }
        _logger.LogWarning("The email for document request {RequestId} was not sent: {Message}", request.Id, result.DetailOrMessage);
        TempData["Error"] = $"The request is saved, but the email to {client.Email} could not be sent: {result.Message}";
    }

    // A name used before is that list, updated.
    private async Task SaveListAsync(string name, List<string> items)
    {
        var own = await _db.DocumentRequestTemplates.Where(t => t.AgentUserId == AgentId).ToListAsync();
        var text = string.Join("\n", items);
        if (own.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) is { } same) same.ItemsText = text;
        else if (own.Count < DocumentRequestTemplate.MaxPerAdviser)
            _db.DocumentRequestTemplates.Add(new DocumentRequestTemplate { AgentUserId = AgentId, Name = name, ItemsText = text });
    }
}
