using IPRO.Billing;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Admin.Controllers;

[Authorize(Policy = "AdminAccess")]
public class AdminDashboardController : Controller
{
    private readonly IAgentService _agents;
    private readonly IUnitOfWork _uow;
    private readonly IPRODbContext _db;

    public AdminDashboardController(IAgentService agents, IUnitOfWork uow, IPRODbContext db)
    { _agents = agents; _uow = uow; _db = db; }

    public async Task<IActionResult> Index()
    {
        // 683 (audit 2026-11-26, A01-25): the counts are the database's, and only the eight rows shown are read. Every
        // adviser, every subscription and every paid invoice was loaded whole on each visit to this first page, to show
        // four numbers and two short lists.
        ViewBag.TotalAgents    = await _db.AgentUsers.AsNoTracking().CountAsync();
        ViewBag.ActiveAgents   = await _db.AgentUsers.AsNoTracking().CountAsync(a => a.IsActive);
        ViewBag.ActiveSubs     = await _db.Billings.AsNoTracking().CountAsync(b => b.Status == BillingStatus.Active);
        ViewBag.TotalClients   = await _uow.Clients.CountAsync();
        ViewBag.RecentAgents   = await _db.AgentUsers.AsNoTracking().OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).Take(8).ToListAsync();

        // 453 (2026-09-02): support requests are the first thing on the dashboard, so a ticket
        // cannot wait unnoticed on its own page. Unanswered ones first, then the longest-waiting.
        var openStatuses = new[] { SupportTicketStatus.Open, SupportTicketStatus.InProgress };
        ViewData["OpenTickets"] = await _db.SupportTickets.AsNoTracking()
            .Include(t => t.AgentUser)
            .Where(t => openStatuses.Contains(t.Status))
            .OrderByDescending(t => t.HasUnreadForAdmin)
            .ThenBy(t => t.LastMessageAt)
            .Take(10)
            .ToListAsync();
        ViewData["OpenTicketCount"] = await _db.SupportTickets.CountAsync(t => openStatuses.Contains(t.Status));
        ViewData["AwaitingReplyCount"] = await _db.SupportTickets.CountAsync(t => openStatuses.Contains(t.Status) && t.HasUnreadForAdmin);

        if (User.HasClaim("Role", AdminRoles.SuperAdmin))
        {
            // Decision 47 (2026-12-06), 683 (A02-19): the revenue tile and the recent invoices are the company's books,
            // so they are worked out and shown for the Super Admin role only (the view leaves them out for others).
            // 683 (A01-25): the tile is Revenue's own "Net revenue" for the last 30 days (RevenueFigures): credit notes
            // come off and the sandbox test packages are left out. It summed every paid invoice, test packages included,
            // and took off PayPal's refunds only (decision 44), so it did not agree with the report.
            ViewBag.MonthRevenue   = await RevenueFigures.NetSinceAsync(_db, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);
            ViewBag.RecentInvoices = await _db.Invoices.AsNoTracking().Where(i => i.IsPaid)
                                  .OrderByDescending(i => i.IssuedAt).ThenByDescending(i => i.Id).Take(8).ToListAsync();

            // 532: Refer a Friend -- the exceptions only (the owner's "Needs attention" count), and rewards ready
            // to refund at PayPal.
            ViewBag.ReferralsNeedingAttention = await ReferralProgram.NeedingAttention(_db).CountAsync();
            ViewBag.ReferralRewardsToRefund = await _db.Referrals.CountAsync(r => r.Stage == ReferralStages.Earned && r.RefundPlan != "");
            // Decision 44 (2026-12-06), 683 (B01-25): the accounts PayPal refunded, charged back or opened a dispute on,
            // until marked reviewed on Refunds (or covered by a credit note). Nothing is done to the adviser.
            ViewBag.PayPalReturnsNeedingAttention = await PayPalSaleReversals.NeedingAttentionAsync(_db);

            var aiSettings = await _db.AiBillingSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1);
            if (aiSettings != null && aiSettings.TotalFundedUsd > 0)
            {
                var aiSpend = await _db.AiUsageDailyLogs.SumAsync(l => (decimal?)l.EstimatedCostUsd) ?? 0m;
                var aiRemainingPercent = ((aiSettings.TotalFundedUsd - aiSpend) / aiSettings.TotalFundedUsd) * 100m;
                ViewBag.AiUsageLow = aiRemainingPercent <= aiSettings.LowBalanceThresholdPercent;
                ViewBag.AiRemainingPercent = aiRemainingPercent;
            }
        }

        return View();
    }
}
