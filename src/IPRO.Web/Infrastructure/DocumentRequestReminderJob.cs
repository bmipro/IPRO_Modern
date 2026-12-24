using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 660: each morning, the reminders open document requests owe (DocumentRequestSchedule). It lives in the web app and not
// with the other jobs because its email carries a client portal link, which is built here (ClientPortalUrls).
//
// Skipped, and picked up again by itself when the reason is gone: a suspended adviser, a plan without the client portal, a
// client with no address, an address that bounces. A client whose portal access was revoked is not invited back.
public class DocumentRequestReminderJob
{
    internal const int BatchSize = 200;

    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<DocumentRequestReminderJob> _logger;

    public DocumentRequestReminderJob(IPRODbContext db, IPackageEntitlementService entitlements, IEmailService email,
        IConfiguration configuration, ILogger<DocumentRequestReminderJob> logger)
    {
        _db = db;
        _entitlements = entitlements;
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
    public Task RunAsync() => RunAsync(DateTime.UtcNow);

    // 770: the email an "ask again" owes, a quarter of an hour after the last one, whatever went earlier that day.
    [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
    public async Task RunAskedAgainAsync()
    {
        var now = DateTime.UtcNow;
        await RunAsync(now, askedAgain: true);
        // 797: the same run sends the document requests campaigns owe the clients just added to them.
        await new CampaignDocumentRequests(_db, _entitlements, _email, _configuration, _logger).RunAsync(now);
    }

    internal async Task RunAsync(DateTime nowUtc, bool askedAgain = false)
    {
        var askedBy = nowUtc.AddMinutes(-DocumentRequestSchedule.AskedAgainEmailAfterMinutes);
        var askedSince = nowUtc.AddHours(-DocumentRequestSchedule.AskedAgainEmailForHours);
        var lastId = 0;
        while (true)
        {
            var ids = await _db.ClientDocumentRequests.AsNoTracking()
                .Where(r => r.Id > lastId && r.Status == DocumentRequestStatus.Open && !r.RemindersPaused
                    && r.Client.AgentUser.IsActive
                    && (!askedAgain || (r.EmailOwed && r.AskedAgainAt != null && r.AskedAgainAt <= askedBy && r.AskedAgainAt > askedSince))
                    && r.Items.Any(i => i.Status == DocumentRequestItemStatus.Waiting))
                .OrderBy(r => r.Id)
                .Select(r => new { r.Id, r.Client.AgentUserId })
                .Take(BatchSize)
                .ToListAsync();
            if (ids.Count == 0) return;
            lastId = ids[^1].Id;

            var access = await _entitlements.HasAccessBulkAsync(ids.Select(r => r.AgentUserId), PackageFeatureCodes.ClientPortal);
            foreach (var row in ids)
            {
                if (!access.TryGetValue(row.AgentUserId, out var included) || !included) continue;
                _db.ChangeTracker.Clear();   // each request from a clean slate: one that failed is never saved with the next
                try
                {
                    await RemindAsync(row.Id, nowUtc, askedAgain);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "The reminder for document request {RequestId} failed", row.Id);
                }
            }
            _db.ChangeTracker.Clear();
            if (ids.Count < BatchSize) return;
        }
    }

    private async Task RemindAsync(int requestId, DateTime nowUtc, bool askedAgain)
    {
        var request = await _db.ClientDocumentRequests.Include(r => r.Items)
            .Include(r => r.Client).ThenInclude(c => c.AgentUser)
            .FirstOrDefaultAsync(r => r.Id == requestId);
        if (request == null) return;
        var client = request.Client;
        if (DocumentRequestEmails.WhyNot(client) != null) return;
        if (client.PortalActivatedAt == null && string.IsNullOrWhiteSpace(client.PortalInviteToken)) return;   // revoked

        var zone = client.AgentUser.TimeZone;
        var today = AgentLocalTime.FromUtc(nowUtc, zone).Date;
        DateTime? lastDay = request.LastEmailedAt is { } last ? AgentLocalTime.FromUtc(last, zone).Date : null;
        DocumentReminder due;
        if (askedAgain)
        {
            // Read again on the row itself: a second "ask again" a minute ago moves the email on.
            if (DocumentRequestSchedule.AskedAgainEmailAt(request) is not { } at || at > nowUtc) return;
            if (request.Items.All(i => i.Status != DocumentRequestItemStatus.Waiting)) return;
            var lastToClient = await _db.ClientDocumentRequests.AsNoTracking().Where(r => r.ClientId == client.Id).MaxAsync(r => r.LastEmailedAt);
            if (AdviserSendAllowances.TooSoonForSameRecipient(lastToClient, nowUtc)) return;   // the next run, five minutes on
            due = DocumentReminder.Regular;
        }
        else if (DocumentRequestSchedule.Due(request, today, lastDay) is { } scheduled) due = scheduled;
        else return;

        // Taken before the email goes, by one conditional statement: a second run at the same moment finds the count
        // moved (or the due-date mark set) and sends nothing.
        var sentBefore = request.RemindersSent;
        var dueMark = request.DueReminderSentAt;
        var lastBefore = request.LastEmailedAt;
        var owedBefore = request.EmailOwed;
        var open = _db.ClientDocumentRequests.Where(r => r.Id == requestId && r.Status == DocumentRequestStatus.Open
            && !r.RemindersPaused && r.RemindersSent == sentBefore);
        var taken = due == DocumentReminder.BeforeDue
            ? await open.Where(r => r.DueReminderSentAt == null).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.DueReminderSentAt, (DateTime?)nowUtc).SetProperty(r => r.LastEmailedAt, (DateTime?)nowUtc)
                .SetProperty(r => r.EmailOwed, false))
            : await open.ExecuteUpdateAsync(s => s
                .SetProperty(r => r.RemindersSent, sentBefore + 1).SetProperty(r => r.LastEmailedAt, (DateTime?)nowUtc)
                .SetProperty(r => r.EmailOwed, false));
        if (taken != 1) return;

        EmailSendResult? result = null;
        try
        {
            result = await DocumentRequestEmails.SendAsync(_db, _email, _configuration, request, client,
                due == DocumentReminder.BeforeDue ? DocumentRequestEmails.Kind.BeforeDue : DocumentRequestEmails.Kind.Reminder, nowUtc);
        }
        finally
        {
            // It did not go, for now: given back, for the next run.
            if (result == null || (!result.Success && result.IsTransient))
                await _db.ClientDocumentRequests.Where(r => r.Id == requestId).ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.RemindersSent, sentBefore)
                    .SetProperty(r => r.DueReminderSentAt, dueMark)
                    .SetProperty(r => r.EmailOwed, owedBefore)
                    .SetProperty(r => r.LastEmailedAt, lastBefore));
        }

        if (!result.Success)
        {
            _logger.LogWarning("The reminder for document request {RequestId} was not sent: {Message}", requestId, result.DetailOrMessage);
            if (result.IsTransient) return;
            // The address is refused for good: the adviser sees why on the request, and nothing is sent again by itself.
            var error = DocumentRequestEmails.Clip(result.Message);
            await _db.ClientDocumentRequests.Where(r => r.Id == requestId).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.RemindersPaused, true).SetProperty(r => r.EmailError, error));
            return;
        }

        await _db.ClientDocumentRequests.Where(r => r.Id == requestId).ExecuteUpdateAsync(s => s.SetProperty(r => r.EmailError, ""));
        if (due != DocumentReminder.Regular || sentBefore + 1 < DocumentRequestSchedule.MaxReminders) return;

        // That was the last one: the adviser is asked to phone, once.
        var marked = await _db.ClientDocumentRequests.Where(r => r.Id == requestId && !r.FollowUpAdded)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.FollowUpAdded, true));
        if (marked != 1) return;
        var title = $"Phone about missing documents: {request.Title}";
        _db.ClientFollowUps.Add(new ClientFollowUp
        {
            ClientId = client.Id,
            Title = title.Length <= 160 ? title : title[..160].TrimEnd(),
            Notes = "Still missing after the last reminder: "
                + string.Join("; ", request.Items.Where(i => i.Status == DocumentRequestItemStatus.Waiting).OrderBy(i => i.SortOrder).Select(i => i.Name)),
            DueAt = today.AddDays(DocumentRequestSchedule.FollowUpAfterDays)
        });
        await _db.SaveChangesAsync();
    }
}
