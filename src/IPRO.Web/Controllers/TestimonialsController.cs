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

[Authorize]
public class TestimonialsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly IPRO.Business.Services.IEmailConsentService _consent;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public TestimonialsController(IPRODbContext db, IPackageEntitlementService entitlements, IEmailService email, IConfiguration configuration, IPRO.Business.Services.IEmailConsentService consent)
    {
        _db = db;
        _entitlements = entitlements;
        _email = email;
        _configuration = configuration;
        _consent = consent;
    }

    public async Task<IActionResult> Index(string status = "pending")
    {
        var access = await RequireTestimonialAccessAsync();
        if (access != null) return access;

        status = status?.Trim().ToLowerInvariant() ?? "pending";
        var query = _db.TestimonialSubmissions.Where(t => t.AgentUserId == AgentId && t.Body != "");
        query = status switch
        {
            "approved" => query.Where(t => t.Status == TestimonialStatus.Approved),
            "rejected" => query.Where(t => t.Status == TestimonialStatus.Rejected),
            "all" => query,
            _ => query.Where(t => t.Status == TestimonialStatus.Pending)
        };

        ViewBag.Status = status;
        ViewBag.AgentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);   // 639: the dates on the page
        return View(await query.OrderByDescending(t => t.SubmittedAt).ToListAsync());
    }

    public async Task<IActionResult> Edit(int id)
    {
        var access = await RequireTestimonialAccessAsync();
        if (access != null) return access;

        var testimonial = await _db.TestimonialSubmissions.FirstOrDefaultAsync(t => t.Id == id && t.AgentUserId == AgentId);
        if (testimonial == null) return NotFound();
        ViewBag.AgentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);   // 639: the dates on the page
        return View(testimonial);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, string firstName, string lastName, string body)
    {
        var access = await RequireTestimonialAccessAsync();
        if (access != null) return access;

        var testimonial = await _db.TestimonialSubmissions.FirstOrDefaultAsync(t => t.Id == id && t.AgentUserId == AgentId);
        if (testimonial == null) return NotFound();

        firstName = firstName?.Trim() ?? string.Empty;
        lastName = lastName?.Trim() ?? string.Empty;
        body = body?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(body))
        {
            TempData["Error"] = "Testimonial text is required.";
            return View(testimonial);
        }

        testimonial.FirstName = firstName;
        testimonial.LastName = lastName;
        testimonial.Body = body;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Testimonial updated.";
        return RedirectToAction(nameof(Index), new { status = testimonial.Status.ToString().ToLowerInvariant() });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Approve(int id)
    {
        var access = await RequireTestimonialAccessAsync();
        if (access != null) return access;

        var testimonial = await _db.TestimonialSubmissions.FirstOrDefaultAsync(t => t.Id == id && t.AgentUserId == AgentId);
        if (testimonial == null) return NotFound();

        testimonial.Status = TestimonialStatus.Approved;
        testimonial.ReviewedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Testimonial approved and now visible on your site.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reject(int id)
    {
        var access = await RequireTestimonialAccessAsync();
        if (access != null) return access;

        var testimonial = await _db.TestimonialSubmissions.FirstOrDefaultAsync(t => t.Id == id && t.AgentUserId == AgentId);
        if (testimonial == null) return NotFound();

        testimonial.Status = TestimonialStatus.Rejected;
        testimonial.ReviewedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Testimonial rejected.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var access = await RequireTestimonialAccessAsync();
        if (access != null) return access;

        var testimonial = await _db.TestimonialSubmissions.FirstOrDefaultAsync(t => t.Id == id && t.AgentUserId == AgentId);
        if (testimonial == null) return NotFound();

        _db.TestimonialSubmissions.Remove(testimonial);
        await _db.SaveChangesAsync();

        TempData["Warning"] = "Testimonial deleted.";
        return RedirectToAction(nameof(Index));
    }

    // TODO 748 (X02-03): what a second press within two minutes is told, in the words the portal invitation uses.
    internal const string RequestedAMomentAgo = "A testimonial request was emailed to this client a moment ago. Please wait two minutes before sending another.";

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RequestFromClient(int clientId)
    {
        var access = await RequireTestimonialAccessAsync();
        if (access != null) return access;

        var client = await _db.Clients.Include(c => c.AgentUser).FirstOrDefaultAsync(c => c.Id == clientId && c.AgentUserId == AgentId);
        if (client == null) return NotFound();
        if (string.IsNullOrWhiteSpace(client.Email))
        {
            TempData["Error"] = "This client has no email address on file.";
            return RedirectToAction("Details", "Clients", new { id = clientId });
        }

        // JOBS-10 (fixed 2026-08-20): testimonial requests used to skip the consent check entirely
        // -- the ONLY sender that did -- so an opted-out client could still receive one. Rule 7:
        // IsSuppressed is the single decision point, and the TestimonialRequest channel had existed
        // unused since the consent system was built.
        if (_consent.IsSuppressed(client, IPRO.Business.Services.EmailChannel.TestimonialRequest))
        {
            TempData["Warning"] = "This client has unsubscribed from email, so a testimonial request was not sent.";
            return RedirectToAction("Details", "Clients", new { id = clientId });
        }

        // TODO 748 (X02-03): one client is not emailed a testimonial request again within two minutes of the last
        // one. The hour's sixty did not stop sixty going to ONE person. Their two minutes are claimed on a row of
        // their own (TestimonialRequestTo), before the hour's allowance, so a refused press costs none of it.
        var sameClient = AdviserSendAllowances.TestimonialRequestTo(clientId);
        if (!await AdviserSendAllowances.TryTakeSameRecipientAsync(_db, AgentId, sameClient, DateTime.UtcNow))
        {
            TempData["Error"] = RequestedAMomentAgo;
            return RedirectToAction("Details", "Clients", new { id = clientId });
        }

        // 683 (X02-03): sixty requests an hour for the account, asked when an email is about to go. A send the
        // provider then refuses still counts.
        if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, AgentId, AdviserSendAllowances.TestimonialRequest,
                AdviserSendAllowances.TestimonialRequestsAnHour, DateTime.UtcNow))
        {
            // Nothing went to this client, so their two minutes are given back.
            await AdviserSendAllowances.GiveBackAsync(_db, AgentId, sameClient);
            TempData["Error"] = AdviserSendAllowances.HourlyRefusal(AdviserSendAllowances.TestimonialRequestsAnHour, "testimonial requests");
            return RedirectToAction("Details", "Clients", new { id = clientId });
        }

        var submission = await _db.TestimonialSubmissions.FirstOrDefaultAsync(t =>
            t.ClientId == clientId && t.AgentUserId == AgentId && t.Status == TestimonialStatus.Pending && t.Body == "");
        if (submission == null)
        {
            submission = new TestimonialSubmission
            {
                AgentUserId = AgentId,
                ClientId = clientId,
                FirstName = client.FirstName,
                LastName = client.LastName,
                Email = client.Email,
                Body = string.Empty,
                Status = TestimonialStatus.Pending,
                SubmittedAt = DateTime.UtcNow,
                RequestToken = Guid.NewGuid().ToString("N")
            };
            _db.TestimonialSubmissions.Add(submission);
        }
        await _db.SaveChangesAsync();

        var requestUrl = $"{PortalUrlHelper.GetAgentPortalBaseUrl(_configuration)}/testimonial/{submission.RequestToken}";
        var companyName = AdviserSender.BusinessName(client.AgentUser);   // 530: the person when no business is on file
        // 542: a letter from the adviser, greeted and signed. The footer below gives the address and
        // "Sent with iPro", so the letter leaves both to it.
        var html = ClientLetter.Html(client.AgentUser, client.FirstName,
            new[] { $"{System.Net.WebUtility.HtmlEncode(companyName)} would love to hear about your experience. Would you mind sharing a quick testimonial? It takes a minute or two." },
            "Share Your Feedback", requestUrl, "Thank you for your time.", withAddress: false, sentWith: false);
        // JOBS-10: the request now carries the standard List-Unsubscribe header like every other
        // client-facing sender, so "this is spam" has a working alternative.
        var unsubscribeUrl = _consent.BuildPreferencesUrl(await _consent.GetOrCreateTokenAsync(client));
        // 533: and the visible footer every marketing email closes with -- the business, its mailing
        // address, the way out, and iPro sending on its behalf.
        html = SenderFooter.AppendHtml(html, client.AgentUser, unsubscribeUrl, SenderFooterKind.Client);
        var result = await _email.SendDetailedAsync(client.Email, $"{client.FirstName} {client.LastName}".Trim(), $"{companyName} would love your feedback", html, customArgs: AdviserSender.Tags(client.AgentUser, EmailStreams.Notify, AdviserSender.ForClient(client.Id)), replyToEmail: AdviserSender.ReplyToEmail(client.AgentUser), replyToName: AdviserSender.ReplyToName(client.AgentUser), listUnsubscribeUrl: unsubscribeUrl);
        if (!result.Success)
        {
            // 454: no "sent" banner for a request that never left.
            // TODO 748 (X02-03): and it does not hold the next one back: the adviser corrects the address and tries
            // again, as with an invitation that could not be emailed. The hour's count keeps it, as before.
            await AdviserSendAllowances.GiveBackAsync(_db, AgentId, sameClient);
            TempData["Error"] = $"The testimonial request could not be sent to {client.Email}: {result.Message} Check the address and try again.";
            return RedirectToAction("Details", "Clients", new { id = clientId });
        }

        TempData["Success"] = $"Testimonial request sent to {client.Email}.";
        return RedirectToAction("Details", "Clients", new { id = clientId });
    }

    // 661: "Ask for a Google review" on a client's page -- one email with the professional's own Google review
    // link, the same letter, footer and consent check as the testimonial request above.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AskForGoogleReview(int clientId)
    {
        var access = await RequireTestimonialAccessAsync();
        if (access != null) return access;

        var client = await _db.Clients.Include(c => c.AgentUser).FirstOrDefaultAsync(c => c.Id == clientId && c.AgentUserId == AgentId);
        if (client == null) return NotFound();
        var back = RedirectToAction("Details", "Clients", new { id = clientId });

        var settings = await GoogleReviewPreference.GetAsync(_db, AgentId, client.AgentUser.BusinessType);
        if (!settings.CanAsk)
        {
            TempData["Error"] = "Add your Google review link and turn on Google review requests in your Profile first.";
            return back;
        }
        if (string.IsNullOrWhiteSpace(client.Email))
        {
            TempData["Error"] = "This client has no email address on file.";
            return back;
        }
        // Rule 7: the same channel as the testimonial request -- a one-to-one ask about the client's experience.
        if (_consent.IsSuppressed(client, IPRO.Business.Services.EmailChannel.TestimonialRequest))
        {
            TempData["Warning"] = "This client has unsubscribed from email, so a Google review request was not sent.";
            return back;
        }
        var lastAsked = await GoogleReviewPreference.LastAskedAsync(_db, AgentId, clientId);
        if (lastAsked.HasValue && DateTime.UtcNow - lastAsked.Value < GoogleReviews.RepeatGap)
        {
            TempData["Warning"] = $"{client.FirstName} was asked for a Google review less than a day ago, so it was not sent again.";
            return back;
        }
        // 683 (X02-03): the same shape as the testimonial request, with its own sixty an hour for the account.
        if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, AgentId, AdviserSendAllowances.GoogleReviewRequest,
                AdviserSendAllowances.GoogleReviewRequestsAnHour, DateTime.UtcNow))
        {
            TempData["Error"] = AdviserSendAllowances.HourlyRefusal(AdviserSendAllowances.GoogleReviewRequestsAnHour, "Google review requests");
            return back;
        }

        var companyName = AdviserSender.BusinessName(client.AgentUser);
        var encodedCompany = System.Net.WebUtility.HtmlEncode(companyName);
        var html = ClientLetter.Html(client.AgentUser, client.FirstName,
            new[]
            {
                $"Thank you for choosing {encodedCompany}. If you have a minute, a short Google review would mean a lot to us, and it helps other people find us.",
                "The button below opens Google's review box for our business."
            },
            "Leave a Google review", System.Net.WebUtility.HtmlEncode(settings.ReviewUrl!), "Thank you for your time.", withAddress: false, sentWith: false);
        var unsubscribeUrl = _consent.BuildPreferencesUrl(await _consent.GetOrCreateTokenAsync(client));
        html = SenderFooter.AppendHtml(html, client.AgentUser, unsubscribeUrl, SenderFooterKind.Client);
        var result = await _email.SendDetailedAsync(client.Email, $"{client.FirstName} {client.LastName}".Trim(), $"Would you review {companyName} on Google?", html, customArgs: AdviserSender.Tags(client.AgentUser, EmailStreams.Notify, AdviserSender.ForClient(client.Id)), replyToEmail: AdviserSender.ReplyToEmail(client.AgentUser), replyToName: AdviserSender.ReplyToName(client.AgentUser), listUnsubscribeUrl: unsubscribeUrl);
        if (!result.Success)
        {
            TempData["Error"] = $"The Google review request could not be sent to {client.Email}: {result.Message} Check the address and try again.";
            return back;
        }

        _db.ClientGoogleReviewRequests.Add(new ClientGoogleReviewRequest { AgentUserId = AgentId, ClientId = clientId, SentAt = DateTime.UtcNow });
        await _db.SaveChangesAsync();
        TempData["Success"] = $"Google review request sent to {client.Email}.";
        return back;
    }

    private async Task<IActionResult?> RequireTestimonialAccessAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.TestimonialManager);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }
}
