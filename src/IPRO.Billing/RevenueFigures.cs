using IPRO.DataAccess;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Billing;

// 683 (audit 2026-11-26, A01-25): the SuperAdmin dashboard's revenue tile, worked out the way Reports -> Revenue works
// out its "Net revenue", so the two agree. The tile summed every paid invoice of the last 30 days (the sandbox test
// packages included) and took off PayPal's refunds only; the report leaves the test packages out and takes off every
// credit note and every refund or chargeback PayPal reported that no credit note covers.
public static class RevenueFigures
{
    // Net revenue (tax included, as the report's totals are) of what was issued from fromUtc on: paid invoices, less
    // credit notes, less the refunds and chargebacks PayPal reported that no credit note covers. The invoices are summed
    // by the database; the credit notes of the period are few and are read through the report's own two readers.
    public static async Task<decimal> NetSinceAsync(IPRODbContext db, DateTime fromUtc, DateTime nowUtc)
    {
        // The report's rule (ReportsController.LoadLedgerAsync): only a POSITIVE match on a hidden test package leaves
        // a row out; an invoice whose subscription or package row is gone still counts.
        var testBillingIds = db.Billings
            .Where(b => db.BillingRules.Any(p => p.Id == b.BillingRuleId && p.IsHiddenTestPackage))
            .Select(b => b.Id);

        var invoiced = await db.Invoices.AsNoTracking()
            .Where(i => i.IsPaid && i.IssuedAt >= fromUtc && !testBillingIds.Contains(i.BillingId))
            .SumAsync(i => (decimal?)i.Total) ?? 0m;

        var endExclusive = nowUtc.AddDays(1);
        var credits = await CreditNotes.ListAsync(db, fromUtc, endExclusive);
        credits.AddRange(await PayPalSaleReversals.LedgerEntriesAsync(db, fromUtc, endExclusive));
        if (credits.Count == 0) return invoiced;

        var creditBillingIds = credits.Where(c => c.BillingId.HasValue).Select(c => c.BillingId!.Value).Distinct().ToList();
        var testCredits = creditBillingIds.Count == 0
            ? new List<int>()
            : await testBillingIds.Where(id => creditBillingIds.Contains(id)).ToListAsync();
        return invoiced - credits
            .Where(c => !(c.BillingId.HasValue && testCredits.Contains(c.BillingId.Value)))
            .Sum(c => c.Gross);
    }
}
