using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Billing;

// 683 (audit 2026-11-26, A02-06; the owner's decision of 2026-11-29: say so, and list who is affected).
//
// A rate saved on SuperAdmin's Tax Rates page is used for a NEW subscription and on every adviser's own client
// invoices. A subscription already running keeps the rate it was sold at: its PayPal price was worked out with
// that rate at sign-up, and each renewal is invoiced at it (PayPalBillingService). The page said only "used when
// billing Canadian agents", so after a legislated change the owner believed it was applied to everyone.
//
// This lists the running, paid subscriptions whose last invoice was taxed at another rate than their adviser's
// address gives today: after a rate change, and also after an adviser moved province. It reads and changes
// nothing; what to do about each is the owner's decision.
public static class SubscriptionTaxDrift
{
    public sealed record Row(
        int AgentUserId, string Adviser, string Company, string Province, string Package, BillingPeriod Period,
        string LastInvoiceNumber, DateTime LastInvoiceIssuedAt, decimal InvoicedRate, string InvoicedRegion,
        decimal TodaysRate, string TodaysRegion, DateTime? NextBillingDate, string PayPalSubscriptionId);

    public static async Task<IReadOnlyList<Row>> ListAsync(IPRODbContext db)
    {
        var billings = await db.Billings.AsNoTracking()
            .Where(b => b.Status == BillingStatus.Active && b.PayPalSubscriptionId != "")
            .Select(b => new { b.Id, b.AgentUserId, b.BillingRuleId, b.Period, b.NextBillingDate, b.PayPalSubscriptionId })
            .ToListAsync();
        if (billings.Count == 0) return Array.Empty<Row>();

        var billingIds = billings.Select(b => b.Id).ToList();
        var agentIds = billings.Select(b => b.AgentUserId).Distinct().ToList();
        var ruleIds = billings.Select(b => b.BillingRuleId).Distinct().ToList();
        // The last invoice that charged something says what rate the subscription is on (a $0 invoice carries 0%).
        var invoices = await db.Invoices.AsNoTracking()
            .Where(i => billingIds.Contains(i.BillingId) && i.Total > 0)
            .Select(i => new { i.BillingId, i.InvoiceNumber, i.IssuedAt, i.TaxRate, i.TaxRegion })
            .ToListAsync();
        var lastInvoice = invoices.GroupBy(i => i.BillingId).ToDictionary(g => g.Key, g => g.OrderByDescending(i => i.IssuedAt).First());
        var agents = await db.AgentUsers.AsNoTracking().Where(a => agentIds.Contains(a.Id))
            .Select(a => new { a.Id, a.FirstName, a.LastName, a.CompanyName, a.Country, a.Province })
            .ToDictionaryAsync(a => a.Id);
        var packages = await db.BillingRules.AsNoTracking().Where(p => ruleIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.PackageName);
        var rates = await db.ProvinceTaxRates.AsNoTracking().Where(t => t.IsActive).ToListAsync();

        var rows = new List<Row>();
        foreach (var billing in billings)
        {
            if (!lastInvoice.TryGetValue(billing.Id, out var invoice)) continue;
            if (!agents.TryGetValue(billing.AgentUserId, out var agent)) continue;
            var (todaysRate, todaysRegion) = Today(agent.Country, agent.Province, rates);
            if (Math.Abs(invoice.TaxRate - todaysRate) < 0.000005m) continue;
            rows.Add(new Row(
                agent.Id, $"{agent.FirstName} {agent.LastName}".Trim(), agent.CompanyName ?? string.Empty, agent.Province ?? string.Empty,
                packages.TryGetValue(billing.BillingRuleId, out var package) ? package : string.Empty, billing.Period,
                invoice.InvoiceNumber, invoice.IssuedAt, invoice.TaxRate, invoice.TaxRegion ?? string.Empty,
                todaysRate, todaysRegion, billing.NextBillingDate, billing.PayPalSubscriptionId));
        }
        return rows.OrderBy(r => r.Province, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Adviser, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // The rate an address gives today, by the rule a new subscription is taxed with (PayPalBillingService's
    // CalculateTaxAsync): the United States and any country but Canada pay none; a Canadian province pays its
    // active row's rate, and none when it has no active row.
    public static (decimal Rate, string Region) Today(string? country, string? province, IEnumerable<ProvinceTaxRate> activeRates)
    {
        var place = (country ?? string.Empty).Trim();
        if (place.Equals("US", StringComparison.OrdinalIgnoreCase) || place.Equals("USA", StringComparison.OrdinalIgnoreCase)
            || place.Equals("United States", StringComparison.OrdinalIgnoreCase) || place.Equals("United States of America", StringComparison.OrdinalIgnoreCase))
            return (0m, "US");
        if (!place.Equals("Canada", StringComparison.OrdinalIgnoreCase) && !place.Equals("CA", StringComparison.OrdinalIgnoreCase))
            return (0m, place.Length == 0 ? "No tax" : place);
        var code = PayPalBillingService.NormalizeProvince(province);
        var row = activeRates.FirstOrDefault(t => t.IsActive && string.Equals(t.ProvinceCode, code, StringComparison.OrdinalIgnoreCase));
        return row == null
            ? (0m, string.IsNullOrWhiteSpace(code) ? "Canada" : code)
            : (row.Rate, $"{row.ProvinceCode} {row.TaxLabel}".Trim());
    }
}
