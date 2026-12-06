using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[AllowAnonymous]
[Route("testimonial")]
public class TestimonialRequestController : Controller
{
    private readonly IPRODbContext _db;

    public TestimonialRequestController(IPRODbContext db) => _db = db;

    internal const int BodyMaxLength = 4000;
    internal const string TooLongMessage = "Please keep your testimonial to 4,000 characters or fewer.";

    [HttpGet("{token}")]
    public async Task<IActionResult> Show(string token)
    {
        var submission = await LoadAsync(token);
        if (submission == null) return NotFound();

        var agent = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == submission.AgentUserId);
        ViewBag.Agent = agent;
        // 661: after the testimonial, the professional's Google review link -- when they saved one and turned
        // the requests on.
        if (!string.IsNullOrWhiteSpace(submission.Body) && agent != null)
        {
            var googleReview = await GoogleReviewPreference.GetAsync(_db, agent.Id, agent.BusinessType);
            if (googleReview.CanAsk) ViewBag.GoogleReviewUrl = googleReview.ReviewUrl;
        }
        return View(submission);
    }

    [HttpPost("{token}"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Submit(string token, string body, bool consentGiven)
    {
        var submission = await LoadAsync(token);
        if (submission == null) return NotFound();

        body = body?.Trim() ?? string.Empty;
        // 683 (audit 2026-11-26, W03-29): the 4,000-character limit was the box's alone (maxlength in Show.cshtml), so a
        // post made without the page could store any length on this public address. A line break counts once here,
        // as the browser counts it. The page comes back with the text and a message; nothing is saved.
        if (string.IsNullOrWhiteSpace(submission.Body) && body.Replace("\r\n", "\n").Length > BodyMaxLength)
        {
            ViewBag.Agent = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == submission.AgentUserId);
            ViewBag.Error = TooLongMessage;
            ViewBag.Body = body.Length > BodyMaxLength * 2 ? body[..(BodyMaxLength * 2)] : body;   // review: a hand-made post of megabytes is not sent back whole
            return View(nameof(Show), submission);
        }
        if (string.IsNullOrWhiteSpace(submission.Body) && !string.IsNullOrWhiteSpace(body) && consentGiven)
        {
            submission.Body = body;
            submission.SubmittedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }

        return RedirectToAction(nameof(Show), new { token });
    }

    private Task<TestimonialSubmission?> LoadAsync(string token) =>
        _db.TestimonialSubmissions.FirstOrDefaultAsync(t => t.RequestToken == token);
}
