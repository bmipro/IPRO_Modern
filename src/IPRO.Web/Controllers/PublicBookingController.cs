using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IPRO.Web.Controllers;

// 658: the booking page anybody can open (an adviser's visitors), and the page behind the link in a booking's emails.
// Under /PublicWebsite, which every adviser's own address already answers. It shows free times and nothing about what
// fills the others. Opening a page never changes anything; only a button does.
[AllowAnonymous]
public class PublicBookingController : Controller
{
    public const int HoldsPerVisitorADay = 5;
    private static readonly char[] NotInAnAddress = { ' ', '\t', ',', ';', '<', '>', '(', ')', '"', '\\' };
    public const int EmailsPerMailboxADay = 3;   // on every adviser's page together, as the website forms' confirmations

    private readonly IPRODbContext _db;
    private readonly BookingDesk _desk;
    private readonly IMemoryCache _cache;

    public PublicBookingController(IPRODbContext db, BookingDesk desk, IMemoryCache cache)
    {
        _db = db;
        _desk = desk;
        _cache = cache;
    }

    [HttpGet("/PublicWebsite/Book/{key}")]
    public async Task<IActionResult> Book(string key, int? kind, string? from, string? at)
    {
        if (await _desk.OpenAsync(key) is not { } page) return await ClosedAsync();
        await WayBackAsync(page.Adviser.Id);
        return Show(await BookingPicker.BuildAsync(_desk, _cache, page, $"/PublicWebsite/Book/{key}", kind, from, at, DateTime.UtcNow));
    }

    [EnableRateLimiting(EndpointRateLimits.PublicForm)]
    [HttpPost("/PublicWebsite/Book/{key}"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Book(string key, BookingPersonForm form)
    {
        if (await _desk.OpenAsync(key) is not { } page) return await ClosedAsync();
        await WayBackAsync(page.Adviser.Id);
        if (!string.IsNullOrWhiteSpace(form.Website)) return Message("Please check your email", "We sent you a link to confirm your meeting.");   // the hidden field: a script

        var first = Clip(EmailSendText.CleanSubject(form.FirstName), 80);
        var last = Clip(EmailSendText.CleanSubject(form.LastName), 80);
        var email = Clip(form.Email, 200).ToLowerInvariant();
        var problems = new List<string>();
        if (first.Length == 0 || LooksLikeALink(first) || LooksLikeALink(last)) problems.Add("Name: please write your name only.");   // the name is in an email to an address nobody has confirmed
        if (email.Length == 0 || !new EmailAddressAttribute().IsValid(email) || email.IndexOfAny(NotInAnAddress) >= 0 || !email[(email.LastIndexOf('@') + 1)..].Contains('.')) problems.Add("Email: please enter an email address such as name@example.com.");
        if (!form.ConsentGiven) problems.Add("Please tick the box to agree, so we can book your meeting.");
        var startsAt = BookingPicker.Time(form.At);
        if (startsAt == null) problems.Add("Please pick a time.");

        var now = DateTime.UtcNow;
        if (problems.Count == 0)
        {
            var counter = _cache.GetOrCreate($"booking-holds:{RateLimitVisitor.Key(HttpContext)}", e => { e.AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1); return new int[1]; })!;
            var mailbox = _cache.GetOrCreate($"booking-mail:{CanonicalEmail.Canonical(email)}", e => { e.AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1); return new int[1]; })!;
            // 779-04: claimed first and given back when nothing came of it. Read first and counted after, posts sent
            // at the same moment all passed the check. 779-01: an email the provider refused stays counted.
            var claimed = Interlocked.Increment(ref counter[0]) <= HoldsPerVisitorADay & Interlocked.Increment(ref mailbox[0]) <= EmailsPerMailboxADay;
            if (!claimed)
            {
                Interlocked.Decrement(ref counter[0]);
                Interlocked.Decrement(ref mailbox[0]);
                problems.Add("You have asked for several meetings today already. Please call or email instead.");
            }
            else
            {
                var outcome = await _desk.BookAsync(page, form.Kind, startsAt!.Value, new BookingDesk.Person(null, first, last, email, Clip(form.Phone, 40)), form.Note, now);
                if (outcome.Booking == null && outcome.Problem != BookingDesk.NotSent)
                {
                    Interlocked.Decrement(ref counter[0]);
                    Interlocked.Decrement(ref mailbox[0]);
                }
                if (outcome.Booking != null)
                {
                    return Message("Please check your email", $"We sent a link to {email}. Press the button it leads to within 30 minutes to confirm your meeting. Until then the time is kept for you.");
                }
                problems.Add(outcome.Problem!);
                BookingPicker.Forget(_cache, page);
            }
        }
        var picker = await BookingPicker.BuildAsync(_desk, _cache, page, $"/PublicWebsite/Book/{key}", form.Kind, null, form.At, now);
        picker.Person = form;
        picker.Problems.AddRange(problems);
        return Show(picker);
    }

    // ---- the link in the emails --------------------------------------------------------------------------

    [HttpGet("/PublicWebsite/Booking/{link}")]
    public async Task<IActionResult> Manage(string link)
    {
        if (await _desk.FromLinkAsync(link) is not { } booking) return await ClosedAsync();
        return await ManageViewAsync(booking, link, null, null);
    }

    [EnableRateLimiting(EndpointRateLimits.PublicForm)]
    [HttpPost("/PublicWebsite/Booking/{link}/Confirm"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Confirm(string link)
    {
        if (await _desk.FromLinkAsync(link) is not { } booking) return await ClosedAsync();
        var outcome = await _desk.ConfirmAsync(booking, DateTime.UtcNow);
        return await ManageViewAsync(booking, link, outcome.Problem, outcome.Problem == null ? "Your meeting is booked." : null);
    }

    [EnableRateLimiting(EndpointRateLimits.PublicForm)]
    [HttpPost("/PublicWebsite/Booking/{link}/Cancel"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(string link)
    {
        if (await _desk.FromLinkAsync(link) is not { } booking) return await ClosedAsync();
        var outcome = await _desk.CancelAsync(booking, byPerson: true, DateTime.UtcNow);
        return await ManageViewAsync(booking, link, outcome.Problem, outcome.Problem == null ? "Your meeting is cancelled." : null);
    }

    [EnableRateLimiting(EndpointRateLimits.BookingMovePage)]   // 779-18
    [HttpGet("/PublicWebsite/Booking/{link}/Move")]
    public async Task<IActionResult> Move(string link, string? from, string? at)
    {
        if (await _desk.FromLinkAsync(link) is not { } booking) return await ClosedAsync();
        if (await _desk.OpenAsync(booking.AgentUserId) is not { } page) return await ClosedAsync();
        if (!BookingDesk.CanChange(booking, page.Adviser, DateTime.UtcNow)) return await ManageViewAsync(booking, link, BookingDesk.TooLate, null);
        await WayBackAsync(page.Adviser.Id);
        return Show(await BookingPicker.BuildMoveAsync(_desk, page, booking, $"/PublicWebsite/Booking/{Uri.EscapeDataString(link)}/Move", from, at, DateTime.UtcNow));
    }

    [EnableRateLimiting(EndpointRateLimits.PublicForm)]
    [HttpPost("/PublicWebsite/Booking/{link}/Move"), ValidateAntiForgeryToken]
    public async Task<IActionResult> MoveTo(string link, string? at)
    {
        if (await _desk.FromLinkAsync(link) is not { } booking) return await ClosedAsync();
        if (BookingPicker.Time(at) is not { } startsAt) return Redirect($"/PublicWebsite/Booking/{Uri.EscapeDataString(link)}/Move");
        var outcome = await _desk.MoveAsync(booking, startsAt, DateTime.UtcNow);
        return await ManageViewAsync(booking, link, outcome.Problem, outcome.Problem == null ? "Your meeting has moved." : null);
    }

    // The meeting as a calendar file: every calendar app opens one.
    [HttpGet("/PublicWebsite/Booking/{link}/Calendar")]
    public async Task<IActionResult> Calendar(string link)
    {
        if (await _desk.FromLinkAsync(link) is not { Status: BookingStatus.Booked } booking) return await ClosedAsync();
        var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == booking.AgentUserId);
        NoIndex();
        return File(Encoding.UTF8.GetBytes(BookingCalendarFile.Text(booking, adviser!, DateTime.UtcNow)), "text/calendar; charset=utf-8", "meeting.ics");
    }

    private async Task<IActionResult> ManageViewAsync(Booking booking, string link, string? problem, string? done)
    {
        var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == booking.AgentUserId);
        if (adviser == null) return await ClosedAsync();
        var canChange = BookingDesk.CanChange(booking, adviser, DateTime.UtcNow);
        var canMove = canChange && await _desk.OpenAsync(booking.AgentUserId) != null;   // switched off: no times to pick from
        await WayBackAsync(booking.AgentUserId);
        NoIndex();
        return View("~/Views/PublicBooking/Manage.cshtml", new BookingManageModel(booking, AdviserSender.BusinessName(adviser), adviser.Phone, adviser.Email,
            BookingEmails.ZoneName(adviser.TimeZone), Uri.EscapeDataString(link), canChange, canMove, problem, done));
    }

    private IActionResult Show(BookingPickerModel model)
    {
        NoIndex();
        return View("~/Views/PublicBooking/Book.cshtml", model);
    }

    private IActionResult Message(string title, string text)
    {
        NoIndex();
        return View("~/Views/PublicBooking/Message.cshtml", (title, text));
    }

    private async Task<IActionResult> ClosedAsync()
    {
        Response.StatusCode = 404;
        await WayBackAsync(null);
        return Message("Booking is not available", "This link does not lead to a booking page any more. Please call or email instead.");
    }

    // 777: no booking screen had a way out; after "Please check your email" the visitor sat at a dead end. Every screen now
    // ends with a link to the adviser's website. On the adviser's own address or free address that is the home page of the
    // site being read. On iPro's shared address it is the adviser's own domain when one is serving, and no link otherwise:
    // the home page there is iPro's, not the adviser's.
    public const string WayBackKey = "BookingWayBack";

    private async Task WayBackAsync(int? agentId)
    {
        var configuration = HttpContext.RequestServices?.GetService(typeof(IConfiguration)) as IConfiguration;
        if (configuration == null) return;
        // An adviser who keeps their own website (646) has no iPro site to go back to: the link is their own website's
        // address, and with no address saved there is no link (the home page of their free address is only a card).
        if (agentId is { } keeper && await OwnWebsitePreference.GetAsync(_db, keeper) is { } own)
        {
            if (AgentOwnWebsite.NormalizeUrl(own.WebsiteUrl) is { } theirs) ViewData[WayBackKey] = theirs;
            return;
        }
        if (!PlatformSeoFiles.IsPlatformOrAlias(configuration, Request.Host.Host)) { ViewData[WayBackKey] = "/"; return; }
        if (agentId is not { } id) return;
        var home = (await ClientPortalUrls.GetBaseUrlAsync(_db, id, configuration)).TrimEnd('/');
        if (!string.Equals(home, WebAppUrlHelper.GetWebAppBaseUrl(configuration).TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) ViewData[WayBackKey] = home + "/";
    }

    private void NoIndex()
    {
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        // The link is the key to the booking, so only the site's name goes along, never the address. Not "no-referrer": the
        // browser then sends "Origin: null" with a form, and a sign-in or firewall in front of the site refuses it (403 on staging).
        Response.Headers["Referrer-Policy"] = "strict-origin";
        Response.Headers["Cache-Control"] = "no-store";
    }

    private static bool LooksLikeALink(string name) =>
        name.Contains("://", StringComparison.Ordinal) || name.Contains("www.", StringComparison.OrdinalIgnoreCase) || name.Contains('/') || name.Contains('@');

    private static string Clip(string? value, int most)
    {
        var text = value?.Trim() ?? string.Empty;
        return text.Length <= most ? text : text[..most];
    }
}
