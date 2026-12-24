using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 797 (the owner, 2026-12-24): a campaign can send its own document request. The ready-made series for accountants
// tell the client "I will send you a document request", and until now the adviser had to remember to send it from the
// client's page. With the campaign's switch on, each client added to it, by the adviser or by the campaign's own start
// from a date, is sent the campaign's list as an ordinary document request, a few minutes later. It runs with the
// five-minute run of DocumentRequestReminderJob, and lives in the web app for the same reason: the email carries a
// client portal link.
//
// One request for one enrolment, whatever happens: the enrolment is marked before the request is written. Left for the
// next run, for up to ForDays days: a plan without the client portal, the hour's allowance used up, an email to the
// same client two minutes ago. Closed with the reason, which the campaign's page shows: no address, an address that
// bounces, an empty list, or an open request of the same name.
public class CampaignDocumentRequests
{
    internal const int BatchSize = 200;
    public const int ForDays = 3;
    public const int MaxNote = 200;

    public const string AlreadyOpen = "This client already has an open request of this name.";
    public const string EmptyList = "The campaign's document list was empty.";
    public const string EmailFailed = "The request is saved, but its email could not be sent. Open it and press Send reminder now.";

    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger _logger;

    public CampaignDocumentRequests(IPRODbContext db, IPackageEntitlementService entitlements, IEmailService email,
        IConfiguration configuration, ILogger logger)
    {
        _db = db;
        _entitlements = entitlements;
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task RunAsync(DateTime nowUtc)
    {
        var since = nowUtc.AddDays(-ForDays);
        var lastId = 0;
        while (true)
        {
            // Only clients added after the switch went on: turning it on never writes to those already in the campaign.
            var rows = await _db.DripCampaignEnrollments.AsNoTracking()
                .Where(e => e.Id > lastId && e.DocumentRequestCheckedAt == null && e.StartedAt > since
                    && e.Status != DripCampaignEnrollmentStatus.Cancelled && e.Status != DripCampaignEnrollmentStatus.Failed
                    && e.DripCampaign.DocumentRequestOn && e.DripCampaign.IsActive
                    && e.DripCampaign.DocumentRequestOnSince != null && e.StartedAt >= e.DripCampaign.DocumentRequestOnSince
                    && e.AgentUser.IsActive)
                .OrderBy(e => e.Id)
                .Select(e => new { e.Id, e.AgentUserId })
                .Take(BatchSize)
                .ToListAsync();
            if (rows.Count == 0) return;
            lastId = rows[^1].Id;

            var access = await _entitlements.HasAccessBulkAsync(rows.Select(r => r.AgentUserId).Distinct(), PackageFeatureCodes.ClientPortal);
            foreach (var row in rows)
            {
                if (!access.TryGetValue(row.AgentUserId, out var included) || !included) continue;
                _db.ChangeTracker.Clear();
                try
                {
                    await OneAsync(row.Id, nowUtc);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "The document request for campaign enrolment {EnrollmentId} failed", row.Id);
                }
            }
            _db.ChangeTracker.Clear();
            if (rows.Count < BatchSize) return;
        }
    }

    private async Task OneAsync(int enrollmentId, DateTime nowUtc)
    {
        var enrollment = await _db.DripCampaignEnrollments.AsNoTracking()
            .Include(e => e.DripCampaign)
            .FirstOrDefaultAsync(e => e.Id == enrollmentId);
        if (enrollment == null || enrollment.DocumentRequestCheckedAt != null) return;
        var campaign = enrollment.DripCampaign;
        if (!campaign.DocumentRequestOn || !campaign.IsActive) return;
        var client = await _db.Clients.Include(c => c.AgentUser)
            .FirstOrDefaultAsync(c => c.Id == enrollment.ClientId && c.AgentUserId == enrollment.AgentUserId);
        if (client == null) return;

        var title = (campaign.DocumentRequestTitle ?? string.Empty).Trim();
        if (title.Length > ClientDocumentRequest.MaxTitle) title = title[..ClientDocumentRequest.MaxTitle].TrimEnd();
        var items = DocumentRequestLists.ParseItems(campaign.DocumentRequestItems).Take(ClientDocumentRequest.MaxItems).ToList();
        if (title.Length == 0 || items.Count == 0) { await CloseAsync(enrollmentId, nowUtc, EmptyList, null); return; }
        if (DocumentRequestEmails.WhyNot(client) is { } whyNot) { await CloseAsync(enrollmentId, nowUtc, whyNot, null); return; }

        var open = await _db.ClientDocumentRequests.AsNoTracking()
            .Where(r => r.ClientId == client.Id && r.Status == DocumentRequestStatus.Open && r.Title == title)
            .Select(r => (int?)r.Id).FirstOrDefaultAsync();
        if (open != null) { await CloseAsync(enrollmentId, nowUtc, AlreadyOpen, open); return; }

        // The same two limits as a request sent by hand: two minutes between emails to one client, and the account's hour.
        var last = await _db.ClientDocumentRequests.AsNoTracking().Where(r => r.ClientId == client.Id).MaxAsync(r => r.LastEmailedAt);
        if (AdviserSendAllowances.TooSoonForSameRecipient(last, nowUtc)) return;

        // Taken by one conditional statement: a second run at the same moment finds it marked and writes nothing.
        var taken = await _db.DripCampaignEnrollments.Where(e => e.Id == enrollmentId && e.DocumentRequestCheckedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.DocumentRequestCheckedAt, (DateTime?)nowUtc));
        if (taken != 1) return;
        if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, client.AgentUserId, AdviserSendAllowances.DocumentRequest,
                AdviserSendAllowances.DocumentRequestsAnHour, nowUtc))
        {
            await _db.DripCampaignEnrollments.Where(e => e.Id == enrollmentId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.DocumentRequestCheckedAt, (DateTime?)null));
            return;
        }

        var request = new ClientDocumentRequest
        {
            ClientId = client.Id, Title = title, Note = string.Empty, CreatedAt = nowUtc,
            Items = items.Select((name, i) => new ClientDocumentRequestItem { Name = name, SortOrder = i }).ToList()
        };
        _db.ClientDocumentRequests.Add(request);
        await _db.SaveChangesAsync();
        await _db.DripCampaignEnrollments.Where(e => e.Id == enrollmentId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.DocumentRequestId, (int?)request.Id));

        EmailSendResult? result = null;
        try
        {
            result = await DocumentRequestEmails.SendAsync(_db, _email, _configuration, request, client, DocumentRequestEmails.Kind.First, nowUtc);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The email for document request {RequestId} (campaign enrolment {EnrollmentId}) failed", request.Id, enrollmentId);
        }

        if (result is { Success: true })
        {
            request.LastEmailedAt = nowUtc;
            request.EmailError = string.Empty;
            await _db.SaveChangesAsync();
            return;
        }

        // The request stays, with the reason on it; its reminders go as for any request.
        if (result != null) _logger.LogWarning("The email for document request {RequestId} was not sent: {Message}", request.Id, result.DetailOrMessage);
        request.EmailError = DocumentRequestEmails.Clip(result?.Message ?? "The email could not be sent.");
        await _db.SaveChangesAsync();
        await _db.DripCampaignEnrollments.Where(e => e.Id == enrollmentId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.DocumentRequestNote, EmailFailed));
    }

    private Task<int> CloseAsync(int enrollmentId, DateTime nowUtc, string note, int? requestId)
    {
        var kept = note.Length <= MaxNote ? note : note[..MaxNote];
        return _db.DripCampaignEnrollments.Where(e => e.Id == enrollmentId && e.DocumentRequestCheckedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.DocumentRequestCheckedAt, (DateTime?)nowUtc)
                .SetProperty(e => e.DocumentRequestNote, kept)
                .SetProperty(e => e.DocumentRequestId, requestId));
    }
}
