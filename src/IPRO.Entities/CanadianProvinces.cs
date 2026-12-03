namespace IPRO.Entities;

// 683 (audit 2026-11-26, L01-03; the review of 2026-12-01): the thirteen provinces and territories, and the one
// reading of a typed province ("Ontario", "on", "Yukon Territory") as its two-letter code. Moved here, unchanged,
// from ClientInvoiceTaxRules, which still answers NormalizeProvince and IsCanadianProvince by asking this class.
// It is in IPRO.Entities so that the contact importer (IPRO.Utility, which cannot see IPRO.Business) reads a
// province exactly as the tax rule on the adviser's invoices does: one definition.
// (iPro's OWN subscription tax has its own reading in IPRO.Billing and is not touched by this.)
public static class CanadianProvinces
{
    // The code for a province given by code or by name, in any capitals; anything else comes back in capitals,
    // as typed.
    public static string Normalize(string? province)
    {
        var value = (province ?? string.Empty).Trim().ToUpperInvariant();
        return Aliases.TryGetValue(value, out var alias) ? alias : value;
    }

    // One of the thirteen, by code or by name.
    public static bool IsOne(string? province) => Codes.Contains(Normalize(province));

    private static readonly HashSet<string> Codes = new(StringComparer.OrdinalIgnoreCase)
    {
        "AB", "BC", "MB", "NB", "NL", "NT", "NS", "NU", "ON", "PE", "QC", "SK", "YT"
    };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ALBERTA"] = "AB",
        ["BRITISH COLUMBIA"] = "BC",
        ["MANITOBA"] = "MB",
        ["NEW BRUNSWICK"] = "NB",
        ["NEWFOUNDLAND"] = "NL",
        ["NEWFOUNDLAND AND LABRADOR"] = "NL",
        ["NORTHWEST TERRITORIES"] = "NT",
        ["NOVA SCOTIA"] = "NS",
        ["NUNAVUT"] = "NU",
        ["ONTARIO"] = "ON",
        ["PRINCE EDWARD ISLAND"] = "PE",
        ["QUEBEC"] = "QC",
        ["QU" + (char)0xC9 + "BEC"] = "QC",   // with the accent
        ["SASKATCHEWAN"] = "SK",
        ["YUKON"] = "YT",
        // 625: what the sign-up and profile forms actually store. iPro's own billing had this gap closed in
        // August (PayPalBillingService, F3); this list was written later from the bare names.
        ["YUKON TERRITORY"] = "YT",
        // TODO 707 (5): the common short forms people type were not read, so a "PEI" client was invoiced with no tax.
        // ("Ont" stays unread on purpose.)
        ["PEI"] = "PE",
        ["P.E.I."] = "PE",
        ["NFLD"] = "NL",
        ["NEWFOUNDLAND & LABRADOR"] = "NL",
        ["LABRADOR"] = "NL",
        ["NWT"] = "NT",
        ["PQ"] = "QC"
    };
}
