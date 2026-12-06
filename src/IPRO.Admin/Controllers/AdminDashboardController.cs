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
        var allAgents     = (await _agents.GetAllAsync()).ToList();
        var allBillings   = (await _uow.Billings.GetAllAsync()).ToList();
        var monthInvoices = (await _uow.Invoices.FindAsync(i =>
                                i.IssuedAt >= DateTime.UtcNow.AddDays(-30) && i.IsPaid)).ToList();

        ViewBag.TotalAgents    = allAgents.Count;
        ViewBag.ActiveAgents   = allAgents.Count(a => a.IsActive);
        ViewBag.ActiveSubs     = allBillings.Count(b => b.Status == BillingStatus.Active);
        // Decision 44 (2026-12-06), 683 (B01-25): less what PayPal gave back in the same 30 days (refunds, chargebacks).
        ViewBag.MonthRevenue   = monthInvoices.Sum(i => i.Total) - await PayPalSaleReversals.ReturnedSinceAsync(_db, DateTime.UtcNow.AddDays(-30));
        ViewBag.TotalClients   = await _uow.Clients.CountAsync();
        ViewBag.RecentAgents   = allAgents.OrderByDescending(a => a.CreatedAt).Take(8).ToList();
        ViewBag.RecentInvoices = (await _uow.Invoices.FindAsync(i => i.IsPaid))
                                  .OrderByDescending(i => i.IssuedAt).Take(8).ToList();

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
