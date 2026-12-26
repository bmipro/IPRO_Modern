using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class ClientsController : Controller
{
    private readonly IClientService _clients;
    private readonly IContactImporter _importer;
    private readonly IUnitOfWork _uow;
    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IEmailService _email;
    private readonly IBlobStorageService _blob;
    private readonly IGoogleCalendarService _googleCalendar;
    private readonly IDataProtector _googleTokenProtector;
    private readonly IConfiguration _configuration;
    private readonly IPRO.Business.Services.IEmailConsentService _consent;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public ClientsController(IClientService clients, IContactImporter importer, IUnitOfWork uow, IPRODbContext db, IPackageEntitlementService entitlements, IEmailService email, IBlobStorageService blob, IGoogleCalendarService googleCalendar, IDataProtectionProvider dataProtectionProvider, IConfiguration configuration, IPRO.Business.Services.IEmailConsentService consent)
    {
        _clients = clients; _importer = importer; _uow = uow; _db = db; _entitlements = entitlements; _email = email; _blob = blob;
        _googleCalendar = googleCalendar;
        _googleTokenProtector = dataProtectionProvider.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1");
        _configuration = configuration;
        _consent = consent;
    }

    // 651: the list shows one page at a time. It used to load the whole book with its account types
    // (at 3,000 clients a 4-5 MB page with a token per row); the count, the order and the page are now
    // the database's, and the page's rows are the only ones read.
    public const int ClientListPageSize = 50;

    public async Task<IActionResult> Index(string? search, int? accountTypeId, string? newsletter, int page = 1)
    {
        var query = _db.Clients.AsNoTracking()
            .Where(c => c.AgentUserId == AgentId);

        if (!string.IsNullOrWhiteSpace(search))
        {
            search = search.Trim();
            query = query.Where(c =>
                c.FirstName.Contains(search) ||
                c.LastName.Contains(search) ||
                c.Email.Contains(search) ||
                c.Email2.Contains(search) ||
                c.CompanyName.Contains(search) ||
                c.Phone.Contains(search) ||
                c.HomePhone2.Contains(search) ||
                c.BusinessPhone.Contains(search) ||
                c.BusinessPhone2.Contains(search) ||
                c.CellPhone.Contains(search) ||
                c.CellPhone2.Contains(search) ||
                c.City.Contains(search) ||
                c.Categories.Any(cat => cat.Name.Contains(search)));
        }

        if (accountTypeId.HasValue)
        {
            query = query.Where(c => c.Categories.Any(cat => cat.Id == accountTypeId.Value));
        }

        if (string.Equals(newsletter, "yes", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(c => c.IsNewsletterSubscribed);
        }
        else if (string.Equals(newsletter, "no", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(c => !c.IsNewsletterSubscribed);
        }

        ViewBag.Search     = search;
        ViewBag.AccountTypeId = accountTypeId;
        ViewBag.Newsletter = newsletter;
        ViewBag.TotalCount = await _clients.GetCountAsync(AgentId);
        ViewBag.ContactLimit = await GetContactLimitStatusAsync();
        ViewBag.ImportAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.OutlookImport);
        ViewBag.AccountTypes = await _db.ClientCategories
            .Where(c => c.AgentUserId == AgentId)
            .OrderBy(c => c.Name)
            .ToListAsync();
        ViewBag.AgentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);   // 588: the Added date, the adviser's day

        var matchingCount = await query.CountAsync();
        var pageCount = Math.Max(1, (matchingCount + ClientListPageSize - 1) / ClientListPageSize);
        page = Math.Clamp(page, 1, pageCount);
        ViewBag.Page = page;
        ViewBag.PageCount = pageCount;
        ViewBag.MatchingCount = matchingCount;
        ViewBag.PageSize = ClientListPageSize;
        // Newest first; the Id breaks ties so a client never shows on two pages or none.
        return View(await query
            .OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id)
            .Skip((page - 1) * ClientListPageSize).Take(ClientListPageSize)
            .Include(c => c.Categories)
            .ToListAsync());
    }

    public async Task<IActionResult> Details(int id)
    {
        ViewBag.Words = await BusinessWordsAsync();
        var client = await _db.Clients
            .Include(c => c.Categories)
            .Include(c => c.FollowUps)
            .Include(c => c.LifeEvents)
            .FirstOrDefaultAsync(c => c.Id == id);
        if (client == null || client.AgentUserId != AgentId) return NotFound();
        ViewBag.AgentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);   // 583, 588: every time on the profile
        string agentTimeZone = ViewBag.AgentTimeZone;
        ViewBag.Today = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, agentTimeZone).Date;   // 518: the agent's day
        var comments = (await _clients.GetCommentsAsync(id)).ToList();
        ViewBag.Comments = comments;
        ViewBag.Timeline = BuildClientTimeline(client, comments, agentTimeZone);
        ViewBag.PortalAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal);
        // 457: the client portal's address on THIS agent's domain, shown on the card whether the
        // client is invited or active, so the agent always has it to hand.
        var clientPortalBase = await ClientPortalUrls.GetBaseUrlAsync(_db, AgentId, _configuration);
        ViewBag.ClientPortalLoginUrl = ClientPortalUrls.LoginUrl(clientPortalBase, AgentId, _configuration);
        // 683 (audit 2026-11-26, D03-04): the client's row keeps only a SHA-256 of the invitation token, so
        // the activation link cannot be built from it any more. It is shown once, on the page that follows
        // the invitation (InvitePortal hands it over for this client only); after that the page offers a
        // new invitation instead.
        ViewBag.ClientPortalActivateUrl = TakeInviteLinkFor(id);
        var portalFiles = await _db.PortalDocuments.AsNoTracking().Where(d => d.ClientId == id).OrderByDescending(d => d.UploadedAt).ToListAsync();
        await FileScans.RefreshAsync(_db, _blob, portalFiles);   // 767
        ViewBag.PortalDocuments = portalFiles;
        ViewBag.DocumentRequests = await _db.ClientDocumentRequests.AsNoTracking().Include(r => r.Items)   // 660
            .Where(r => r.ClientId == id).OrderByDescending(r => r.Id).Take(5).ToListAsync();
        ViewBag.LifeEventAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.LifeEventReminders);
        ViewBag.TestimonialAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.TestimonialManager);
        // TODO 707 (4): the country note on the address is about invoice tax; it shows only with Client Invoicing.
        ViewBag.InvoicingAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientInvoicing);
        ViewBag.TestimonialRequest = await _db.TestimonialSubmissions.AsNoTracking()
            .Where(t => t.ClientId == id && t.AgentUserId == AgentId)
            .OrderByDescending(t => t.SubmittedAt)
            .FirstOrDefaultAsync();
        // 661: "Ask for a Google review" -- shown when the link is saved and the switch is on.
        var businessType = await _db.AgentUsers.AsNoTracking().Where(a => a.Id == AgentId).Select(a => a.BusinessType).FirstOrDefaultAsync();
        ViewBag.GoogleReview = await GoogleReviewPreference.GetAsync(_db, AgentId, businessType);
        ViewBag.GoogleReviewLastAsked = await GoogleReviewPreference.LastAskedAsync(_db, AgentId, id);
        return View(client);
    }

    // 683 (audit 2026-11-26, D03-04): the activation link, carried from InvitePortal to the next showing
    // of that client's page and no further. It names the client it is for, so it
    // is never shown on another client's page. A controller built without TempData (a test) shows none:
    // the property is null without a request, and throws when the request's services have no MVC.
    private const string InviteLinkKey = "PortalInviteLink";

    private Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataDictionary? InviteLinkStore()
    {
        try { return TempData; }
        catch (InvalidOperationException) { return null; }
    }

    private void KeepInviteLinkFor(int clientId, string activateUrl)
    {
        if (InviteLinkStore() is { } store) store[InviteLinkKey] = $"{clientId}|{activateUrl}";
    }

    // Looked at without taking (Peek): reading the entry marks it for removal whoever it is for, so another
    // client's page opened first (a second tab) used the link up and it was never shown. It is removed
    // only on the page of the client it names.
    private string? TakeInviteLinkFor(int clientId)
    {
        if (InviteLinkStore() is not { } store || store.Peek(InviteLinkKey) is not string kept) return null;
        var prefix = $"{clientId}|";
        if (!kept.StartsWith(prefix, StringComparison.Ordinal) || kept.Length <= prefix.Length) return null;
        store.Remove(InviteLinkKey);
        return kept[prefix.Length..];
    }

    // The gate for what ADDS to the Client Portal (an upload here; InvitePortal has its own copy that
    // returns to the client's page).
    // 683 (audit 2026-11-26, W02-03): Download, Delete and Revoke no longer pass through it. Since 598 a
    // client whose adviser's plan lost the portal keeps reading it, so the adviser on that plan could
    // neither end the access nor remove (or even fetch) the documents the client still read. Taking
    // away and reading what is already there needs no plan; adding to it does.
    private async Task<IActionResult?> RequireClientPortalAccessAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> InvitePortal(int id)
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal);
        if (!access.IsIncluded)
        {
            TempData["Error"] = access.UpgradeMessage;
            return RedirectToAction(nameof(Details), new { id });
        }

        var client = await _db.Clients.Include(c => c.AgentUser).FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (client == null) return NotFound();
        if (string.IsNullOrWhiteSpace(client.Email))
        {
            TempData["Error"] = "This client has no email address on file.";
            return RedirectToAction(nameof(Details), new { id });
        }

        // 683 (X02-03, the review of batch 31): one client is not emailed an invitation again within two minutes of
        // the last one that went (PortalInviteEmailedAt is written only when the provider took the email). This is
        // what keeps one person from being mailed over and over; asked before the hour's allowance, so a refused
        // press costs none of it, and before the token is replaced, so the invitation already sent still works.
        if (AdviserSendAllowances.TooSoonForSameRecipient(client.PortalInviteEmailedAt, DateTime.UtcNow))
        {
            TempData["Error"] = InvitedAMomentAgo;
            return RedirectToAction(nameof(Details), new { id });
        }

        // 683 (X02-03): the hour's invitations for the account (PortalInvitesAnHour). Asked here, when an email is
        // about to go and before the token is replaced, so a refused press leaves the invitation already sent
        // working. A send the provider then refuses still counts: it was a request to the provider all the same.
        if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, AgentId, AdviserSendAllowances.PortalInvite,
                AdviserSendAllowances.PortalInvitesAnHour, DateTime.UtcNow))
        {
            TempData["Error"] = AdviserSendAllowances.HourlyRefusal(AdviserSendAllowances.PortalInvitesAnHour, "portal invitations");
            return RedirectToAction(nameof(Details), new { id });
        }

        // 683 (audit 2026-11-26, D03-04): the row keeps the token's SHA-256 only; the token itself goes in
        // the email and, once, on the page that follows. A new invitation ends the one before it.
        var inviteToken = IPRO.Business.Services.AccountLinkTokens.New();
        client.PortalInviteToken = IPRO.Business.Services.AccountLinkTokens.Hash(inviteToken);
        client.PortalInviteTokenExpiresAt = DateTime.UtcNow.AddDays(7);
        client.PortalPasswordHash = null;
        client.PortalActivatedAt = null;
        await _db.SaveChangesAsync();

        // 457: on the agent's own domain (custom when serving, else the free subdomain), never the
        // platform host -- the client is this agent's client, and the portal is branded as theirs.
        var activateUrl = ClientPortalUrls.ActivateUrl(await ClientPortalUrls.GetBaseUrlAsync(_db, AgentId, _configuration), inviteToken);
        var companyName = AdviserSender.BusinessName(client.AgentUser);   // 530: the person when no business is on file
        // 542: a letter from the adviser -- greeted, signed, with the phone to call -- not a bare button.
        var html = ClientLetter.Html(client.AgentUser, client.FirstName,
            new[]
            {
                $"{System.Net.WebUtility.HtmlEncode(companyName)} has invited you to their client portal, where you can message your advisor, view documents and invoices, and request appointments.",
                "The button below sets up your account. It works for 7 days."
            },
            "Activate My Account", activateUrl, ClientLetter.QuestionsLine(client.AgentUser),
            heading: $"{companyName} Client Portal", accent: ClientLetter.Green);
        // 454: the provider's answer is kept and remembered. The invitation stays either way -- the
        // activation link shown on the profile straight after this (once: 683, D03-04) is the manual
        // fallback when the email cannot be delivered.
        var result = await _email.SendDetailedAsync(client.Email, $"{client.FirstName} {client.LastName}".Trim(), $"{companyName} invited you to their client portal", html, customArgs: AdviserSender.Tags(client.AgentUser, EmailStreams.Notify, AdviserSender.ForClient(client.Id)), replyToEmail: AdviserSender.ReplyToEmail(client.AgentUser), replyToName: AdviserSender.ReplyToName(client.AgentUser));
        client.PortalInviteEmailedAt = result.Success ? DateTime.UtcNow : null;
        client.PortalInviteEmailError = result.Success ? null : Clip(result.Message, 500);
        await _db.SaveChangesAsync();
        KeepInviteLinkFor(id, activateUrl);

        if (!result.Success)
        {
            TempData["Error"] = $"The invite could not be emailed to {client.Email}: {result.Message} The activation link is shown below this once; copy it now and share it with {client.FirstName} directly, or fix the address and click Resend Invite.";
            return RedirectToAction(nameof(Details), new { id });
        }

        TempData["Success"] = $"Portal invite sent to {client.Email}.";
        return RedirectToAction(nameof(Details), new { id });
    }

    internal const string InvitedAMomentAgo = "An invitation was emailed to this client a moment ago. Please wait two minutes before sending another.";

    private static string Clip(string? value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= max ? value : value[..max];

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UploadPortalDocument(int clientId, IFormFile file)
    {
        // Client Portal is Platinum/Broker only. InvitePortal checked this; the document actions and
        // RevokePortal did not, so a Silver/Gold or downgraded agent could still run the document
        // side of the portal by direct POST (2026-08-14 ultra-audit).
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return gate;

        var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == clientId && c.AgentUserId == AgentId);
        if (client == null) return NotFound();

        if (file == null || file.Length == 0)
        {
            TempData["Error"] = "Choose a file to upload.";
            return RedirectToAction(nameof(Details), new { id = clientId });
        }
        if (file.Length > 20 * 1024 * 1024)
        {
            TempData["Error"] = "That file is larger than the 20 MB upload limit.";
            return RedirectToAction(nameof(Details), new { id = clientId });
        }

        // Portal documents land in the same storage the FileUploadCapacity quota governs but were
        // never checked against it, nor counted by it (2026-08-14 ultra-audit). Same check the
        // documents and gallery paths already perform.
        var capacity = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.FileUploadCapacity);
        var limitBytes = IPRO.Web.Infrastructure.AgentStorageUsage.LimitBytes(capacity.LimitValue);
        var usedBytes = await AgentStorageUsage.TotalBytesAsync(_db, AgentId);
        if (limitBytes > 0 && usedBytes + file.Length > limitBytes)
        {
            TempData["Error"] = $"That upload would exceed your storage limit " +
                $"({AgentStorageUsage.ToMb(usedBytes)} MB of {AgentStorageUsage.DisplayLimitMb(capacity.LimitValue)} MB used, counting documents, " +
                "website photos and client portal files). Delete something to free up space, or contact us to increase your storage.";
            return RedirectToAction(nameof(Details), new { id = clientId });
        }

        await using var stream = file.OpenReadStream();
        var validation = await PortalDocumentValidator.ValidateAsync(file.FileName, stream);
        if (!validation.IsValid)
        {
            TempData["Error"] = validation.Error;
            return RedirectToAction(nameof(Details), new { id = clientId });
        }
        stream.Position = 0;
        var url = await _blob.UploadAsync(stream, file.FileName, "portal-documents", validation.ContentType, isPrivate: true);

        _db.PortalDocuments.Add(new PortalDocument
        {
            ClientId = clientId,
            UploadedByClient = false,
            FileName = IPRO.Web.Infrastructure.KeptFileName.Clip(IPRO.Web.Infrastructure.KeptFileName.Bare(file.FileName)),   // 779-25, 804
            BlobUrl = url,
            ContentType = validation.ContentType,
            FileSizeBytes = file.Length,
            ScanStatus = IPRO.Web.Infrastructure.FileScans.AtUpload(_blob)   // 767
        });
        await _db.SaveChangesAsync();

        TempData["Success"] = "Document uploaded to the client portal.";
        return RedirectToAction(nameof(Details), new { id = clientId });
    }

    public async Task<IActionResult> DownloadPortalDocument(int id, bool anyway = false)
    {
        var document = await _db.PortalDocuments.Include(d => d.Client).AsNoTracking().FirstOrDefaultAsync(d => d.Id == id && d.Client.AgentUserId == AgentId);
        if (document == null) return NotFound();
        if (await FileScans.WhyNotAsync(_db, _blob, document, anyway) is { } whyNot)   // 767
        {
            TempData["Error"] = whyNot;
            return RedirectToAction(nameof(Details), new { id = document.ClientId });
        }

        var stream = await _blob.DownloadAsync(document.BlobUrl);
        if (stream == null) return NotFound();

        return File(stream, string.IsNullOrWhiteSpace(document.ContentType) ? "application/octet-stream" : document.ContentType, document.FileName);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DeletePortalDocument(int id)
    {
        var document = await _db.PortalDocuments.Include(d => d.Client).FirstOrDefaultAsync(d => d.Id == id && d.Client.AgentUserId == AgentId);
        if (document == null) return NotFound();

        var clientId = document.ClientId;
        // 683 (audit 2026-11-26, W02-18): a file storage could not remove keeps its row, so nothing stays stored unlisted.
        if (await _blob.RemoveFileAsync(document.BlobUrl) == BlobDeleteOutcome.Failed)
        {
            TempData["Error"] = "The file could not be removed from storage, so the document was kept. Please try again in a few minutes.";
            return RedirectToAction(nameof(Details), new { id = clientId });
        }
        _db.PortalDocuments.Remove(document);
        await _db.SaveChangesAsync();
        await DocumentRequests.FileRemovedAsync(_db, document.DocumentRequestItemId, DateTime.UtcNow);   // 660

        TempData["Success"] = "Document deleted.";
        return RedirectToAction(nameof(Details), new { id = clientId });
    }

    // TODO 798 (decision 77): a client who already has a portal password is emailed a link to choose a new one.
    // Nothing is ended: their password and their access stay as they are until they use the link
    // (ClientPortalPasswordReset). Offered on every plan, as Revoke is: a client given access before a plan change
    // still signs in (598), so they can still forget a password. The same two limits as an invitation.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPortalPassword(int id)
    {
        var client = await _db.Clients.Include(c => c.AgentUser).FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (client == null) return NotFound();
        if (!ClientPortalPasswordReset.Applies(client))
        {
            TempData["Error"] = $"{client.FirstName} has no portal password to reset. Send an invitation instead.";
            return RedirectToAction(nameof(Details), new { id });
        }
        if (AdviserSendAllowances.TooSoonForSameRecipient(client.PortalInviteEmailedAt, DateTime.UtcNow))
        {
            TempData["Error"] = PortalEmailAMomentAgo;
            return RedirectToAction(nameof(Details), new { id });
        }
        if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, AgentId, AdviserSendAllowances.PortalInvite,
                AdviserSendAllowances.PortalInvitesAnHour, DateTime.UtcNow))
        {
            TempData["Error"] = AdviserSendAllowances.HourlyRefusal(AdviserSendAllowances.PortalInvitesAnHour, "portal invitations");
            return RedirectToAction(nameof(Details), new { id });
        }

        var outcome = await ClientPortalPasswordReset.SendAsync(_db, _email, _configuration, client, DateTime.UtcNow);
        if (outcome.Emailed)
            TempData["Success"] = $"A link to choose a new password was emailed to {client.Email}. It works for {ClientPortalPasswordReset.LinkHours} hours; {client.FirstName}'s current password keeps working until then.";
        else
            TempData["Error"] = $"The link could not be emailed to {client.Email}: {outcome.Problem} Check the address and try again.";
        return RedirectToAction(nameof(Details), new { id });
    }

    internal const string PortalEmailAMomentAgo = "A portal email went to this client a moment ago. Please wait two minutes before sending another.";

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RevokePortal(int id)
    {
        var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (client == null) return NotFound();

        client.PortalPasswordHash = null;
        client.PortalInviteToken = null;
        client.PortalInviteTokenExpiresAt = null;
        client.PortalActivatedAt = null;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Portal access revoked.";
        return RedirectToAction(nameof(Details), new { id });
    }

    public async Task<IActionResult> FollowUps(int id, string status = "open", int page = 1)
    {
        const int pageSize = 10;
        page = Math.Max(page, 1);
        status = string.IsNullOrWhiteSpace(status) ? "open" : status.Trim().ToLowerInvariant();

        var client = await _db.Clients
            .FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (client == null) return NotFound();

        var agentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        var today = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, agentTimeZone).Date;   // 518: the agent's day
        ViewBag.Today = today;
        ViewBag.AgentTimeZone = agentTimeZone;   // 588: the Created dates, the adviser's day
        var query = _db.ClientFollowUps
            .Where(f => f.ClientId == id);

        query = status switch
        {
            "completed" => query.Where(f => f.IsCompleted),
            "overdue" => query.Where(f => !f.IsCompleted && f.DueAt.Date < today),
            "all" => query,
            _ => query.Where(f => !f.IsCompleted)
        };

        var totalCount = await query.CountAsync();
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        page = Math.Min(page, totalPages);

        ViewBag.Client = client;
        ViewBag.Status = status;
        ViewBag.Page = page;
        ViewBag.TotalPages = totalPages;
        ViewBag.TotalCount = totalCount;

        var followUps = await query
            .OrderBy(f => f.IsCompleted)
            .ThenBy(f => f.IsCompleted ? DateTime.MaxValue : f.DueAt)
            .ThenByDescending(f => f.CompletedAt ?? f.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return View(followUps);
    }

    // Attribute-routed, so the conventional /portal/{controller}/{action} route cannot reach it --
    // without the explicit portal alias below, the sidebar's /portal/Clients/FollowUps link fell
    // through to FollowUps(int id) with id=0 and returned NotFound for every agent (review H-7,
    // shipped broken 2026-08-07, reproduced and fixed in the local environment).
    [HttpGet("Clients/FollowUps")]
    [HttpGet("portal/Clients/FollowUps")]
    public async Task<IActionResult> FollowUpQueue(string status = "open", int page = 1)
    {
        ViewBag.Words = await BusinessWordsAsync();
        const int pageSize = 15;
        page = Math.Max(page, 1);
        status = string.IsNullOrWhiteSpace(status) ? "open" : status.Trim().ToLowerInvariant();

        var today = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId)).Date;   // 518: the agent's day
        ViewBag.Today = today;
        var nextWeek = today.AddDays(7);
        var query = _db.ClientFollowUps
            .Include(f => f.Client)
            .Where(f => f.Client.AgentUserId == AgentId);

        query = status switch
        {
            "completed" => query.Where(f => f.IsCompleted),
            "overdue" => query.Where(f => !f.IsCompleted && f.DueAt.Date < today),
            "today" => query.Where(f => !f.IsCompleted && f.DueAt.Date == today),
            "upcoming" => query.Where(f => !f.IsCompleted && f.DueAt.Date > today && f.DueAt.Date <= nextWeek),
            "all" => query,
            _ => query.Where(f => !f.IsCompleted)
        };

        var totalCount = await query.CountAsync();
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        page = Math.Min(page, totalPages);

        ViewBag.Status = status;
        ViewBag.Page = page;
        ViewBag.TotalPages = totalPages;
        ViewBag.TotalCount = totalCount;

        var followUps = await query
            .OrderBy(f => f.IsCompleted)
            .ThenBy(f => f.IsCompleted ? DateTime.MaxValue : f.DueAt)
            .ThenByDescending(f => f.CompletedAt ?? f.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return View(followUps);
    }

    // 683 (audit 2026-11-26, W02-16): the queue's Client box carried every client of the book as a list option on
    // each view and filter click (3,000 clients made about 250 KB a page); the box now asks for the few that match
    // what was typed, by name or email, as the client list does since 651.
    public const int FollowUpClientSearchLimit = 20;

    public sealed record FollowUpClientMatch(int Id, string Label);

    [HttpGet]
    public async Task<IActionResult> FollowUpClientSearch(string? q) =>
        Json(await FollowUpClientMatchesAsync(_db, AgentId, q));

    internal static async Task<List<FollowUpClientMatch>> FollowUpClientMatchesAsync(IPRODbContext db, int agentId, string? q)
    {
        var term = (q ?? string.Empty).Trim();
        if (term.Length == 0) return new List<FollowUpClientMatch>();
        if (term.Length > 100) term = term[..100];
        var matches = await db.Clients.AsNoTracking()
            .Where(c => c.AgentUserId == agentId
                        && (c.FirstName.Contains(term)
                            || c.LastName.Contains(term)
                            || (c.FirstName + " " + c.LastName).Contains(term)
                            || c.Email.Contains(term)))
            .OrderBy(c => c.FirstName).ThenBy(c => c.LastName).ThenBy(c => c.Id)
            .Take(FollowUpClientSearchLimit)
            .Select(c => new { c.Id, c.FirstName, c.LastName, c.Email })
            .ToListAsync();
        // The same words the list options carried: "First Last (email)", or the name alone without an email.
        return matches
            .Select(c => new FollowUpClientMatch(c.Id, string.IsNullOrWhiteSpace(c.Email)
                ? $"{c.FirstName} {c.LastName}"
                : $"{c.FirstName} {c.LastName} ({c.Email})"))
            .ToList();
    }

    public async Task<IActionResult> Calendar(int? year, int? month)
    {
        var calendarAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.CalendarScheduler);
        if (!calendarAccess.IsIncluded)
        {
            TempData["Error"] = calendarAccess.UpgradeMessage;
            return RedirectToAction("Index", "Billing");
        }

        var today = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId)).Date;   // 518: the agent's day
        ViewBag.Today = today;
        // 683 (audit 2026-11-26, W02-12): a month outside 1-12 or a year outside 2000-2100 (a mistyped or stale link)
        // threw in new DateTime or AddMonths and answered 500; such a link now opens this month.
        var validMonth = (year is null or (>= 2000 and <= 2100)) && (month is null or (>= 1 and <= 12));
        var selectedMonth = validMonth
            ? new DateTime(year.GetValueOrDefault(today.Year), month.GetValueOrDefault(today.Month), 1)
            : new DateTime(today.Year, today.Month, 1);
        var monthStart = selectedMonth.Date;
        var monthEnd = monthStart.AddMonths(1);

        ViewBag.MonthStart = monthStart;
        ViewBag.PreviousMonth = monthStart.AddMonths(-1);
        ViewBag.NextMonth = monthStart.AddMonths(1);

        var followUps = await _db.ClientFollowUps
            .Include(f => f.Client)
            .Where(f => f.Client.AgentUserId == AgentId &&
                        f.DueAt >= monthStart &&
                        f.DueAt < monthEnd)
            .OrderBy(f => f.DueAt)
            .ThenBy(f => f.IsCompleted)
            .ToListAsync();

        // 490: copies of Google events are shown only while a Google Calendar is connected. Disconnect
        // deletes them now; this guard also hides anything left behind by a disconnect from before 490.
        // 632 (L-4): and only while the package has the sync -- a paused connection is not kept up to date, so its
        // copies would show events moved or cancelled in Google since.
        var googleConnected = await _db.GoogleCalendarConnections.AnyAsync(c => c.AgentUserId == AgentId)
            && await _entitlements.HasAccessAsync(AgentId, PackageFeatureCodes.GoogleCalendarSync);
        ViewBag.ExternalEvents = googleConnected
            ? await _db.ExternalCalendarEvents
                .Where(e => e.AgentUserId == AgentId && e.StartAt >= monthStart && e.StartAt < monthEnd)
                .OrderBy(e => e.StartAt)
                .ToListAsync()
            : new List<ExternalCalendarEvent>();
        // 762: Sync now is offered where a sync would run: an active connection, the owner's own (the Google
        // connection is the owner's alone, 678).
        ViewBag.GoogleSyncNow = googleConnected && !OwnerOnlyAreas.IsTeamMember(User)
            && await _db.GoogleCalendarConnections.AnyAsync(c => c.AgentUserId == AgentId && c.IsActive);

        return View(followUps);
    }

    public async Task<IActionResult> Create()
    {
        var limitStatus = await GetContactLimitStatusAsync();
        if (!limitStatus.CanAdd)
        {
            TempData["Error"] = limitStatus.Message;
            return RedirectToAction(nameof(Index));
        }

        ViewBag.ContactLimit = limitStatus;
        await LoadAccountTypesAsync();
        return View(new Client());
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Client model, int[] categoryIds)
    {
        NormalizeClient(model);
        ClearOptionalClientModelState();
        ValidateClient(model);
        // 683 (X05-01): the address is looked up, the limit counted and the contact saved in one transaction, behind
        // the account's contact lock (LockContactsAsync): two posts of this form at once (a double click) both found
        // no such address and both saved, two rows for one person. Leaving without the commit undoes nothing but the lock.
        await using var adding = await _db.Database.BeginTransactionAsync();
        if (!await TryLockContactsAsync(adding))
        {
            // The form comes back as typed, with the sentence at its top; nothing was saved.
            ModelState.AddModelError("", ContactsBusyOnSave);
            ViewBag.ContactLimit = await GetContactLimitStatusAsync();
            await LoadAccountTypesAsync(categoryIds);
            return View(model);
        }
        await ValidateUniqueEmailAsync(model.Email);
        var limitStatus = await GetContactLimitStatusAsync();
        if (!limitStatus.CanAdd)
        {
            ModelState.AddModelError("", limitStatus.Message);
        }

        if (!ModelState.IsValid)
        {
            ViewBag.ContactLimit = limitStatus;
            await LoadAccountTypesAsync(categoryIds);
            return View(model);
        }

        // 588: the stored contact is made from the fields a person types on this form, and nothing else the
        // request named. 573 emptied the posted record's relations and 583 its portal sign-in, but the
        // email-preferences link, the opt-out record, the greetings opt-in and the birthday markers still
        // came from the post. Now everything the form does not show starts as the server's: no portal
        // sign-in until InvitePortal, no preferences token until the first email, no opt-out. Categories
        // come from the database below.
        var client = NewContactFrom(model);
        // 624: someone who opted out and was deleted is still opted out, whatever the box here says.
        var keptOptOut = await IPRO.Business.Services.ContactOptOuts.ApplyKeptAsync(_db, client);   // 683 (L01-22): one address
        await ApplyCategoriesAsync(client, categoryIds);
        await _db.Clients.AddAsync(client);
        await _db.SaveChangesAsync();
        await adding.CommitAsync();

        TempData["Success"] = $"{client.FirstName} {client.LastName} added successfully.";
        if (keptOptOut) TempData["Warning"] = EmailOptOut.ReasonOf(client) == EmailOptOutReason.Bounced
            ? "Email to this address bounced earlier, so it stays off your lists until the address is corrected."
            : "This person opted out of your emails earlier, so they stay off your lists until they choose to hear from you again.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(int id)
    {
        var client = await _db.Clients
            .Include(c => c.Categories)
            .FirstOrDefaultAsync(c => c.Id == id);
        if (client == null || client.AgentUserId != AgentId) return NotFound();
        await LoadAccountTypesAsync(client.Categories.Select(c => c.Id));
        ViewBag.AgentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);   // 588: the opt-out date, the adviser's day
        ViewBag.InvoicingAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientInvoicing);   // TODO 707 (4)
        return View(client);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(Client model, int[] categoryIds)
    {
        var client = await _db.Clients
            .Include(c => c.Categories)
            .FirstOrDefaultAsync(c => c.Id == model.Id);
        if (client == null || client.AgentUserId != AgentId) return NotFound();

        model.AgentUserId = client.AgentUserId;
        NormalizeClient(model);
        // 683 (L01-03, the review of 2026-12-01): the Country list shows a stored "Ontario, Canada" as Canada, so
        // this save posts "Canada", and the province those words named would be lost with them (the tax would
        // then be the adviser's own province's). When the save keeps the client in Canada and gives no province,
        // the one the STORED country names is kept. A province chosen on the page is never changed.
        if (ClientCountries.MeansCanada(model.Country)) model.Province = ClientCountries.ProvinceFor(model.Province, client.Country);
        ClearOptionalClientModelState();
        ValidateClient(model);
        // 683 (X05-01): as on Create, the address check and the save are one transaction behind the account's contact
        // lock, so two edits (or an edit and a new contact) cannot both take one address.
        await using var saving = await _db.Database.BeginTransactionAsync();
        if (!await TryLockContactsAsync(saving))
        {
            // The form comes back as typed, with the sentence at its top; the stored contact is untouched.
            ModelState.AddModelError("", ContactsBusyOnSave);
            await LoadAccountTypesAsync(categoryIds);
            ViewBag.InvoicingAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientInvoicing);   // TODO 707 (4)
            return View(model);
        }
        await ValidateUniqueEmailAsync(model.Email, client.Id);
        if (!ModelState.IsValid)
        {
            await LoadAccountTypesAsync(categoryIds);
            ViewBag.InvoicingAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientInvoicing);   // TODO 707 (4)
            return View(model);
        }

        // 538: a bounce is about the address. If this save replaces the address that bounced, the
        // suppression goes with it -- before the fields are applied, so the newsletter box on this
        // same form is honoured. An unsubscribe or a spam complaint is the person's own instruction
        // and no edit here touches it. Compared on the canonical form (443): respelling one Gmail
        // mailbox with a dot is not a new address.
        var addressReplaced = CanonicalEmail.Canonical(client.Email) != CanonicalEmail.Canonical(model.Email);
        // 683 (W02-06): an unsubscribe or a complaint was given at the address being replaced; it is remembered
        // for that address too (ContactOptOuts.RememberAddressAsync), saved below with the new one.
        if (addressReplaced && client.EmailOptOutAt is { } optedOutAt && EmailOptOut.ReasonOf(client) != EmailOptOutReason.Bounced)
            await IPRO.Business.Services.ContactOptOuts.RememberAddressAsync(_db, AgentId, client.Email, optedOutAt, client.EmailOptOutSource);
        var bounceLifted = addressReplaced && _consent.LiftBounceSuppression(client);

        ApplyClientFields(client, model);
        // 678 (audit 2026-11-24 D-1): an opt-out kept from a deleted contact (624) goes on whoever is given that address
        // here too, as it does on Create and import. Editing someone else's row to a deleted person's address used to
        // mail them again, whatever they had said.
        var keptOptOut = addressReplaced
            && await IPRO.Business.Services.ContactOptOuts.ApplyKeptAsync(_db, client);
        client.UpdatedAt = DateTime.UtcNow;
        client.Categories.Clear();
        await ApplyCategoriesAsync(client, categoryIds);
        await _db.SaveChangesAsync();
        await saving.CommitAsync();

        TempData["Success"] = bounceLifted && !keptOptOut
            ? "Client updated. The address that bounced has been replaced, so email to this client is switched back on."
            : "Client updated.";
        if (keptOptOut) TempData["Warning"] = EmailOptOut.ReasonOf(client) == EmailOptOutReason.Bounced
            ? "Email to this address bounced earlier, so it stays off your lists until the address is corrected."
            : "This person opted out of your emails earlier, so they stay off your lists until they choose to hear from you again.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> AccountTypes()
    {
        ViewBag.Words = await BusinessWordsAsync();
        ViewBag.AccountTypes = (await _uow.ClientCategories.FindAsync(c => c.AgentUserId == AgentId))
            .OrderBy(c => c.Name)
            .ToList();
        return View();
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateAccountType(string name, string? description)
    {
        name = name?.Trim() ?? "";
        description = description?.Trim() ?? "";

        if (string.IsNullOrWhiteSpace(name))
        {
            TempData["Error"] = "Account type name is required.";
            return RedirectToAction(nameof(AccountTypes));
        }

        var exists = await _uow.ClientCategories.ExistsAsync(c =>
            c.AgentUserId == AgentId && c.Name == name);
        if (exists)
        {
            TempData["Error"] = "That account type already exists.";
            return RedirectToAction(nameof(AccountTypes));
        }

        await _uow.ClientCategories.AddAsync(new ClientCategory
        {
            AgentUserId = AgentId,
            Name = name,
            Description = description
        });
        await _uow.SaveChangesAsync();

        TempData["Success"] = "Account type added.";
        return RedirectToAction(nameof(AccountTypes));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteAccountType(int id)
    {
        var accountType = await _db.ClientCategories
            .Include(c => c.Clients)
            .FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (accountType == null) return NotFound();

        _db.ClientCategories.Remove(accountType);
        await _db.SaveChangesAsync();
        TempData["Warning"] = "Account type deleted.";
        return RedirectToAction(nameof(AccountTypes));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateAccountType(int id, string name, string? description)
    {
        name = name?.Trim() ?? "";
        description = description?.Trim() ?? "";

        var accountType = await _db.ClientCategories
            .FirstOrDefaultAsync(c => c.Id == id && c.AgentUserId == AgentId);
        if (accountType == null) return NotFound();

        if (string.IsNullOrWhiteSpace(name))
        {
            TempData["Error"] = "Account type name is required.";
            return RedirectToAction(nameof(AccountTypes));
        }

        var duplicate = await _db.ClientCategories.AnyAsync(c =>
            c.AgentUserId == AgentId &&
            c.Id != id &&
            c.Name.ToLower() == name.ToLower());
        if (duplicate)
        {
            TempData["Error"] = "That account type already exists.";
            return RedirectToAction(nameof(AccountTypes));
        }

        accountType.Name = name;
        accountType.Description = description;
        await _db.SaveChangesAsync();
        TempData["Success"] = "Account type updated.";
        return RedirectToAction(nameof(AccountTypes));
    }

    // 472 (2026-09-10): a delete is a move to Recently Deleted. Every row the eraser removes is
    // snapshotted first and the files are kept; the agent can restore for 30 days, after which the
    // nightly purge removes the snapshot and only then the files.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var client = await _clients.GetByIdAsync(id);
        if (client == null || client.AgentUserId != AgentId) return NotFound();
        // 658: somebody with a meeting coming up would never hear that it is off.
        var today = IPRO.Web.Infrastructure.AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, await IPRO.Web.Infrastructure.AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId));
        var meeting = await _db.Bookings.AsNoTracking().Where(b => b.ClientId == id && b.Status == BookingStatus.Booked && b.StartsAt > today)
            .OrderBy(b => b.StartsAt).Select(b => (DateTime?)b.StartsAt).FirstOrDefaultAsync();
        if (meeting is { } at)
        {
            TempData["Error"] = $"{client.FirstName} has a meeting booked for {at:MMMM d 'at' h:mm tt}. Cancel it on the Online Booking page first, then delete the client.";
            return RedirectToAction(nameof(Details), new { id });
        }
        await IPRO.Business.Services.ContactOptOuts.RememberAsync(_db, id);
        // 683 (W02-09): null when another press of Delete got there first; the client is in the bin once.
        await ClientRecycleBin.DeleteToBinAsync(_db, id);
        TempData["Success"] = $"{client.FirstName} {client.LastName} moved to Recently Deleted. You can restore them for {ClientRecycleBin.RetentionDays} days.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> RecycleBin()
    {
        ViewBag.AgentTimeZone = await IPRO.Web.Infrastructure.AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        ViewBag.RetentionDays = ClientRecycleBin.RetentionDays;
        return View(await RecycleBinListAsync(_db, AgentId));
    }

    // 683 (audit 2026-11-26, W02-17): the page loaded every entry whole, each with its full snapshot of the client
    // (PayloadJson, BlobUrlsJson), to show five columns; it reads only those columns now.
    internal static Task<List<ClientRecycleBinItem>> RecycleBinListAsync(IPRODbContext db, int agentId) =>
        db.ClientRecycleBinItems.AsNoTracking()
            .Where(i => i.AgentUserId == agentId)
            .OrderByDescending(i => i.DeletedAt)
            .Select(i => new ClientRecycleBinItem
            {
                Id = i.Id,
                AgentUserId = i.AgentUserId,
                OriginalClientId = i.OriginalClientId,
                DisplayName = i.DisplayName,
                Email = i.Email,
                DeletedAt = i.DeletedAt,
                PurgeAfter = i.PurgeAfter
            })
            .ToListAsync();

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Restore(int id)
    {
        // 683 (audit 2026-11-26, W02-07): a restore adds a contact, so it meets the two rules every other way of
        // adding one meets. It skipped both: delete 300, import 300, restore the 300 made 800 contacts on a
        // 500-contact plan; and restoring someone who had signed up again made two rows with one address, each
        // mailed on every send.
        var binned = await _db.ClientRecycleBinItems.AsNoTracking()
            .Where(i => i.Id == id && i.AgentUserId == AgentId)
            .Select(i => new { i.Email, i.DisplayName })
            .FirstOrDefaultAsync();
        if (binned == null) return NotFound();
        // TODO 748 (X05-01): the limit is counted, the address looked up and the contact put back in one transaction,
        // behind the account's contact lock (LockContactsAsync), as Create, Edit and the import do. Without it a
        // restore at the same moment as an import (or two presses of Restore) passed both checks and stored one
        // address twice, or went past the plan's limit. Leaving without the commit undoes whatever was written.
        await using var restoring = await _db.Database.BeginTransactionAsync();
        if (!await TryLockContactsAsync(restoring))
        {
            TempData["Error"] = $"{binned.DisplayName} was not restored. {ContactsBusyOnRestore}";
            return RedirectToAction(nameof(RecycleBin));
        }
        var limit = await GetContactLimitStatusAsync();
        if (!limit.CanAdd)
        {
            TempData["Error"] = $"{binned.DisplayName} was not restored. {limit.Message}";
            return RedirectToAction(nameof(RecycleBin));
        }
        await ValidateUniqueEmailAsync(binned.Email);
        if (!ModelState.IsValid)
        {
            TempData["Error"] = $"{binned.DisplayName} was not restored: another contact already has the address {binned.Email}. Change or delete that contact first.";
            return RedirectToAction(nameof(RecycleBin));
        }

        int? restoredId;
        try
        {
            restoredId = await ClientRecycleBin.RestoreAsync(_db, id, AgentId);
        }
        catch (System.Data.Common.DbException ex)
        {
            // 683 (D01-09): the database undid the restore (a deadlock, a lock that did not come free).
            HttpContext.RequestServices.GetRequiredService<ILogger<ClientsController>>()
                .LogWarning(ex, "Restore of recycle-bin item {ItemId} for agent {AgentId} was undone by the database", id, AgentId);
            TempData["Error"] = $"{binned.DisplayName} was not restored: the database was busy. Nothing was changed. Please try again.";
            return RedirectToAction(nameof(RecycleBin));
        }
        if (restoredId == null) return NotFound();
        await restoring.CommitAsync();
        // 683 (W05-05): someone who pressed Unsubscribe while they were in Recently Deleted comes back unsubscribed.
        var restoredClientId = restoredId.Value;
        var restored = await _db.Clients.FirstOrDefaultAsync(c => c.Id == restoredClientId && c.AgentUserId == AgentId);
        var cameBackOptedOut = restored != null && restored.EmailOptOutAt == null
            && await IPRO.Business.Services.ContactOptOuts.ApplyKeptAsync(_db, restored);
        if (cameBackOptedOut) await _db.SaveChangesAsync();
        TempData["Success"] = "Client restored, with their notes, follow-ups, documents and invoices."
            + (cameBackOptedOut ? " They unsubscribed from your email while they were deleted, so they are restored as unsubscribed." : string.Empty);
        return RedirectToAction(nameof(Details), new { id = restoredId.Value });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddComment(int clientId, string comment)
    {
        var client = await _clients.GetByIdAsync(clientId);
        if (client == null || client.AgentUserId != AgentId) return NotFound();
        await _clients.AddCommentAsync(new ClientComment { ClientId = clientId, Comment = comment });
        return RedirectToAction(nameof(Details), new { id = clientId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddFollowUp(int clientId, string title, DateTime dueAt, string? notes, string? returnUrl = null)
    {
        title = title?.Trim() ?? "";
        notes = notes?.Trim() ?? "";

        IActionResult BackToCaller() =>
            !string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl)
                ? Redirect(returnUrl)
                : RedirectToAction(nameof(Details), new { id = clientId });

        var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == clientId && c.AgentUserId == AgentId);
        if (client == null) return NotFound();

        if (string.IsNullOrWhiteSpace(title))
        {
            TempData["Error"] = "Follow-up title is required.";
            return BackToCaller();
        }

        if (dueAt == default)
        {
            TempData["Error"] = "Follow-up date is required.";
            return BackToCaller();
        }

        await _db.ClientFollowUps.AddAsync(new ClientFollowUp
        {
            ClientId = clientId,
            Title = title,
            Notes = notes,
            DueAt = dueAt,
            CreatedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();

        TempData["Success"] = "Follow-up added.";
        return BackToCaller();
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddLifeEvent(int clientId, ClientLifeEventType eventType, string label, DateTime eventDate, int reminderDaysBefore, bool repeatsYearly = true)
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.LifeEventReminders);
        if (!access.IsIncluded)
        {
            TempData["Error"] = access.UpgradeMessage;
            return RedirectToAction(nameof(Details), new { id = clientId });
        }

        var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == clientId && c.AgentUserId == AgentId);
        if (client == null) return NotFound();

        label = label?.Trim() ?? "";
        // 683 (W02-02, S01-01): the limits the form shows (ClientLifeEvent) hold for a hand-made post too.
        if (label.Length > ClientLifeEvent.MaxLabelLength) label = label[..ClientLifeEvent.MaxLabelLength].TrimEnd();
        if (string.IsNullOrWhiteSpace(label))
        {
            TempData["Error"] = "A label is required for the life event.";
            return RedirectToAction(nameof(Details), new { id = clientId });
        }

        if (eventDate == default)
        {
            TempData["Error"] = "An event date is required.";
            return RedirectToAction(nameof(Details), new { id = clientId });
        }

        await _db.ClientLifeEvents.AddAsync(new ClientLifeEvent
        {
            ClientId = clientId,
            EventType = eventType,
            Label = label,
            EventDate = eventDate,
            ReminderDaysBefore = ClientLifeEvent.ReminderDays(reminderDaysBefore),
            // 784: a date that comes once, or every year as before.
            RepeatsYearly = repeatsYearly
        });
        await _db.SaveChangesAsync();

        TempData["Success"] = "Life event added.";
        return RedirectToAction(nameof(Details), new { id = clientId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteLifeEvent(int id)
    {
        var lifeEvent = await _db.ClientLifeEvents
            .Include(e => e.Client)
            .FirstOrDefaultAsync(e => e.Id == id);
        if (lifeEvent == null || lifeEvent.Client.AgentUserId != AgentId) return NotFound();

        var clientId = lifeEvent.ClientId;
        _db.ClientLifeEvents.Remove(lifeEvent);
        await _db.SaveChangesAsync();

        TempData["Warning"] = "Life event removed.";
        return RedirectToAction(nameof(Details), new { id = clientId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CompleteFollowUp(int id, string? returnUrl = null)
    {
        var followUp = await _db.ClientFollowUps
            .Include(f => f.Client)
            .FirstOrDefaultAsync(f => f.Id == id);
        if (followUp == null || followUp.Client.AgentUserId != AgentId) return NotFound();

        followUp.IsCompleted = true;
        followUp.CompletedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Follow-up completed.";
        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return Redirect(returnUrl);
        }

        return RedirectToAction(nameof(Details), new { id = followUp.ClientId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteFollowUp(int id, string? returnUrl = null)
    {
        var followUp = await _db.ClientFollowUps
            .Include(f => f.Client)
            .FirstOrDefaultAsync(f => f.Id == id);
        if (followUp == null || followUp.Client.AgentUserId != AgentId) return NotFound();

        var clientId = followUp.ClientId;

        // 658: the calendar entry of a meeting somebody booked. Deleting it cancels the meeting, and they are told.
        var booking = await _db.Bookings.FirstOrDefaultAsync(b => b.ClientFollowUpId == followUp.Id && b.Status == BookingStatus.Booked);
        if (booking != null && IPRO.Web.Infrastructure.BookingDesk.IsOver(booking, await IPRO.Web.Infrastructure.AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId), DateTime.UtcNow)) booking = null;   // only tidying up: nobody is told
        if (booking != null && HttpContext?.RequestServices?.GetService<IPRO.Web.Infrastructure.BookingDesk>() is { } desk)
        {
            var cancelled = await desk.CancelAsync(booking, byPerson: false, DateTime.UtcNow);
            if (cancelled.Problem != null) TempData["Error"] = cancelled.Problem;
            else TempData["Warning"] = cancelled.EmailSent
                ? $"Meeting cancelled. {booking.FirstName} was emailed."
                : $"Meeting cancelled, but {booking.FirstName} could not be emailed. Please let them know another way.";
            if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl)) return Redirect(returnUrl);
            return RedirectToAction(nameof(Details), new { id = clientId });
        }

        if (!string.IsNullOrWhiteSpace(followUp.GoogleEventId))
        {
            await TryDeleteGoogleEventAsync(followUp.Id, followUp.GoogleEventId);
        }

        _db.ClientFollowUps.Remove(followUp);
        await _db.SaveChangesAsync();

        TempData["Warning"] = "Follow-up deleted.";
        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return Redirect(returnUrl);
        }

        return RedirectToAction(nameof(Details), new { id = clientId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ImportCsv(IFormFile file)
    {
        var importAccess = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.OutlookImport);
        if (!importAccess.IsIncluded)
        {
            TempData["Error"] = importAccess.UpgradeMessage;
            return RedirectToAction(nameof(Index));
        }

        if (file == null || file.Length == 0)
        { TempData["Error"] = "Please select a CSV file."; return RedirectToAction(nameof(Index)); }

        if (file.Length > 20 * 1024 * 1024)
        { TempData["Error"] = "CSV file is too large (20MB max)."; return RedirectToAction(nameof(Index)); }

        using var stream = file.OpenReadStream();
        var result = await _importer.ImportCsvAsync(stream, AgentId);
        // 683 (audit 2026-11-26, U01-22): an empty file is said as such, not "Import complete: 0 imported".
        if (result.Messages.Contains(ContactImporter.EmptyFileMessage))
        {
            TempData["Error"] = ContactImporter.EmptyFileMessage;
            return RedirectToAction(nameof(Index));
        }
        // 683 (audit 2026-11-26, W02-23): a file with no Email column is said as such, not "0 imported, 312 skipped".
        if (result.Messages.Contains(ContactImporter.NoEmailColumnMessage))
        {
            TempData["Error"] = ContactImporter.NoEmailColumnMessage;
            return RedirectToAction(nameof(Index));
        }
        // 683 (X05-01): from here to the save is one transaction behind the account's contact lock. Two imports at
        // once (a double click on Import Now) both read the list of addresses before either had saved, and each
        // stored the whole file: every contact twice, mailed twice, and an unsubscribe stopped one row of the two.
        // The second import now waits for the first and finds its rows already there. The file is read before this
        // (above), so the lock is held for the count, the comparison and the save only.
        await using var importing = await _db.Database.BeginTransactionAsync();
        if (!await TryLockContactsAsync(importing))
        {
            TempData["Error"] = ContactsBusyOnImport;
            return RedirectToAction(nameof(Index));
        }
        var limitStatus = await GetContactLimitStatusAsync();
        var remainingSlots = limitStatus.IsUnlimited ? int.MaxValue : Math.Max(0, limitStatus.Remaining);
        if (remainingSlots <= 0)
        {
            TempData["Error"] = limitStatus.Message;
            return RedirectToAction(nameof(Index));
        }

        // 443: de-duplicate on the canonical form so a Gmail dot/plus variant of an existing client
        // is recognised as the same person (gmail-only rule; other domains compare exactly). The
        // stored address is left as typed -- only the comparison is canonical.
        var existingEmails = await _db.Clients
            .Where(c => c.AgentUserId == AgentId)
            .Select(c => c.Email)
            .ToListAsync();
        var seenEmails = existingEmails.Select(IPRO.Utility.CanonicalEmail.Canonical).ToHashSet();
        var toImport = new List<Client>();
        var skipped = result.Skipped;
        // 683 (W02-04): a row with a value too long for its field is left out and named, not the end of the import.
        var tooLong = 0;
        string? firstTooLong = null;
        // 683 (audit 2026-11-26, W02-23): why each skipped row was skipped. The result said "312 skipped" and no more,
        // so an adviser whose import did nothing could not tell what to change in the file.
        var noName = 0;
        var alreadyThere = 0;
        var badEmail = 0;
        var overLimit = 0;

        foreach (var client in result.Clients)
        {
            NormalizeClient(client);
            if (string.IsNullOrWhiteSpace(client.FirstName) ||
                string.IsNullOrWhiteSpace(client.LastName) ||
                string.IsNullOrWhiteSpace(client.Email))
            {
                skipped++;
                noName++;
                continue;
            }

            if (seenEmails.Contains(IPRO.Utility.CanonicalEmail.Canonical(client.Email)))
            {
                skipped++;
                alreadyThere++;
                continue;
            }

            if (!ClientFieldLimits.LooksLikeEmail(client.Email))
            {
                skipped++;
                badEmail++;
                continue;
            }

            if (ClientFieldLimits.Problems(client).FirstOrDefault() is { } problem)
            {
                tooLong++;
                firstTooLong ??= $"{client.FirstName} {client.LastName}".Trim() + ": " + problem;
                continue;
            }

            if (toImport.Count >= remainingSlots)
            {
                skipped++;
                overLimit++;
                continue;
            }

            client.AgentUserId = AgentId;
            client.CreatedAt = DateTime.UtcNow;
            client.UpdatedAt = DateTime.UtcNow;
            seenEmails.Add(IPRO.Utility.CanonicalEmail.Canonical(client.Email));
            toImport.Add(client);
        }

        // 624: an import is the adviser's list, not the person's word: an earlier opt-out stands.
        var keptOptOuts = await IPRO.Business.Services.ContactOptOuts.ForAgentAsync(_db, AgentId);
        var stayedOff = toImport.Count(c => IPRO.Business.Services.ContactOptOuts.Apply(c, keptOptOuts));
        var optOutNote = stayedOff == 0 ? "" : $" {stayedOff} of them opted out earlier and stay off your lists.";

        if (toImport.Count > 0)
        {
            await _db.Clients.AddRangeAsync(toImport);
            await _db.SaveChangesAsync();
        }
        await importing.CommitAsync();

        var limitNote = limitStatus.IsUnlimited ? "" : $" Package limit remaining after import: {Math.Max(0, remainingSlots - toImport.Count)}.";
        var tooLongNote = tooLong == 0 ? "" : $" {tooLong} left out because a value is too long for its field (the first: {firstTooLong}) Shorten it in the file and import again.";
        // 683 (audit 2026-11-26, U01-22): the rows the import could not read, or read only in part, are named.
        var rowNotes = result.Messages.Count == 0 ? "" : " " + string.Join(" ", result.Messages.Take(3)) + (result.Messages.Count > 3 ? $" ({result.Messages.Count - 3} more rows like these.)" : "");
        var skipNote = ImportSkipNote(result.Skipped, noName, alreadyThere, badEmail, overLimit);
        TempData["Success"] = $"Import complete: {toImport.Count} imported, {skipped} skipped, {result.Errors} errors.{skipNote}{optOutNote}{limitNote}{tooLongNote}{rowNotes}";
        return RedirectToAction(nameof(Index));
    }

    // 683 (audit 2026-11-26, W02-23): the reasons behind the import's "skipped" count, in the adviser's words.
    internal static string ImportSkipNote(int noEmail, int noName, int alreadyThere, int badEmail, int overLimit)
    {
        var reasons = new List<string>();
        if (noEmail > 0) reasons.Add($"{noEmail} with no email address");
        if (noName > 0) reasons.Add($"{noName} with no first name or no last name");
        if (alreadyThere > 0) reasons.Add($"{alreadyThere} already among your clients, or in the file twice");
        if (badEmail > 0) reasons.Add($"{badEmail} with an email address that is not valid");
        if (overLimit > 0) reasons.Add($"{overLimit} over your package's contact limit");
        return reasons.Count == 0 ? "" : " Skipped: " + string.Join("; ", reasons) + ".";
    }

    public async Task<IActionResult> ExportCsv()
    {
        var clients = await _clients.GetByAgentAsync(AgentId);
        var bytes   = _importer.ExportToCsvAsync(clients);
        return File(bytes, "text/csv", $"clients-export-{DateTime.Now:yyyyMMdd}.csv");
    }

    private async Task LoadAccountTypesAsync(IEnumerable<int>? selectedIds = null)
    {
        ViewBag.AccountTypes = (await _uow.ClientCategories.FindAsync(c => c.AgentUserId == AgentId))
            .OrderBy(c => c.Name)
            .ToList();
        ViewBag.SelectedCategoryIds = selectedIds?.ToHashSet() ?? new HashSet<int>();
    }

    private async Task ApplyCategoriesAsync(Client client, IEnumerable<int> categoryIds)
    {
        var selectedIds = categoryIds.Distinct().ToList();
        if (selectedIds.Count == 0) return;

        var categories = await _db.ClientCategories
            .Where(c => c.AgentUserId == AgentId && selectedIds.Contains(c.Id))
            .ToListAsync();
        foreach (var category in categories)
        {
            client.Categories.Add(category);
        }
    }

    // 588: a new contact from the form's own fields (the ones Edit copies); the rest is the server's.
    // 626: the forms' examples, in the words of this adviser's business.
    private async Task<BusinessWords> BusinessWordsAsync() =>
        BusinessWords.For(await _db.AgentUsers.AsNoTracking().Where(a => a.Id == AgentId).Select(a => a.BusinessType).FirstOrDefaultAsync());

    private Client NewContactFrom(Client posted)
    {
        var now = DateTime.UtcNow;
        var client = new Client { AgentUserId = AgentId, CreatedAt = now, UpdatedAt = now };
        ApplyClientFields(client, posted);
        return client;
    }

    private static void ApplyClientFields(Client client, Client model)
    {
        client.FirstName = model.FirstName;
        client.LastName = model.LastName;
        client.DateOfBirth = model.DateOfBirth;
        client.CompanyName = model.CompanyName;
        client.Email = model.Email;
        client.Email2 = model.Email2;
        client.Phone = model.Phone;
        client.HomePhone2 = model.HomePhone2;
        client.BusinessPhone = model.BusinessPhone;
        client.BusinessPhone2 = model.BusinessPhone2;
        client.CellPhone = model.CellPhone;
        client.CellPhone2 = model.CellPhone2;
        client.Fax = model.Fax;
        client.Fax2 = model.Fax2;
        client.Address = model.Address;
        client.UnitNumber = model.UnitNumber;
        client.City = model.City;
        client.Province = model.Province;
        client.PostalCode = model.PostalCode;
        client.Country = model.Country;
        // An agent may turn the newsletter OFF for anyone, but may not turn it back ON for someone
        // who has unsubscribed from everything. That is the one direction the client themselves has
        // to choose -- through the preferences page or their portal -- and letting a tickbox in the
        // agent's contact editor undo a recorded opt-out is exactly the thing CASL exists to stop.
        // (It would not even work: IsSuppressed reads EmailOptOutAt, so the contact would show as
        // subscribed and never receive anything.)
        if (!client.EmailOptOutAt.HasValue || !model.IsNewsletterSubscribed)
        {
            client.IsNewsletterSubscribed = model.IsNewsletterSubscribed;
        }
        client.Notes = model.Notes;
    }

    private static void NormalizeClient(Client client)
    {
        client.FirstName = client.FirstName?.Trim() ?? "";
        client.LastName = client.LastName?.Trim() ?? "";
        client.CompanyName = client.CompanyName?.Trim() ?? "";
        client.Email = (client.Email?.Trim() ?? "").ToLowerInvariant();
        client.Email2 = (client.Email2?.Trim() ?? "").ToLowerInvariant();
        client.Phone = client.Phone?.Trim() ?? "";
        client.HomePhone2 = client.HomePhone2?.Trim() ?? "";
        client.BusinessPhone = client.BusinessPhone?.Trim() ?? "";
        client.BusinessPhone2 = client.BusinessPhone2?.Trim() ?? "";
        client.CellPhone = client.CellPhone?.Trim() ?? "";
        client.CellPhone2 = client.CellPhone2?.Trim() ?? "";
        client.Fax = client.Fax?.Trim() ?? "";
        client.Fax2 = client.Fax2?.Trim() ?? "";
        client.Address = client.Address?.Trim() ?? "";
        client.UnitNumber = client.UnitNumber?.Trim() ?? "";
        client.City = client.City?.Trim() ?? "";
        client.Province = client.Province?.Trim() ?? "";
        client.PostalCode = client.PostalCode?.Trim() ?? "";
        // 683 (L01-03, the review of 2026-12-01): "Ontario, Canada" with no province given keeps the province (ON)
        // before the country becomes "Canada" on the next line; a province that was given is never changed.
        client.Province = ClientCountries.ProvinceFor(client.Province, client.Country);
        // 683 (audit 2026-11-26, L01-03): a spelling that clearly means Canada ("CAN", "CDN", "canada.", "Ontario,
        // Canada") is stored as "Canada", on the form and in an import: the tax on this client's invoices reads it.
        // Anything else is kept as it was given (ClientCountries).
        client.Country = string.IsNullOrWhiteSpace(client.Country) ? "Canada" : ClientCountries.Normalize(client.Country);
        client.Notes = client.Notes?.Trim() ?? "";
    }

    private void ValidateClient(Client client)
    {
        if (string.IsNullOrWhiteSpace(client.FirstName)) ModelState.AddModelError("", "First name is required.");
        if (string.IsNullOrWhiteSpace(client.LastName)) ModelState.AddModelError("", "Last name is required.");
        if (string.IsNullOrWhiteSpace(client.Email)) ModelState.AddModelError("", "Email is required.");
        // 683 (W02-04): said on the form, field by field, instead of an error page from the database.
        else if (!ClientFieldLimits.LooksLikeEmail(client.Email)) ModelState.AddModelError("", "Enter a valid email address, like name@example.com.");
        foreach (var problem in ClientFieldLimits.Problems(client)) ModelState.AddModelError("", problem);
    }

    private async Task ValidateUniqueEmailAsync(string email, int? currentClientId = null)
    {
        if (string.IsNullOrWhiteSpace(email)) return;

        // 443: Gmail ignores dots and +tags, so john.smith@ and johnsmith@gmail.com are one mailbox
        // and would otherwise become two rows that each get every send. Compare on the canonical
        // form (gmail-only rule; every other domain keeps the exact match it always had).
        var canonical = IPRO.Utility.CanonicalEmail.Canonical(email);
        bool exists;
        if (canonical.EndsWith("@gmail.com", StringComparison.Ordinal))
        {
            var gmailRows = await _db.Clients
                .Where(c => c.AgentUserId == AgentId &&
                            (!currentClientId.HasValue || c.Id != currentClientId.Value) &&
                            (c.Email.EndsWith("@gmail.com") || c.Email.EndsWith("@googlemail.com")))
                .Select(c => c.Email)
                .ToListAsync();
            exists = gmailRows.Any(e => IPRO.Utility.CanonicalEmail.Canonical(e) == canonical);
        }
        else
        {
            exists = await _db.Clients.AnyAsync(c =>
                c.AgentUserId == AgentId &&
                c.Email == email &&
                (!currentClientId.HasValue || c.Id != currentClientId.Value));
        }
        if (exists)
        {
            ModelState.AddModelError(nameof(Client.Email), "A client with this email already exists.");
        }
    }

    // 683 (X05-01): inside the caller's transaction, the account's own row is locked (as TeamController.LockSeatsAsync
    // does for seats), so two of the requests that take it go one after the other and the second sees what the first
    // saved. Four take it: the import, Create, Edit and, since TODO 748, Restore from Recently Deleted. The public
    // website's forms (a sign-up, a contact form) do NOT take it, by decision: a visitor's form must never wait or
    // fail because the adviser is importing. They take a short lock of their own per adviser and address
    // (PublicContactLock), which stops a visitor's double click making two contacts; a form sent at the same moment
    // as an import of the same address can still store it twice. It must come before the transaction's first plain read:
    // that read fixes what the later ones see. No unique index does this job: the same mailbox can be written in
    // more than one way (CanonicalEmail), and older data may already hold two rows with one address.
    private async Task LockContactsAsync()
    {
        var lockedAccountId = AgentId;
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {lockedAccountId} FOR UPDATE");
    }

    // 683 (X05-01, the review of batch 31): the lock above waits for whoever holds it (a large import being saved).
    // When the wait runs out (MySQL's lock wait limit, or the command's own time limit, whichever is shorter) the
    // request used to end on the error page, and an adviser who had typed a whole contact lost it. That one case is
    // now an answer: the transaction is undone (nothing had been written in it) and the caller says, on the same
    // screen, to try again. False only then; every other database error still goes up as it did.
    internal const string ContactsBusyOnImport = "Another import or contact change on your account is still being saved. Nothing was imported this time; please try again in a minute.";
    internal const string ContactsBusyOnSave = "Another import or contact change on your account is still being saved. This contact was not saved this time; please try again in a minute.";
    // TODO 748 (X05-01): the same answer on the Recently Deleted screen, after the person's name and "was not restored."
    internal const string ContactsBusyOnRestore = "Another import or contact change on your account is still being saved. Nothing was changed; please try again in a minute.";

    private async Task<bool> TryLockContactsAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        try
        {
            await LockContactsAsync();
            return true;
        }
        catch (Exception ex) when (IsContactLockWait(ex))
        {
            HttpContext?.RequestServices?.GetService<ILogger<ClientsController>>()
                ?.LogWarning(ex, "The contact lock of agent {AgentId} did not come free in time; nothing was saved", AgentId);
            try { await transaction.RollbackAsync(); }
            catch (Exception undo) when (undo is System.Data.Common.DbException or InvalidOperationException)
            {
                // Nothing was written in it; disposing the transaction ends it all the same.
            }
            return false;
        }
    }

    // The lock did not come free: MySQL's own answer (1205), or the driver giving up at the command's time limit.
    internal static bool IsContactLockWait(Exception ex) =>
        (ex as MySqlConnector.MySqlException ?? ex.InnerException as MySqlConnector.MySqlException)
            is { ErrorCode: MySqlConnector.MySqlErrorCode.LockWaitTimeout or MySqlConnector.MySqlErrorCode.CommandTimeoutExpired };

    private async Task<ContactLimitStatus> GetContactLimitStatusAsync()
    {
        var currentCount = await _db.Clients.CountAsync(c => c.AgentUserId == AgentId);
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.Contacts);

        if (!access.IsIncluded)
        {
            return new ContactLimitStatus
            {
                CurrentCount = currentCount,
                Limit = 0,
                PackageName = access.CurrentPackageName,
                CanAdd = false,
                Message = access.UpgradeMessage
            };
        }

        if (!access.LimitValue.HasValue || access.LimitValue.Value < 0)
        {
            return new ContactLimitStatus
            {
                CurrentCount = currentCount,
                Limit = null,
                PackageName = access.CurrentPackageName,
                CanAdd = true
            };
        }

        var limit = access.LimitValue.Value;
        var remaining = Math.Max(0, limit - currentCount);
        return new ContactLimitStatus
        {
            CurrentCount = currentCount,
            Limit = limit,
            PackageName = access.CurrentPackageName,
            CanAdd = remaining > 0,
            Message = remaining > 0
                ? string.Empty
                : $"Your {access.CurrentPackageName} package includes up to {limit:N0} contacts. You currently have {currentCount:N0}. Please upgrade your package to add more contacts."
        };
    }

    private void ClearOptionalClientModelState()
    {
        foreach (var key in new[]
        {
            nameof(Client.AgentUser),
            nameof(Client.Categories),
            nameof(Client.Comments),
            nameof(Client.AgentUserId),
            nameof(Client.DateOfBirth),
            nameof(Client.CompanyName),
            nameof(Client.Email2),
            nameof(Client.Phone),
            nameof(Client.HomePhone2),
            nameof(Client.BusinessPhone),
            nameof(Client.BusinessPhone2),
            nameof(Client.CellPhone),
            nameof(Client.CellPhone2),
            nameof(Client.Fax),
            nameof(Client.Fax2),
            nameof(Client.Address),
            nameof(Client.UnitNumber),
            nameof(Client.City),
            nameof(Client.Province),
            nameof(Client.PostalCode),
            nameof(Client.Country),
            nameof(Client.Notes)
        })
        {
            ModelState.Remove(key);
        }
    }

    // 588: the stamps are UTC; the list is ordered by them and shown in the adviser's own zone.
    private static List<ClientTimelineItem> BuildClientTimeline(Client client, IEnumerable<ClientComment> comments, string agentTimeZone)
    {
        var items = new List<ClientTimelineItem>
        {
            new()
            {
                OccurredAt = client.CreatedAt,
                Kind = "Client",
                Icon = "fa-user-plus",
                ColorClass = "text-primary bg-primary-subtle",
                Title = "Client created",
                Details = $"{client.FirstName} {client.LastName} was added to the contact list."
            }
        };

        if (client.UpdatedAt > client.CreatedAt.AddMinutes(1))
        {
            items.Add(new ClientTimelineItem
            {
                OccurredAt = client.UpdatedAt,
                Kind = "Client",
                Icon = "fa-pen",
                ColorClass = "text-info bg-info-subtle",
                Title = "Client profile updated",
                Details = "Contact information was updated."
            });
        }

        foreach (var comment in comments)
        {
            items.Add(new ClientTimelineItem
            {
                OccurredAt = comment.CreatedAt,
                Kind = "Note",
                Icon = "fa-comment",
                ColorClass = "text-secondary bg-secondary-subtle",
                Title = "Note added",
                Details = comment.Comment
            });
        }

        foreach (var followUp in client.FollowUps)
        {
            items.Add(new ClientTimelineItem
            {
                OccurredAt = followUp.CreatedAt,
                Kind = "Follow-up",
                Icon = "fa-calendar-plus",
                ColorClass = "text-warning bg-warning-subtle",
                Title = $"Follow-up added: {followUp.Title}",
                Details = $"Due {followUp.DueAt:MMM d, yyyy}" + (string.IsNullOrWhiteSpace(followUp.Notes) ? "" : $" - {followUp.Notes}"),
                Url = IPRO.Utility.PortalPaths.To($"/Clients/FollowUps/{client.Id}")
            });

            if (followUp.IsCompleted && followUp.CompletedAt.HasValue)
            {
                items.Add(new ClientTimelineItem
                {
                    OccurredAt = followUp.CompletedAt.Value,
                    Kind = "Follow-up",
                    Icon = "fa-check",
                    ColorClass = "text-success bg-success-subtle",
                    Title = $"Follow-up completed: {followUp.Title}",
                    Details = $"Completed on {AgentTimeZoneHelper.FromUtc(followUp.CompletedAt.Value, agentTimeZone):MMM d, yyyy}",
                    Url = IPRO.Utility.PortalPaths.To($"/Clients/FollowUps/{client.Id}?status=completed")
                });
            }
        }

        var ordered = items.OrderByDescending(i => i.OccurredAt).ToList();
        foreach (var item in ordered) item.OccurredAt = AgentTimeZoneHelper.FromUtc(item.OccurredAt, agentTimeZone);
        return ordered;
    }

    private async Task TryDeleteGoogleEventAsync(int followUpId, string googleEventId)
    {
        // Best-effort: the follow-up is still deleted in iPro when Google cannot be reached or the connection has been
        // withdrawn.
        // 683 (X05-06): a failed delete left no trace and nothing tried it again, so the event stayed on the adviser's
        // Google Calendar and came back onto the iPro Calendar as one of their own Google events.
        // TODO 748 (X05-06): Google now gets ten seconds here (it had up to 100, with the adviser's page waiting), and a
        // delete that did not go through is written down (GoogleCalendarPendingDeletes); GoogleCalendarSyncJob tries it
        // again on its next runs. The failure is still logged, with ids only.
        var failure = await IPRO.Scheduler.GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync(_db, _googleCalendar, _googleTokenProtector, AgentId, googleEventId);
        if (failure == null) return;
        HttpContext?.RequestServices?.GetService<ILogger<ClientsController>>()
            ?.LogWarning(failure, "The Google Calendar event {GoogleEventId} of deleted follow-up {FollowUpId} (agent {AgentId}) could not be deleted on Google; it will be tried again",
                googleEventId, followUpId, AgentId);
    }
}
