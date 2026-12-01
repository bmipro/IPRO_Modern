using IPRO.Entities;

namespace IPRO.Business.Services;

// 563 (2026-10-11): which tax an invoice to a client carries, and why -- one answer for the invoice
// editor (which shows it while the invoice is being written), the save, and the recurring job.
//
// The bakery sent an invoice with no tax on it: its client had no province on file, the rule read
// the CLIENT's province alone, and the editor showed no subtotal, tax or total, so nothing said so
// until the invoice was out. Now a client with no province takes the rate of the business's own
// province (a counter sale is made where the business is), and every answer comes with its reason.
public sealed record ClientInvoiceTaxRule(decimal Rate, string Region, string Source, string Note)
{
    public bool Charges => Rate > 0;

    // 683 (L01-03): true when the client's country could not be read and their Canadian province decided the tax.
    // The Note then says so, for the invoice editor.
    public bool CountryNeedsCorrecting { get; init; }
}

public static class ClientInvoiceTaxRules
{
    public const string FromClient = "client";
    public const string FromBusiness = "business";
    public const string None = "none";

    public static ClientInvoiceTaxRule Resolve(Client client, AgentUser? business, IEnumerable<ProvinceTaxRate> rates)
    {
        var active = rates.Where(r => r.IsActive).ToList();
        ProvinceTaxRate? RateFor(string code) =>
            code.Length == 0 ? null : active.FirstOrDefault(r => string.Equals(r.ProvinceCode?.Trim(), code, StringComparison.OrdinalIgnoreCase));

        var country = (client.Country ?? string.Empty).Trim();
        if (ClientCountries.IsUnitedStates(country))
        {
            return new ClientInvoiceTaxRule(0, "US", None, "Clients in the United States are not charged Canadian tax.");
        }

        var province = NormalizeProvince(client.Province);

        // 683 (audit 2026-11-26, L01-03): the country was read as free text, and anything not exactly "Canada" or
        // "CA" was outside Canada: "CAN", "CDN" or "Ontario, Canada" made an untaxed invoice, a recurring one with
        // nobody looking, and the adviser owed tax they had not collected. The owner's rule (2026-12-01): the
        // spellings that clearly mean Canada are Canada (ClientCountries); a country iPro knows is outside Canada
        // and untaxed, as before; and a country it cannot read, on a client whose province is a Canadian one, no
        // longer switches the tax off: the province wins, its tax is charged, and the note says the country needs
        // correcting. A country it cannot read with no Canadian province is untaxed, as before.
        var countryNote = string.Empty;
        if (country.Length > 0 && !ClientCountries.MeansCanada(country))
        {
            if (ClientCountries.IsKnownOther(country) || !IsCanadianProvince(province))
            {
                return new ClientInvoiceTaxRule(0, country, None, "Clients outside Canada are not charged tax.");
            }
            countryNote = CountryProblem(client) ?? string.Empty;
        }

        if (province.Length > 0)
        {
            var rate = RateFor(province);
            return rate != null
                ? new ClientInvoiceTaxRule(rate.Rate, Region(rate), FromClient, countryNote) { CountryNeedsCorrecting = countryNote.Length > 0 }
                : new ClientInvoiceTaxRule(0, province, None,
                    ($"There is no tax rate for the province on this client's record (\"{client.Province.Trim()}\"), so no tax is charged. Use the two-letter code, for example ON. " + countryNote).Trim())
                    { CountryNeedsCorrecting = countryNote.Length > 0 };
        }

        var businessCountry = (business?.Country ?? string.Empty).Trim();
        if (business != null && (businessCountry.Length == 0 || IsCanada(businessCountry)))
        {
            var own = RateFor(NormalizeProvince(business.Province));
            if (own != null)
            {
                return new ClientInvoiceTaxRule(own.Rate, Region(own), FromBusiness,
                    "This client has no province on file, so the rate for your own province is used.");
            }
        }

        return new ClientInvoiceTaxRule(0, country.Length == 0 ? "No tax" : "Canada", None,
            "This client has no province on file and neither does your business profile, so no tax is charged.");
    }

    // The tax on what is taxable, to the cent, rounded the one way every invoice in the product is.
    public static decimal TaxOn(decimal taxableAmount, decimal rate) =>
        taxableAmount <= 0 || rate <= 0 ? 0m : Math.Round(taxableAmount * rate, 2, MidpointRounding.AwayFromZero);

    private static string Region(ProvinceTaxRate rate) => $"{rate.ProvinceCode} {rate.TaxLabel}".Trim();

    // The BUSINESS's own country (the adviser's Profile), read as it always was. The client's country is read by
    // ClientCountries since 683 (L01-03).
    private static bool IsCanada(string country) =>
        country.Equals("Canada", StringComparison.OrdinalIgnoreCase) || country.Equals("CA", StringComparison.OrdinalIgnoreCase);

    // 683 (L01-03): one of the thirteen provinces and territories, by code or by name (CanadianProvinces).
    public static bool IsCanadianProvince(string? province) => CanadianProvinces.IsOne(province);

    // 683 (L01-03): a country iPro cannot read (not Canada, not a country it knows) on a client whose province is
    // a Canadian one. The province then decides the tax, and the adviser is asked to correct the country.
    public static bool CountryNeedsCorrecting(string? country, string? province)
    {
        var typed = (country ?? string.Empty).Trim();
        return typed.Length > 0 && !ClientCountries.IsRecognised(typed) && IsCanadianProvince(province);
    }

    // The sentence the adviser reads on the client's page and in the invoice editor, or null when there is nothing
    // to correct. One wording, kept here.
    // (The review of 2026-12-01: it said the province's tax "is charged". On the client's page no invoice is in
    // view, and beside a province whose rate is switched off it followed "no tax is charged". It says what is
    // true in every case: the province decides.)
    public static string? CountryProblem(Client client) =>
        CountryNeedsCorrecting(client.Country, client.Province)
            ? $"The country on this client's record (\"{client.Country.Trim()}\") is not one iPro recognises, so the province on the record ({NormalizeProvince(client.Province)}) decides the tax on their invoices. To correct it, edit the client and choose the country: Canada keeps the province's tax, a country outside Canada ends it."
            : null;

    // 683 (L01-03, the review of 2026-12-01): for a DRAFT that carries no tax although a line is ticked for it. A
    // draft keeps the tax it was saved with: one saved while the country still switched the tax off (before this
    // rule, or by the recurring schedule) holds none, and nothing works it out again but Edit and Save. Its page
    // must not say the province's tax is on it. Null when the client's country is fine.
    public static string? UntaxedDraftProblem(Client client) =>
        CountryNeedsCorrecting(client.Country, client.Province)
            ? $"This draft was saved without tax. The country on this client's record (\"{client.Country.Trim()}\") is not one iPro recognises, so the province on the record ({NormalizeProvince(client.Province)}) now decides the tax. Open Edit and save the draft to work the tax out again before you send it."
            : null;

    // 683 (L01-03, the review of 2026-12-01): the reading itself lives in CanadianProvinces (IPRO.Entities), so the
    // contact importer reads a province the same way. The answers are the ones this method always gave.
    public static string NormalizeProvince(string? province) => CanadianProvinces.Normalize(province);
}
