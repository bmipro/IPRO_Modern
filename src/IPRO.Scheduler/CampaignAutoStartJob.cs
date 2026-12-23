using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// 784 (decision 76): a campaign whose adviser switched on "start by itself" adds a client to itself a set number of
// days before that client's date of the campaign's kind (a renewal, an anniversary). This job only ENROLS; the
// hourly campaign job sends the steps, under the same limits as any other enrolment.
//
// Who is added: a client of the campaign's own adviser who has an email address, has an active date of that kind
// whose start day (the date less the campaign's days) is today or fell in the last few days, and has not opted
// out of email (IEmailConsentService.IsSuppressed, the one decision point). The owner's rule (decision 76): any
// client who has that date and has not opted out, whether or not they subscribed to mailings; the adviser entered
// the date for that client. Who is never added: someone already running in the campaign, and someone already
// added for this same occurrence of the date (ClientLifeEventId + EventDate on the enrolment).
//
// A client whose date is already closer than the campaign's days when the switch goes on is NOT added: a series
// written to begin four months ahead would open with "your renewal is four months away" a week before it. The
// screen says so, and the adviser can add that client by name.
public class CampaignAutoStartJob
{
    // A start day that fell on a day this job did not run (a deploy, an outage) is still taken for this long.
    public const int CatchUpDays = 3;

    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IEmailConsentService _consent;
    private readonly ILogger<CampaignAutoStartJob> _logger;

    public CampaignAutoStartJob(IPRODbContext db, IPackageEntitlementService entitlements, IEmailConsentService consent, ILogger<CampaignAutoStartJob> logger)
    {
        _db = db;
        _entitlements = entitlements;
        _consent = consent;
        _logger = logger;
    }

    [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 60)]
    public Task RunAsync() => RunForDayAsync(DateTime.UtcNow);

    // Is this the day (or within the catch-up after it) that a campaign with these days starts for this occurrence?
    public static bool StartsNow(DateTime occurrence, int daysBefore, DateTime today)
    {
        var startDay = occurrence.Date.AddDays(-Math.Clamp(daysBefore, 0, DripCampaign.MaxAutoStartDaysBefore));
        var late = (today.Date - startDay).Days;
        return late >= 0 && late <= CatchUpDays && occurrence.Date >= today.Date;
    }

    public async Task<int> RunForDayAsync(DateTime nowUtc)
    {
        var today = nowUtc.Date;
        var campaigns = await _db.DripCampaigns.AsNoTracking()
            .Where(c => c.AutoStartOn && c.IsActive && c.AutoStartEventType != null)
            .Select(c => new { c.Id, c.AgentUserId, EventType = c.AutoStartEventType!.Value, c.AutoStartDaysBefore })
            .ToListAsync();
        if (campaigns.Count == 0) return 0;

        var advisers = campaigns.Select(c => c.AgentUserId).Distinct().ToList();
        var mayCampaign = await _entitlements.HasAccessBulkAsync(advisers, PackageFeatureCodes.MarketingCampaign);
        var mayDates = await _entitlements.HasAccessBulkAsync(advisers, PackageFeatureCodes.LifeEventReminders);

        var added = 0;
        foreach (var campaign in campaigns)
        {
            // Not entitled: nothing is written. If the plan comes back inside the catch-up days the start is still taken.
            if (!mayCampaign.GetValueOrDefault(campaign.AgentUserId) || !mayDates.GetValueOrDefault(campaign.AgentUserId)) continue;
            try
            {
                added += await StartForCampaignAsync(campaign.Id, campaign.AgentUserId, campaign.EventType, campaign.AutoStartDaysBefore, nowUtc, today);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Campaign {CampaignId} could not be started from its clients' dates; it is tried again on the next run", campaign.Id);
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }
        }
        return added;
    }

    private async Task<int> StartForCampaignAsync(int campaignId, int adviserId, ClientLifeEventType eventType, int daysBefore, DateTime nowUtc, DateTime today)
    {
        var firstStep = await _db.DripCampaignSteps.AsNoTracking()
            .Where(s => s.DripCampaignId == campaignId)
            .OrderBy(s => s.SortOrder)
            .Select(s => new { s.DelayDays })
            .FirstOrDefaultAsync();
        if (firstStep == null) return 0;

        // The light read: every active date of this kind among the adviser's clients, and the day it next falls on.
        var dates = await _db.ClientLifeEvents.AsNoTracking()
            .Where(e => e.IsActive && e.EventType == eventType && e.Client != null && e.Client.AgentUserId == adviserId && e.Client.Email != null && e.Client.Email != "")
            .Select(e => new { e.Id, e.ClientId, e.EventDate, RepeatsYearly = !e.ComesOnce })
            .ToListAsync();
        var due = dates
            .Select(d => new { d.Id, d.ClientId, Occurrence = ClientLifeEvent.ComingOccurrence(d.EventDate, d.RepeatsYearly, today) })
            .Where(d => d.Occurrence is { } occurrence && StartsNow(occurrence, daysBefore, today))
            .ToList();
        if (due.Count == 0) return 0;

        // As when an adviser enrols someone (CampaignsController, 683 D03-08): the campaign's row is locked, so this
        // and an Enroll click cannot both add the same client.
        await using var enrollLock = await _db.Database.BeginTransactionAsync();
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `DripCampaigns` WHERE `Id` = {campaignId} FOR UPDATE");

        var clientIds = due.Select(d => d.ClientId).Distinct().ToList();
        var eventIds = due.Select(d => d.Id).ToList();
        var running = await _db.DripCampaignEnrollments.AsNoTracking()
            .Where(e => e.DripCampaignId == campaignId && e.Status == DripCampaignEnrollmentStatus.Active && clientIds.Contains(e.ClientId))
            .Select(e => e.ClientId)
            .ToListAsync();
        var startedBefore = await _db.DripCampaignEnrollments.AsNoTracking()
            .Where(e => e.DripCampaignId == campaignId && e.ClientLifeEventId != null && eventIds.Contains(e.ClientLifeEventId!.Value))
            .Select(e => new { EventId = e.ClientLifeEventId!.Value, e.EventDate })
            .ToListAsync();
        var clients = await _db.Clients
            .Where(c => clientIds.Contains(c.Id) && c.AgentUserId == adviserId)
            .ToDictionaryAsync(c => c.Id);

        var added = 0;
        var taken = new HashSet<int>(running);
        foreach (var date in due.OrderBy(d => d.Occurrence))
        {
            var occurrence = date.Occurrence!.Value;
            if (taken.Contains(date.ClientId)) continue;
            if (startedBefore.Any(s => s.EventId == date.Id && s.EventDate?.Date == occurrence)) continue;
            if (!clients.TryGetValue(date.ClientId, out var client) || string.IsNullOrWhiteSpace(client.Email)) continue;
            if (_consent.IsSuppressed(client, EmailChannel.DripCampaign)) continue;

            _db.DripCampaignEnrollments.Add(new DripCampaignEnrollment
            {
                AgentUserId = adviserId,
                DripCampaignId = campaignId,
                ClientId = client.Id,
                Status = DripCampaignEnrollmentStatus.Active,
                NextStepIndex = 0,
                StartedAt = nowUtc,
                NextSendAt = nowUtc.AddDays(Math.Max(0, firstStep.DelayDays)),
                UnsubscribeToken = Guid.NewGuid().ToString("N"),
                ClientLifeEventId = date.Id,
                EventDate = occurrence
            });
            taken.Add(date.ClientId);
            added++;
        }

        await _db.SaveChangesAsync();
        await enrollLock.CommitAsync();
        if (added > 0) _logger.LogInformation("Campaign {CampaignId} started by itself for {Count} client(s) from their dates", campaignId, added);
        return added;
    }
}
