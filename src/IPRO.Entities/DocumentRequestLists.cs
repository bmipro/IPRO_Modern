namespace IPRO.Entities;

// 660: the ready-made lists an adviser starts a document request from, for their own profession. A starting point: the
// adviser edits every line before it goes. No list asks for a social insurance number.
public static class DocumentRequestLists
{
    public sealed record ReadyList(string Key, string Profession, string Name, string[] Items);

    public const string Accounting = "accounting";
    public const string Mortgage = "mortgage";
    public const string Financial = "financial";
    public const string General = "general";

    public static readonly IReadOnlyList<ReadyList> All = new ReadyList[]
    {
        new("personal-tax", Accounting, "Personal tax return", new[]
        {
            "T4 slips (employment income)",
            "T5, T3 and T5008 slips (investment income)",
            "RRSP contribution receipts",
            "Last year's notice of assessment",
            "Medical expense receipts",
            "Charitable donation receipts",
            "Child care receipts",
            "Tuition slip (T2202)"
        }),
        new("self-employed-tax", Accounting, "Self-employed tax return", new[]
        {
            "Summary of income for the year",
            "Expense receipts or bookkeeping file",
            "Vehicle log and vehicle costs",
            "Home office costs (rent or mortgage interest, utilities, insurance)",
            "GST/HST returns filed in the year",
            "Last year's notice of assessment"
        }),
        new("corporate-year-end", Accounting, "Corporate year-end", new[]
        {
            "Bank statements for the full year",
            "Credit card statements for the full year",
            "Sales invoices or sales report",
            "Expense receipts and supplier bills",
            "Loan and lease statements",
            "Payroll summary and T4 summary",
            "GST/HST returns filed in the year",
            "Last year's financial statements"
        }),
        new("mortgage-employed", Mortgage, "Mortgage application (employed)", new[]
        {
            "Government-issued photo ID",
            "Letter of employment",
            "Two most recent pay stubs",
            "Notices of assessment for the last two years",
            "Proof of down payment (90 days of statements)",
            "Purchase agreement and property listing",
            "Void cheque or pre-authorized debit form"
        }),
        new("mortgage-self-employed", Mortgage, "Mortgage application (self-employed)", new[]
        {
            "Government-issued photo ID",
            "Complete tax returns (T1 General) for the last two years",
            "Notices of assessment for the last two years",
            "Business licence or articles of incorporation",
            "Business bank statements for the last six months",
            "Proof of down payment (90 days of statements)",
            "Purchase agreement and property listing"
        }),
        new("mortgage-renewal", Mortgage, "Mortgage renewal or refinance", new[]
        {
            "Current mortgage statement",
            "Renewal offer from your lender",
            "Property tax bill",
            "Home insurance policy",
            "Letter of employment or two recent pay stubs",
            "Last year's notice of assessment"
        }),
        new("financial-new-client", Financial, "New client review", new[]
        {
            "Government-issued photo ID",
            "Recent investment account statements",
            "Pension statement",
            "Life, disability and critical illness policies",
            "Last year's notice of assessment",
            "Will and powers of attorney, if you have them"
        }),
        new("insurance-application", Financial, "Insurance application", new[]
        {
            "Government-issued photo ID",
            "Current insurance policies",
            "Proof of income",
            "Void cheque or pre-authorized debit form"
        }),
        new("annual-review", Financial, "Annual review", new[]
        {
            "Recent statements for accounts held elsewhere",
            "Pension statement",
            "Last year's notice of assessment",
            "Changes to your insurance coverage"
        }),
        new("new-client", General, "New client", new[]
        {
            "Government-issued photo ID",
            "Signed service agreement",
            "Any documents you would like us to review"
        })
    };

    // The adviser's own profession first, then the general list; every list when the profession is not one of these.
    public static IReadOnlyList<ReadyList> For(string? businessType)
    {
        var profession = ProfessionOf(businessType);
        return profession == null ? All : All.Where(l => l.Profession == profession || l.Profession == General).ToList();
    }

    private static string? ProfessionOf(string? businessType)
    {
        var type = businessType?.Trim() ?? string.Empty;
        if (type.Contains("account", StringComparison.OrdinalIgnoreCase) || type.Contains("bookkeep", StringComparison.OrdinalIgnoreCase)) return Accounting;
        if (type.Contains("mortgage", StringComparison.OrdinalIgnoreCase)) return Mortgage;
        return GoogleReviews.IsRegulatedAdviser(type) ? Financial : null;
    }

    // What was typed or picked, one item a line: trimmed, blank lines and repeats dropped, each cut to its column.
    public static List<string> ParseItems(string? text) =>
        (text ?? string.Empty).Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .Select(line => line.Length <= ClientDocumentRequestItem.MaxName ? line : line[..ClientDocumentRequestItem.MaxName].TrimEnd())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
