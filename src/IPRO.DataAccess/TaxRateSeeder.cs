using System;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.DataAccess;

// Guarded by SeedGuard: check-then-insert per province, run by both apps against the same database
// from the same push. TaxRates has no unique constraint on the province code, so the race silently
// duplicates rows rather than throwing -- and duplicated tax rates are a billing correctness problem,
// not just untidy data, because invoice tax lookup would pick one of two rows arbitrarily.
public static class TaxRateSeeder
{
    public static async Task SeedAsync(IPRODbContext db, ILogger? logger = null)
    {
        await SeedGuard.RunAsync(db, "TaxRates", logger, () => SeedCoreAsync(db));
    }

    private static async Task SeedCoreAsync(IPRODbContext db)
    {
        // 683 (audit 2026-11-26, TODO 712): a province SuperAdmin had given another code came back at the next start
        // as a fresh row at the shipped rate, and its clients were charged that rate. The rates are put in once, into
        // an empty table; after that the table is SuperAdmin's.
        if (await db.ProvinceTaxRates.AnyAsync()) return;

        var defaults = new[]
        {
            new TaxRateDefinition("AB", "Alberta", "5% GST", 0.05m),
            new TaxRateDefinition("BC", "British Columbia", "12% GST+PST", 0.12m),
            new TaxRateDefinition("MB", "Manitoba", "12% GST+RST", 0.12m),
            new TaxRateDefinition("NB", "New Brunswick", "15% HST", 0.15m),
            new TaxRateDefinition("NL", "Newfoundland and Labrador", "15% HST", 0.15m),
            new TaxRateDefinition("NS", "Nova Scotia", "14% HST", 0.14m),
            new TaxRateDefinition("ON", "Ontario", "13% HST", 0.13m),
            new TaxRateDefinition("PE", "Prince Edward Island", "15% HST", 0.15m),
            new TaxRateDefinition("QC", "Quebec", "14.975% GST+QST", 0.14975m),
            new TaxRateDefinition("SK", "Saskatchewan", "11% GST+PST", 0.11m),
            new TaxRateDefinition("YT", "Yukon", "5% GST", 0.05m),
            new TaxRateDefinition("NT", "Northwest Territories", "5% GST", 0.05m),
            new TaxRateDefinition("NU", "Nunavut", "5% GST", 0.05m)
        };

        foreach (var item in defaults)
        {
            var existing = await db.ProvinceTaxRates.FirstOrDefaultAsync(t => t.ProvinceCode == item.Code);
            if (existing == null)
            {
                await db.ProvinceTaxRates.AddAsync(new ProvinceTaxRate
                {
                    ProvinceCode = item.Code,
                    ProvinceName = item.Name,
                    TaxLabel = item.Label,
                    Rate = item.Rate,
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                });
            }
            else
            {
                existing.ProvinceName = string.IsNullOrWhiteSpace(existing.ProvinceName) ? item.Name : existing.ProvinceName;
                existing.TaxLabel = string.IsNullOrWhiteSpace(existing.TaxLabel) ? item.Label : existing.TaxLabel;
            }
        }

        await db.SaveChangesAsync();
    }

    private sealed record TaxRateDefinition(string Code, string Name, string Label, decimal Rate);
}
