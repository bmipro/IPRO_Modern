using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize(AuthenticationSchemes = "ClientPortal")]
public class ClientPortalAppointmentsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ClientPortalAppointmentsController> _logger;
    private int ClientId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public ClientPortalAppointmentsController(IPRODbContext db, IPackageEntitlementService entitlements, IEmailService email, IConfiguration configuration, ILogger<ClientPortalAppointmentsController> logger)
    {
        _db = db;
        _entitlements = entitlements;
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<IActionResult> Index()
    {
        // 597 (2026-10-24): "Upcoming" is the client's own appointments -- requests the adviser scheduled
        // and has not marked done. It used to list every open follow-up on the client's record, so a
        // client could read the adviser's private to-dos and life-event reminders by their titles.
        var agentTimeZone = await IPRO.Web.Infrastructure.AgentTimeZoneHelper.ResolveForClientAsync(_db, ClientId);
        // 683 (audit 2026-11-26, W03-28): only from the start of today on. An appointment the adviser never ticked
        // as done stayed under "Upcoming" for ever. DueAt is the adviser's own wall-clock time, so today is theirs.
        var startOfToday = IPRO.Web.Infrastructure.AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, agentTimeZone).Date;
        ViewBag.UpcomingAppointments = await (
            from r in _db.PortalAppointmentRequests.AsNoTracking()
            join f in _db.ClientFollowUps.AsNoTracking() on r.ClientFollowUpId equals (int?)f.Id
            where r.ClientId == ClientId && r.Status == PortalAppointmentRequestStatus.Scheduled
                && f.ClientId == ClientId && !f.IsCompleted
                && f.DueAt >= startOfToday
            orderby f.DueAt
            select new IPRO.Web.Models.PortalUpcomingAppointment(f.DueAt, r.Notes))
            .ToListAsync();

        var requests = await _db.PortalAppointmentRequests
            .AsNoTracking()
            .Where(r => r.ClientId == ClientId)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync();
        ViewBag.AgentTimeZone = agentTimeZone;   // 639: the dates on the page
        // 606: "Scheduled ... at" is the appointment's time now (a move in Google moves it), not the first one.
        ViewBag.AppointmentTimes = await IPRO.Web.Infrastructure.PortalAppointmentTimes.CurrentAsync(_db, requests);

        ViewBag.PortalReadOnly = await IPRO.Web.Infrastructure.ClientPortalActivity.IsReadOnlyAsync(_entitlements, User);

        // 658: the meetings they booked themselves, each with its own page to move or cancel it.
        var desk = HttpContext?.RequestServices?.GetService<IPRO.Web.Infrastructure.BookingDesk>();
        if (desk != null)
        {
            var booked = await _db.Bookings.AsNoTracking()
                .Where(b => b.ClientId == ClientId && b.Status == BookingStatus.Booked && b.StartsAt >= startOfToday)
                .OrderBy(b => b.StartsAt).ToListAsync();
            ViewBag.Bookings = booked.Select(b => (b, $"/PublicWebsite/Booking/{Uri.EscapeDataString(desk.Link(b))}")).ToList();
            ViewBag.CanBook = IPRO.Web.Infrastructure.ClientPortalActivity.AdviserId(User) is { } adviserId && await desk.OpenAsync(adviserId) != null;
        }
        return View(requests);
    }

    // 658: a signed-in client picks a time and it is booked.
    [HttpGet]
    public async Task<IActionResult> Book([FromServices] IPRO.Web.Infrastructure.BookingDesk desk, [FromServices] Microsoft.Extensions.Caching.Memory.IMemoryCache cache, int? kind, string? from, string? at)
    {
        if (await OpenPageAsync(desk) is not { } page) return RedirectToAction(nameof(Index));
        var picker = await IPRO.Web.Infrastructure.BookingPicker.BuildAsync(desk, cache, page, BookAddress, kind, from, at, DateTime.UtcNow);
        picker.ForClient = true;
        return View(picker);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Book([FromServices] IPRO.Web.Infrastructure.BookingDesk desk, [FromServices] Microsoft.Extensions.Caching.Memory.IMemoryCache cache, IPRO.Web.Models.BookingPersonForm form)
    {
        if (await OpenPageAsync(desk) is not { } page) return RedirectToAction(nameof(Index));
        var now = DateTime.UtcNow;
        var problem = "Please pick a time.";
        if (IPRO.Web.Infrastructure.BookingPicker.Time(form.At) is { } startsAt)
        {
            var client = await _db.Clients.AsNoTracking().FirstAsync(c => c.Id == ClientId);
            // 779-06: every booking made in the day, cancelled ones too. Counting only those still booked, a client
            // could book and cancel in a loop, each round emailing the adviser twice.
            var soon = await _db.Bookings.CountAsync(b => b.ClientId == ClientId && b.CreatedAt >= now.AddDays(-1));
            if (soon >= MostBookedADay) problem = "You have booked several meetings today already. Please send a request instead.";
            else
            {
                var outcome = await desk.BookAsync(page, form.Kind, startsAt,
                    new IPRO.Web.Infrastructure.BookingDesk.Person(client.Id, client.FirstName, client.LastName, client.Email, client.Phone ?? string.Empty), form.Note, now);
                if (outcome.Booking is { } booking)
                {
                    TempData["Success"] = $"Your meeting is booked for {booking.StartsAt:dddd, MMMM d 'at' h:mm tt}." + (outcome.EmailSent ? " We emailed you the details." : "");
                    return RedirectToAction(nameof(Index));
                }
                problem = outcome.Problem!;
                IPRO.Web.Infrastructure.BookingPicker.Forget(cache, page);
            }
        }
        var picker = await IPRO.Web.Infrastructure.BookingPicker.BuildAsync(desk, cache, page, BookAddress, form.Kind, null, form.At, now);
        picker.ForClient = true;
        picker.Person = form;
        picker.Problems.Add(problem);
        return View(picker);
    }

    public const int MostBookedADay = 5;
    private const string BookAddress = "/ClientPortalAppointments/Book";

    private async Task<IPRO.Web.Infrastructure.BookingDesk.Page?> OpenPageAsync(IPRO.Web.Infrastructure.BookingDesk desk) =>
        IPRO.Web.Infrastructure.ClientPortalActivity.AdviserId(User) is { } adviserId ? await desk.OpenAsync(adviserId) : null;

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RequestAppointment(string? notes, DateTime? preferredDate)
    {
        // 598: read-only while the adviser's plan has no client portal.
        if (await IPRO.Web.Infrastructure.ClientPortalActivity.IsReadOnlyAsync(_entitlements, User))
        {
            TempData["Error"] = IPRO.Web.Infrastructure.ClientPortalActivity.ReadOnlyMessage;
            return RedirectToAction(nameof(Index));
        }

        _db.PortalAppointmentRequests.Add(new PortalAppointmentRequest
        {
            ClientId = ClientId,
            Notes = PortalAppointmentRequest.FitNotes(notes),   // 683 (W03-03)
            PreferredDate = preferredDate
        });
        await _db.SaveChangesAsync();
        await IPRO.Web.Infrastructure.ClientPortalActivity.NotifyAdviserAsync(_db, _email, _configuration, ClientId, IPRO.Web.Infrastructure.ClientPortalActivity.Kind.AppointmentRequest, _logger);

        TempData["Success"] = "Your appointment request was sent.";
        return RedirectToAction(nameof(Index));
    }
}
