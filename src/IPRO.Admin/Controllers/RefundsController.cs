using System.Security.Claims;
using IPRO.Billing;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Admin.Controllers;

// DOCS/22: the manual-refund queue. No code here moves money -- the owner refunds at PayPal's
// portal against the transaction id this page shows, then flips the row's status. Everything is
// precomputed at cancel time (net / HST / gross, refund window) so nobody hand-calculates tax on
// a refund. SuperAdmin-only: this is a money workflow.
[Authorize(Policy = "SuperAdmin")]
public class RefundsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IAdminAuditLogService _auditLog;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<RefundsController> _logger;
    private int CurrentAdminId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
    private string CurrentAdminUsername => User.Identity?.Name ?? "unknown";

    public RefundsController(IPRODbContext db, IAdminAuditLogService auditLog, IEmailService email, IConfiguration configuration, ILogger<RefundsController> logger)
    {
        _db = db;
        _auditLog = auditLog;
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<IActionResult> Index()
    {
        var rows = await _db.SubscriptionChanges.AsNoTracking()
            .Include(c => c.CurrentBillingRule)
            .Where(c => c.ChangeType == SubscriptionChangeType.Cancel && c.RefundStatus != RefundStatus.None)
            .OrderBy(c => c.RefundStatus == RefundStatus.Pending ? 0 : 1)
            .ThenByDescending(c => c.CreatedAt)
            .Take(200)
            .ToListAsync();
        // 683 (audit 2026-11-26, A02-02): the advisers are looked up beside the rows, not joined to them. The
        // join dropped every row whose adviser had been deleted, and a refund's record outlives its adviser on
        // purpose: a refund still owed left the queue without a word. The page already shows "Agent #id" for one.
        var rowAdviserIds = rows.Select(c => c.AgentUserId).Distinct().ToList();
        var rowAdvisers = await _db.AgentUsers.AsNoTracking().Where(a => rowAdviserIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id);
        foreach (var row in rows) row.AgentUser = rowAdvisers.GetValueOrDefault(row.AgentUserId)!;

        // 532: Refer a Friend rewards -- earned ones waiting to be refunded (with where to refund them, worked out
        // against the adviser's own payments), and the latest ones paid.
        var rewards = await _db.Referrals.AsNoTracking()
            .Where(r => r.Stage == ReferralStages.Earned)
            .OrderBy(r => r.EarnedAt)
            .ToListAsync();
        var paidRewards = await _db.Referrals.AsNoTracking()
            .Where(r => r.Stage == ReferralStages.Paid)
            .OrderByDescending(r => r.PaidAt)
            .Take(20)
            .ToListAsync();
        var adviserIds = rewards.Concat(paidRewards).Select(r => r.AgentUserId).Distinct().ToList();
        ViewBag.ReferralRewards = rewards;
        ViewBag.ReferralRewardsPaid = paidRewards;
        ViewBag.ReferralAdvisers = await _db.AgentUsers.AsNoTracking().Where(a => adviserIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id);
        // Decision 44 (2026-12-06): what PayPal reported giving back on advisers' payments, newest first.
        ViewBag.PayPalReturns = await PayPalSaleReversals.ListAsync(_db);
        return View(rows);
    }

    // Decision 44 (2026-12-06), 683 (B01-25): SuperAdmin has looked at a refund, chargeback or dispute PayPal reported;
    // it leaves "Needs attention" on the dashboard. Nothing moves money and nothing changes for the adviser; what it
    // takes out of revenue stays as it is.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkPayPalReturnReviewed(int id)
    {
        var row = await PayPalSaleReversals.MarkReviewedAsync(_db, id, CurrentAdminUsername, DateTime.UtcNow);
        if (row == null)
        {
            TempData["Error"] = "That PayPal notice was already marked reviewed (another tab or another admin), or it is not there.";
            return RedirectToAction(nameof(Index));
        }
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "PayPalReturnReviewed",
            $"PayPal {row.Kind} {row.PayPalReference}: {row.Amount:0.00} {row.Currency} on payment {row.PayPalSaleId}, agent #{row.AgentUserId?.ToString() ?? "none"}, invoice #{row.InvoiceId?.ToString() ?? "none"}");
        TempData["Success"] = "Marked reviewed. It no longer shows under Needs attention; nothing was changed for the adviser.";
        return RedirectToAction(nameof(Index));
    }

    // Review fix (batch 23): a chargeback the owner contested at PayPal and won. PayPal returned the money, so it goes back
    // into revenue and leaves Needs attention. Nothing changes for the adviser.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkPayPalFundsReturned(int id)
    {
        var row = await PayPalSaleReversals.MarkFundsReturnedAsync(_db, id, CurrentAdminUsername, DateTime.UtcNow);
        if (row == null)
        {
            TempData["Error"] = "That is not an open chargeback: it was already marked as won back (another tab or another admin), or it is not there.";
            return RedirectToAction(nameof(Index));
        }
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "PayPalChargebackFundsReturned",
            $"PayPal chargeback {row.PayPalReference}: {row.Amount:0.00} {row.Currency} on payment {row.PayPalSaleId} returned to iPro, agent #{row.AgentUserId?.ToString() ?? "none"}, invoice #{row.InvoiceId?.ToString() ?? "none"}");
        TempData["Success"] = "Marked as won back: the chargeback no longer comes off revenue. Nothing was changed for the adviser.";
        return RedirectToAction(nameof(Index));
    }

    // 532: the owner refunded a Refer a Friend reward at PayPal. The referral is paid, its credit note numbered, and
    // the referrer gets the "paid" email -- sent when the row is marked, as the owner decided.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkReferralRefunded(int id, string refundTransactionId)
    {
        if (string.IsNullOrWhiteSpace(refundTransactionId))
        {
            TempData["Error"] = "Enter the PayPal refund transaction id(s) so the reward stays reconcilable.";
            return RedirectToAction(nameof(Index));
        }
        var now = DateTime.UtcNow;
        var paid = await ReferralProgram.MarkPaidAsync(_db, id, refundTransactionId, now);
        if (paid == null)
        {
            TempData["Error"] = "That reward is not waiting to be refunded.";
            return RedirectToAction(nameof(Index));
        }
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "ReferralRewardRefunded",
            $"Referral #{paid.Id}: adviser #{paid.AgentUserId} for referring {paid.FriendName}: {paid.RewardGross:0.00} CAD gross ({paid.RefundPlan}), refund txn {paid.RefundTransactionId}, credit note {paid.CreditNoteNumber}");

        var referrer = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == paid.AgentUserId);
        var emailed = false;
        if (referrer != null && !string.IsNullOrWhiteSpace(referrer.Email))
        {
            var mail = ReferralEmails.Paid(paid, referrer, _configuration);
            try
            {
                emailed = await _email.SendAsync(referrer.Email, $"{referrer.FirstName} {referrer.LastName}".Trim(), mail.Subject, mail.Html, mail.Text);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Refer a Friend: the paid email for referral {ReferralId} failed.", paid.Id);
            }
            if (emailed)
            {
                await _db.Referrals.Where(r => r.Id == paid.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.PaidEmailSentAt, now));
            }
        }
        TempData["Success"] = emailed
            ? $"Marked refunded: {ReferralProgram.Money(paid.RewardGross)} for referring {paid.FriendName}, credit note {paid.CreditNoteNumber}. The adviser was emailed."
            : $"Marked refunded: {ReferralProgram.Money(paid.RewardGross)} for referring {paid.FriendName}, credit note {paid.CreditNoteNumber}. The adviser's email did NOT go out -- tell them by phone or a support ticket.";
        return RedirectToAction(nameof(Index));
    }

    // 600 (2026-10-24): marking a refund Refunded issues its credit note -- a number from the CN-YYYY-NNNN sequence the
    // Refer a Friend credit notes use, for the invoice the refunded payment paid -- and emails it to the adviser
    // (CreditNotes). The owner: "matters for tax filing". A failed email never undoes the marking; the admin is told,
    // as for a referral reward. A waived refund (MarkWaived) gets no credit note.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkRefunded(int id, string refundTransactionId)
    {
        if (!await _db.SubscriptionChanges.AsNoTracking().AnyAsync(c =>
                c.Id == id && c.ChangeType == SubscriptionChangeType.Cancel && c.RefundStatus == RefundStatus.Pending))
            return NotFound();
        if (string.IsNullOrWhiteSpace(refundTransactionId))
        {
            TempData["Error"] = "Enter the PayPal refund transaction id so the refund stays reconcilable.";
            return RedirectToAction(nameof(Index));
        }

        var now = DateTime.UtcNow;
        var row = await CreditNotes.MarkRefundedAsync(_db, id, refundTransactionId, now);
        if (row == null)
        {
            TempData["Error"] = "That refund was marked a moment ago (another tab or another admin); nothing was changed.";
            return RedirectToAction(nameof(Index));
        }
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "RefundMarkedRefunded",
            $"Cancel change #{row.Id} agent #{row.AgentUserId}: {row.RefundGrossAmount:0.00} {row.Currency} gross, refund txn {row.PayPalRefundId}, credit note {row.CreditNoteNumber}{(row.CreditNoteInvoiceNumber.Length > 0 ? $" for invoice {row.CreditNoteInvoiceNumber}" : "")}");

        var emailed = await CreditNotes.SendRefundEmailAsync(_db, _email, _configuration, _logger, row.Id, now);
        var marked = $"Marked refunded: ${row.RefundGrossAmount:N2} {row.Currency} for agent #{row.AgentUserId}, credit note {row.CreditNoteNumber}.";
        TempData["Success"] = emailed
            ? $"{marked} The adviser was emailed the credit note."
            : $"{marked} The adviser's email did NOT go out -- tell them by phone or a support ticket.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkWaived(int id, string reason)
    {
        var row = await LoadPendingAsync(id);
        if (row == null) return NotFound();
        if (string.IsNullOrWhiteSpace(reason))
        {
            TempData["Error"] = "A waived refund needs a reason on the record.";
            return RedirectToAction(nameof(Index));
        }

        // 683 (audit 2026-11-26, A02-12): the waiver is written only while the refund is still pending, and the note is
        // kept within its 500 characters. A long reason threw an error page, and a waive racing Mark Refunded turned a
        // refund already credit-noted into "Waived".
        if (!await WaiveIfPendingAsync(_db, row.Id, WaivedNote(row.RefundResolutionNote, reason.Trim()), DateTime.UtcNow))
        {
            TempData["Error"] = "That refund was resolved a moment ago (another tab or another admin); nothing was changed.";
            return RedirectToAction(nameof(Index));
        }
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "RefundWaived",
            $"Cancel change #{row.Id} agent #{row.AgentUserId}: {row.RefundGrossAmount:0.00} {row.Currency} waived: {reason.Trim()}");
        TempData["Success"] = "Refund marked waived.";
        return RedirectToAction(nameof(Index));
    }

    // 683 (audit 2026-11-26, A02-12): SubscriptionChanges.RefundResolutionNote is varchar(500). The waiver keeps the
    // older text where it fits and gives way at its end, never the reason; a reason longer than the column is cut.
    internal const int ResolutionNoteLength = 500;

    // True when this call waived the refund; false when it was no longer pending (marked Refunded or Waived since).
    internal static async Task<bool> WaiveIfPendingAsync(IPRODbContext db, int id, string note, DateTime resolvedAt) =>
        await db.SubscriptionChanges
            .Where(c => c.Id == id && c.ChangeType == SubscriptionChangeType.Cancel && c.RefundStatus == RefundStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.RefundStatus, RefundStatus.Waived)
                .SetProperty(c => c.RefundResolvedAt, resolvedAt)
                .SetProperty(c => c.RefundResolutionNote, note)) > 0;

    internal static string WaivedNote(string? existing, string reason)
    {
        var suffix = $" | Waived: {reason}";
        var start = existing ?? string.Empty;
        var room = ResolutionNoteLength - suffix.Length;
        if (room <= 0)
        {
            var alone = suffix.TrimStart(' ', '|').TrimStart();
            return alone.Length <= ResolutionNoteLength ? alone : alone[..ResolutionNoteLength];
        }
        return (start.Length <= room ? start : start[..room]) + suffix;
    }

    private async Task<SubscriptionChange?> LoadPendingAsync(int id) =>
        await _db.SubscriptionChanges.AsNoTracking().FirstOrDefaultAsync(c =>
            c.Id == id && c.ChangeType == SubscriptionChangeType.Cancel && c.RefundStatus == RefundStatus.Pending);
}
