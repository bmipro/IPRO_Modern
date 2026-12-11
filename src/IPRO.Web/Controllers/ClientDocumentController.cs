using System.Security.Claims;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[AllowAnonymous]
[Route("invoice")]
public class ClientDocumentController : Controller
{
    private readonly IPRODbContext _db;

    public ClientDocumentController(IPRODbContext db) => _db = db;

    [HttpGet("{token}")]
    public async Task<IActionResult> Show(string token)
    {
        var invoice = await LoadAsync(token);
        if (invoice == null) return NotFound();
        // 683 (audit 2026-11-26, W02-20): the page carries the client's name, address and amounts, so no search engine keeps it.
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";

        // 683 (audit 2026-11-26, W02-21): opening the page no longer counts as a view. Mail gateways and link previews
        // fetch every link in a delivered email, so an invoice read "viewed" seconds after it was sent though nobody
        // had opened it. The view is recorded by Seen, which the page's own script calls once it has loaded in a browser.

        ViewBag.Agent = invoice.AgentUser;
        // 515: the adviser's website logo brands the document, when they have one.
        ViewBag.LogoUrl = await _db.AgentWebsites.AsNoTracking().Where(w => w.AgentUserId == invoice.AgentUserId).Select(w => w.LogoUrl).FirstOrDefaultAsync();
        ViewBag.IsPublicView = true;
        // 527 (2026-09-28): a Pay button per method the adviser entered on the Payments page; with none,
        // the Profile's single link from before, exactly as it always showed.
        var methods = await _db.AgentPaymentMethods.AsNoTracking().Where(m => m.AgentUserId == invoice.AgentUserId).ToListAsync();
        ViewBag.PayOptions = PaymentMethodLinks.OptionsFor(methods, invoice.AgentUser.DefaultPaymentLink, invoice);
        return View(invoice);
    }

    // 452: the client opening the document is the strongest "they received it" signal there is, and it needs nothing
    // from the mail provider. The agent opening their own public link from the portal is a preview, not a view.
    // 683 (audit 2026-11-26, W02-21): called by the page's script after it loads (Views/ClientDocument/Show.cshtml),
    // never by the GET a link checker makes. Answers nothing either way.
    // Review fix (batch 23): limited like a poll vote (an anonymous post that only counts), and a view in the first
    // minute after the invoice was sent is not counted: mail gateways that run the page's script open it on arrival,
    // as the first-minute rule for email opens and clicks says (EmailTrackingController.ArrivalCheckWindow, W06-13).
    // X02-06: no form token. The client has no sign-in here to borrow; the invoice's own link token is the key, and the
    // page's script (fetch, no token) calls this.
    [HttpPost("{token}/seen")]
    [EnableRateLimiting(EndpointRateLimits.PollVote)]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Seen(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return NoContent();
        var invoice = await _db.ClientInvoices.FirstOrDefaultAsync(i => i.ViewToken == token);
        if (invoice != null && !IsOwningAgent(invoice) && !OnArrival(invoice.SentAt, DateTime.UtcNow))
        {
            var now = DateTime.UtcNow;
            invoice.FirstViewedAt ??= now;
            invoice.LastViewedAt = now;
            invoice.ViewCount++;
            await _db.SaveChangesAsync();
        }
        return NoContent();
    }

    // X02-06: no form token, as Seen: the estimate's link token is the key (the page's two buttons post without one).
    [HttpPost("{token}/approve")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Approve(string token)
    {
        var invoice = await LoadAsync(token);
        if (invoice == null) return NotFound();

        if (invoice.DocumentType == ClientInvoiceDocumentType.Estimate && invoice.Status == ClientInvoiceStatus.Sent)
        {
            invoice.Status = ClientInvoiceStatus.Approved;
            invoice.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }

        return RedirectToAction(nameof(Show), new { token });
    }

    // X02-06: no form token, as Approve: the estimate's link token is the key.
    [HttpPost("{token}/decline")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Decline(string token)
    {
        var invoice = await LoadAsync(token);
        if (invoice == null) return NotFound();

        if (invoice.DocumentType == ClientInvoiceDocumentType.Estimate && invoice.Status == ClientInvoiceStatus.Sent)
        {
            invoice.Status = ClientInvoiceStatus.Declined;
            invoice.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }

        return RedirectToAction(nameof(Show), new { token });
    }

    internal static bool OnArrival(DateTime? sentAt, DateTime now) =>
        sentAt.HasValue && now - sentAt.Value < EmailTrackingController.ArrivalCheckWindow;

    private bool IsOwningAgent(ClientInvoice invoice) =>
        User?.Identity?.IsAuthenticated == true
        && int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var agentId)
        && agentId == invoice.AgentUserId;

    private Task<ClientInvoice?> LoadAsync(string token) =>
        _db.ClientInvoices
            .Include(i => i.LineItems)
            .Include(i => i.Client)
            .Include(i => i.AgentUser)
            .FirstOrDefaultAsync(i => i.ViewToken == token);
}
