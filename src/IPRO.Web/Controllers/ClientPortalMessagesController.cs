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
public class ClientPortalMessagesController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ClientPortalMessagesController> _logger;
    private int ClientId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public ClientPortalMessagesController(IPRODbContext db, IPackageEntitlementService entitlements, IEmailService email, IConfiguration configuration, ILogger<ClientPortalMessagesController> logger)
    {
        _db = db;
        _entitlements = entitlements;
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<IActionResult> Index()
    {
        ViewBag.AgentTimeZone = await IPRO.Web.Infrastructure.AgentTimeZoneHelper.ResolveForClientAsync(_db, ClientId);   // 639: the dates on the page
        var messages = await _db.PortalMessages
            .Where(m => m.ClientId == ClientId)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync();

        var unread = messages.Where(m => !m.IsFromClient && !m.IsReadByClient).ToList();
        foreach (var message in unread)
        {
            message.IsReadByClient = true;
        }
        if (unread.Count > 0)
        {
            await _db.SaveChangesAsync();
        }

        ViewBag.PortalReadOnly = await IPRO.Web.Infrastructure.ClientPortalActivity.IsReadOnlyAsync(_entitlements, User);
        return View(messages);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Send(string body)
    {
        // 598: read-only while the adviser's plan has no client portal.
        if (await IPRO.Web.Infrastructure.ClientPortalActivity.IsReadOnlyAsync(_entitlements, User))
        {
            TempData["Error"] = IPRO.Web.Infrastructure.ClientPortalActivity.ReadOnlyMessage;
            return RedirectToAction(nameof(Index));
        }

        // 683 (audit 2026-11-26, W03-02): a length and an hourly count (PortalMessage).
        var fitted = PortalMessage.Fit(body);
        if (fitted == null)
        {
            TempData["Error"] = $"That message is longer than {PortalMessage.MaxBodyLength:N0} characters. Send it in parts, or upload it as a document.";
            return RedirectToAction(nameof(Index));
        }
        body = fitted;
        if (string.IsNullOrWhiteSpace(body))
        {
            TempData["Error"] = "Enter a message before sending.";
            return RedirectToAction(nameof(Index));
        }
        var hourAgo = DateTime.UtcNow.AddHours(-1);
        if (await _db.PortalMessages.CountAsync(m => m.ClientId == ClientId && m.IsFromClient && m.CreatedAt >= hourAgo) >= PortalMessage.MaxFromClientPerHour)
        {
            TempData["Error"] = "You have sent a lot of messages in the last hour. Please wait a little before sending more, or contact your advisor directly.";
            return RedirectToAction(nameof(Index));
        }

        var client = await _db.Clients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == ClientId);
        var authorName = client == null ? "You" : $"{client.FirstName} {client.LastName}".Trim();

        _db.PortalMessages.Add(new PortalMessage
        {
            ClientId = ClientId,
            IsFromClient = true,
            AuthorName = authorName,
            Body = body,
            IsReadByAgent = false,
            IsReadByClient = true
        });
        await _db.SaveChangesAsync();
        await IPRO.Web.Infrastructure.ClientPortalActivity.NotifyAdviserAsync(_db, _email, _configuration, ClientId, IPRO.Web.Infrastructure.ClientPortalActivity.Kind.Message, _logger);

        TempData["Success"] = "Message sent.";
        return RedirectToAction(nameof(Index));
    }
}
