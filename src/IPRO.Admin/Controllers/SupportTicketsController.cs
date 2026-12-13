using System.Security.Claims;
using IPRO.Admin.Infrastructure;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace IPRO.Admin.Controllers;

[Authorize(Policy = "AdminAccess")]
public class SupportTicketsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly ILogger<SupportTicketsController> _logger;
    private readonly IAdminAuditLogService _auditLog;

    private readonly IConfiguration _configuration;

    public SupportTicketsController(IPRODbContext db, IEmailService email, ILogger<SupportTicketsController> logger, IAdminAuditLogService auditLog, IConfiguration configuration)
    {
        _configuration = configuration;
        _db = db;
        _email = email;
        _logger = logger;
        _auditLog = auditLog;
    }

    private string CurrentAdminName => User.FindFirst("FullName")?.Value ?? User.Identity?.Name ?? "Support";
    private int CurrentAdminId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
    private string CurrentAdminUsername => User.Identity?.Name ?? "unknown";

    public async Task<IActionResult> Index(string status = "all", string? search = null, int page = 1)
    {
        const int pageSize = 25;
        page = Math.Max(1, page);
        search = search?.Trim();
        status = NormalizeStatusFilter(status);

        var query = _db.SupportTickets.AsNoTracking().Include(t => t.AgentUser).AsQueryable();

        query = status switch
        {
            "open" => query.Where(t => t.Status == SupportTicketStatus.Open),
            "inprogress" => query.Where(t => t.Status == SupportTicketStatus.InProgress),
            "resolved" => query.Where(t => t.Status == SupportTicketStatus.Resolved),
            "closed" => query.Where(t => t.Status == SupportTicketStatus.Closed),
            _ => query
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(t =>
                t.Subject.Contains(search) ||
                t.AgentUser.FirstName.Contains(search) ||
                t.AgentUser.LastName.Contains(search) ||
                t.AgentUser.Email.Contains(search));
        }

        var totalCount = await query.CountAsync();
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        page = Math.Min(page, totalPages);

        var tickets = await query
            .OrderByDescending(t => t.LastMessageAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        ViewBag.Status = status;
        ViewBag.Search = search;
        ViewBag.Page = page;
        ViewBag.TotalPages = totalPages;
        ViewBag.TotalCount = totalCount;
        ViewBag.UnreadCount = await _db.SupportTickets.CountAsync(t => t.HasUnreadForAdmin);
        // 502: ticket times in the platform's zone, with the label the header clock uses.
        ViewBag.Zone = AdminClock.Zone(_configuration);

        return View(tickets);
    }

    public async Task<IActionResult> Details(int id)
    {
        var ticket = await _db.SupportTickets
            .Include(t => t.AgentUser)
            .Include(t => t.Messages.OrderBy(m => m.CreatedAt))
            .FirstOrDefaultAsync(t => t.Id == id);
        if (ticket == null) return NotFound();

        if (ticket.HasUnreadForAdmin)
        {
            ticket.HasUnreadForAdmin = false;
            await _db.SaveChangesAsync();
        }

        ViewBag.Zone = AdminClock.Zone(_configuration);
        return View(ticket);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reply(int id, string body)
    {
        var ticket = await _db.SupportTickets.Include(t => t.AgentUser).FirstOrDefaultAsync(t => t.Id == id);
        if (ticket == null) return NotFound();

        body = body?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(body))
        {
            TempData["Error"] = "Enter a message before sending.";
            return RedirectToAction(nameof(Details), new { id });
        }

        _db.SupportTicketMessages.Add(new SupportTicketMessage
        {
            SupportTicketId = ticket.Id,
            IsFromAdmin = true,
            AuthorName = CurrentAdminName,
            Body = body
        });

        var now = DateTime.UtcNow;
        ticket.HasUnreadForAgent = true;
        ticket.UpdatedAt = now;
        ticket.LastMessageAt = now;
        if (ticket.Status is SupportTicketStatus.Resolved or SupportTicketStatus.Closed)
        {
            ticket.Status = SupportTicketStatus.Open;
        }
        else if (ticket.Status == SupportTicketStatus.Open)
        {
            ticket.Status = SupportTicketStatus.InProgress;
        }

        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "SupportTicketReply", $"Replied to ticket #{ticket.Id} ('{ticket.Subject}')");
        // 683 (audit 2026-11-26, A02-21): the admin is told when the email to the adviser did not go out. A send that
        // failed without throwing was not logged, and "Reply sent." made support believe the adviser had been told.
        if (!await NotifyAgentAsync(ticket, body))
        {
            TempData["Warning"] = "Reply saved, but the email telling the adviser did NOT go out. They will see the reply when they open Support in their portal; if it is urgent, phone them.";
            return RedirectToAction(nameof(Details), new { id });
        }

        TempData["Success"] = "Reply sent.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetStatus(int id, string status)
    {
        var ticket = await _db.SupportTickets.FirstOrDefaultAsync(t => t.Id == id);
        if (ticket == null) return NotFound();

        // 683 (audit 2026-11-26, A02-23): only the four statuses there are. TryParse takes any number, and "7" was saved:
        // the ticket fell out of every status filter and the adviser read "7".
        if (!Enum.TryParse<SupportTicketStatus>(status, out var parsed) || !Enum.IsDefined(parsed))
        {
            return BadRequest();
        }

        ticket.Status = parsed;
        ticket.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "SupportTicketSetStatus", $"Ticket #{ticket.Id} status set to {parsed}");

        TempData["Success"] = $"Ticket status set to {parsed}.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // True when the adviser was emailed.
    private async Task<bool> NotifyAgentAsync(SupportTicket ticket, string body)
    {
        if (string.IsNullOrWhiteSpace(ticket.AgentUser?.Email))
        {
            _logger.LogWarning("Ticket {TicketId}: adviser {AgentUserId} has no email address, so the reply was not emailed", ticket.Id, ticket.AgentUserId);
            return false;
        }

        try
        {
            // 453 (2026-09-02): the agent's natural move is to hit Reply, which lands in a mailbox
            // nobody reads as a ticket. Say so, and give the two ways back in: the sign-in page and
            // the ticket itself. Both are on the portal host (App:BaseUrl); /Account/Login is a
            // never-shadowed path so it is correct on every host.
            var baseUrl = IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(_configuration);
            var loginUrl = $"{baseUrl}/Account/Login";
            var ticketUrl = $"{baseUrl}/portal/Support/Details/{ticket.Id}";
            var html = $"""
                <p>Support replied to your ticket: <strong>{System.Net.WebUtility.HtmlEncode(ticket.Subject)}</strong></p>
                <p>{System.Net.WebUtility.HtmlEncode(body).Replace("\n", "<br>")}</p>
                <p style="margin-top:20px"><a href="{ticketUrl}" style="display:inline-block;padding:10px 16px;background:#1457d9;color:white;text-decoration:none;border-radius:6px">Open your ticket</a></p>
                <p style="margin-top:18px;padding-top:12px;border-top:1px solid #dce4ef;color:#64748b;font-size:13px">
                  Please do not reply to this email. To continue this conversation, sign in to your portal at
                  <a href="{loginUrl}">{loginUrl}</a> and open <strong>Support &rsaquo; My Tickets</strong>, or use the button above.
                </p>
                """;
            var result = await _email.SendDetailedAsync(ticket.AgentUser.Email, $"{ticket.AgentUser.FirstName} {ticket.AgentUser.LastName}".Trim(), $"[Ticket #{ticket.Id}] {ticket.Subject}", html);
            if (!result.Success)
            {
                // TODO 748 (X04-03): the log gets the provider's own answer, not the sentence an adviser reads.
                _logger.LogWarning("Failed to notify agent {AgentUserId} of reply on ticket {TicketId}: {Reason}", ticket.AgentUserId, ticket.Id, result.DetailOrMessage);
            }
            return result.Success;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to notify agent {AgentUserId} of reply on ticket {TicketId}", ticket.AgentUserId, ticket.Id);
            return false;
        }
    }

    private static string NormalizeStatusFilter(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "open" => "open",
        "inprogress" => "inprogress",
        "resolved" => "resolved",
        "closed" => "closed",
        _ => "all"
    };
}
