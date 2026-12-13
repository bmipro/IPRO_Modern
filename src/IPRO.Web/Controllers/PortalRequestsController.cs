using System.Net;
using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace IPRO.Web.Controllers;

[Authorize]
public class PortalRequestsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IPackageEntitlementService _entitlements;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private readonly IConfiguration _configuration;

    // 683 (audit 2026-11-26, W03-21): what a second press, or a stale tab, is told when the request was answered already.
    public const string AlreadyAnswered = "This request was already answered, so nothing was changed and the client was not emailed again.";

    // TODO 748 (X02-03): what the adviser reads when the hour's emails to clients about their requests are used up.
    // The request itself was answered, so the sentence says only why no email went; the screens put their own
    // words before and after it.
    public static readonly string RepliesUsedUp =
        $"your account has emailed {AdviserSendAllowances.PortalRequestRepliesAnHour} answers to appointment requests in the last hour, which is the most one account can send in an hour.";

    public PortalRequestsController(IPRODbContext db, IEmailService email, IPackageEntitlementService entitlements, IConfiguration configuration)
    {
        _db = db;
        _email = email;
        _entitlements = entitlements;
        _configuration = configuration;
    }

    // Client Portal is Platinum/Broker only; this controller had no entitlement check at all, so a
    // Silver or Gold agent could manage portal appointment requests by direct navigation and a
    // downgraded agent kept the feature (2026-08-14 ultra-audit). See PortalMessagesController for
    // the full note; the pattern is ClientInvoicesController's.
    private async Task<IActionResult?> RequireClientPortalAccessAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }

    public async Task<IActionResult> Index(string status = "pending")
    {
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return gate;

        status = status?.Trim().ToLowerInvariant() ?? "pending";
        var query = _db.PortalAppointmentRequests
            .AsNoTracking()
            .Include(r => r.Client)
            .Where(r => r.Client.AgentUserId == AgentId);

        query = status switch
        {
            "scheduled" => query.Where(r => r.Status == PortalAppointmentRequestStatus.Scheduled),
            "declined" => query.Where(r => r.Status == PortalAppointmentRequestStatus.Declined),
            "all" => query,
            _ => query.Where(r => r.Status == PortalAppointmentRequestStatus.Pending)
        };

        ViewBag.Status = status;
        ViewBag.AgentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        var requests = await query.OrderByDescending(r => r.CreatedAt).ToListAsync();
        // 606: "Scheduled ... at" is the appointment's time now (a move in Google moves it), not the first one.
        ViewBag.AppointmentTimes = await PortalAppointmentTimes.CurrentAsync(_db, requests);
        return View(requests);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Schedule(int id, DateTime scheduledAt)
    {
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return gate;

        var request = await _db.PortalAppointmentRequests.Include(r => r.Client).FirstOrDefaultAsync(r => r.Id == id && r.Client.AgentUserId == AgentId);
        if (request == null) return NotFound();

        if (scheduledAt == default)
        {
            TempData["Error"] = "Choose a date and time to schedule this appointment.";
            return RedirectToAction(nameof(Index));
        }

        var clientName = $"{request.Client.FirstName} {request.Client.LastName}".Trim();

        // 683 (audit 2026-11-26, W03-21): only a Pending request is scheduled. A double click on Schedule made two
        // follow-ups (the first left orphaned) and emailed the client twice, and a stale tab could schedule a
        // request already declined. The request is claimed by ONE conditional update, with its follow-up in the
        // same transaction; the press that matches no Pending row stops here and nothing is sent.
        await using (var claiming = await _db.Database.BeginTransactionAsync())
        {
            var requestId = request.Id;
            var respondedAt = DateTime.UtcNow;
            var claimed = await _db.PortalAppointmentRequests
                .Where(r => r.Id == requestId && r.Status == PortalAppointmentRequestStatus.Pending)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(r => r.Status, PortalAppointmentRequestStatus.Scheduled)
                    .SetProperty(r => r.ScheduledAt, scheduledAt)
                    .SetProperty(r => r.RespondedAt, respondedAt));
            if (claimed != 1)
            {
                await claiming.RollbackAsync();
                TempData["Error"] = AlreadyAnswered;
                return RedirectToAction(nameof(Index));
            }

            var followUp = new ClientFollowUp
            {
                ClientId = request.ClientId,
                // 683 (W03-03, and S01-01's rule): both are cut to what a follow-up holds, also for a request sent
                // before the limit existed.
                Title = IPRO.Scheduler.ClientLifeEventReminderJob.FollowUpTitle($"Appointment: {clientName}"),
                Notes = PortalAppointmentRequest.FitNotes(request.Notes) ?? string.Empty,
                DueAt = scheduledAt,
                CreatedAt = DateTime.UtcNow
            };
            await _db.ClientFollowUps.AddAsync(followUp);
            await _db.SaveChangesAsync();

            request.Status = PortalAppointmentRequestStatus.Scheduled;
            request.ScheduledAt = scheduledAt;
            request.ClientFollowUpId = followUp.Id;
            request.RespondedAt = respondedAt;
            await _db.SaveChangesAsync();
            await claiming.CommitAsync();
        }

        // 683 (audit 2026-11-26, W11-10): an address suppressed for a hard bounce is not mailed again (repeated hard
        // bounces end a sending account); the adviser is told, as for a confirmation that failed.
        if (AppointmentMoveNotifier.AddressBounced(request.Client))
        {
            TempData["Warning"] = $"Appointment scheduled. No confirmation was emailed: an earlier email to {request.Client.Email} bounced, so iPro no longer sends to it. Let {request.Client.FirstName} know another way.";
            return RedirectToAction(nameof(Index));
        }

        if (!string.IsNullOrWhiteSpace(request.Client.Email))
        {
            // TODO 748 (X02-03): the hour's replies for the account (PortalRequestRepliesAnHour), asked when an email
            // is about to go. A request is answered once only (the claim above), so one press is one email and an
            // ordinary answer is never held back; past the hour's number the appointment stands and the adviser is
            // told no email went, as for an address that bounced.
            if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, AgentId, AdviserSendAllowances.PortalRequestReply,
                    AdviserSendAllowances.PortalRequestRepliesAnHour, DateTime.UtcNow))
            {
                TempData["Warning"] = $"Appointment scheduled. No confirmation was emailed: {RepliesUsedUp} Let {request.Client.FirstName} know another way.";
                return RedirectToAction(nameof(Index));
            }

            // 460: "from your client portal" now says where that is -- the agent's own domain when
            // one is attached, otherwise the platform (ClientPortalUrls, the same rule as the invite).
            var loginUrl = IPRO.Web.Infrastructure.ClientPortalUrls.LoginUrl(
                await IPRO.Web.Infrastructure.ClientPortalUrls.GetBaseUrlAsync(_db, AgentId, _configuration), AgentId, _configuration);
            var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == AgentId);
            // 542: a letter from the adviser -- greeted, signed, with the phone to call.
            var html = ClientLetter.Html(adviser, request.Client.FirstName, new[]
            {
                $"Your appointment request has been scheduled for <strong>{scheduledAt:dddd, MMMM d, yyyy 'at' h:mm tt}</strong>.",
                string.IsNullOrWhiteSpace(request.Notes) ? "" : $"Notes: {WebUtility.HtmlEncode(request.Notes)}",
                $"You can review this anytime from your client portal: <a href=\"{loginUrl}\">{loginUrl}</a>"
            }, closing: ClientLetter.QuestionsLine(adviser));
            // 454: the appointment is scheduled either way; a failed confirmation is said out loud.
            // 530: the adviser's business names the email, and replies go to the adviser.
            var business = AdviserSender.BusinessName(adviser);
            var subject = business.Length == 0 ? "Your appointment has been scheduled" : $"Your appointment with {business} is scheduled";
            var result = await _email.SendDetailedAsync(request.Client.Email, clientName, subject, html, customArgs: AdviserSender.Tags(adviser, EmailStreams.Notify, AdviserSender.ForClient(request.Client.Id)), replyToEmail: AdviserSender.ReplyToEmail(adviser), replyToName: AdviserSender.ReplyToName(adviser));
            if (!result.Success)
            {
                TempData["Error"] = $"Appointment scheduled, but the confirmation could not be emailed to {request.Client.Email}: {result.Message} Let {request.Client.FirstName} know another way.";
                return RedirectToAction(nameof(Index));
            }
        }

        TempData["Success"] = "Appointment scheduled.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Decline(int id)
    {
        var gate = await RequireClientPortalAccessAsync();
        if (gate != null) return gate;

        var request = await _db.PortalAppointmentRequests.Include(r => r.Client).FirstOrDefaultAsync(r => r.Id == id && r.Client.AgentUserId == AgentId);
        if (request == null) return NotFound();

        // 683 (audit 2026-11-26, W03-21): only a Pending request is declined. A Decline from a stale tab turned a
        // scheduled appointment into "declined" with its follow-up left behind, and emailed the client a refusal
        // after the confirmation. ONE conditional update; a request already answered is left as it is.
        var declinedId = request.Id;
        var declined = await _db.PortalAppointmentRequests
            .Where(r => r.Id == declinedId && r.Status == PortalAppointmentRequestStatus.Pending)
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, PortalAppointmentRequestStatus.Declined)
                .SetProperty(r => r.RespondedAt, DateTime.UtcNow));
        if (declined != 1)
        {
            TempData["Error"] = AlreadyAnswered;
            return RedirectToAction(nameof(Index));
        }

        var clientName = $"{request.Client.FirstName} {request.Client.LastName}".Trim();
        // 683 (audit 2026-11-26, W11-10): a declined request is not mailed to an address suppressed for a hard bounce either.
        if (AppointmentMoveNotifier.AddressBounced(request.Client))
        {
            TempData["Warning"] = $"Request declined. No email was sent: an earlier email to {request.Client.Email} bounced, so iPro no longer sends to it. Let {request.Client.FirstName} know another way.";
            return RedirectToAction(nameof(Index));
        }
        if (!string.IsNullOrWhiteSpace(request.Client.Email))
        {
            // TODO 748 (X02-03): counted with the confirmations (Schedule); the request stays declined either way.
            if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, AgentId, AdviserSendAllowances.PortalRequestReply,
                    AdviserSendAllowances.PortalRequestRepliesAnHour, DateTime.UtcNow))
            {
                TempData["Warning"] = $"Request declined. No email was sent: {RepliesUsedUp} Let {request.Client.FirstName} know another way.";
                return RedirectToAction(nameof(Index));
            }

            var loginUrl = IPRO.Web.Infrastructure.ClientPortalUrls.LoginUrl(
                await IPRO.Web.Infrastructure.ClientPortalUrls.GetBaseUrlAsync(_db, AgentId, _configuration), AgentId, _configuration);
            var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == AgentId);
            // 542: a letter from the adviser -- greeted, signed, with the phone to call.
            var html = ClientLetter.Html(adviser, request.Client.FirstName, new[]
            {
                "Unfortunately your appointment request could not be scheduled at this time. Please reach out to your advisor directly or submit a new request with an alternate time.",
                $"You can submit a new request from your client portal: <a href=\"{loginUrl}\">{loginUrl}</a>"
            }, closing: ClientLetter.QuestionsLine(adviser));
            // 530: the adviser's business names the email, and replies go to the adviser.
            var business = AdviserSender.BusinessName(adviser);
            var subject = business.Length == 0 ? "Your appointment request was declined" : $"Your appointment request with {business} was declined";
            var result = await _email.SendDetailedAsync(request.Client.Email, clientName, subject, html, customArgs: AdviserSender.Tags(adviser, EmailStreams.Notify, AdviserSender.ForClient(request.Client.Id)), replyToEmail: AdviserSender.ReplyToEmail(adviser), replyToName: AdviserSender.ReplyToName(adviser));
            if (!result.Success)
            {
                TempData["Error"] = $"Request declined, but {request.Client.Email} could not be emailed: {result.Message} Let {request.Client.FirstName} know another way.";
                return RedirectToAction(nameof(Index));
            }
        }

        TempData["Success"] = "Request declined.";
        return RedirectToAction(nameof(Index));
    }
}
