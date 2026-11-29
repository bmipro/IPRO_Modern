using System;

namespace IPRO.Web.Infrastructure;

// 626: the Terms give 30 days after cancelling to "reactivate or export" and say data is never held as
// leverage in a billing dispute, so the three exports of an adviser's own records stay open to an account
// the billing gate limits to the Billing page (Program.cs). They read and change nothing.
//
// 683 (audit 2026-11-26, W04-05): here, not inline in Program.cs, so the rule is tested by asking it. Its
// test used to read Program.cs for the three lines, and passed while the invoice export was refused by the
// controller's own plan check (W04-01).
public static class BillingGatePaths
{
    // `path` is the portal path as the gate sees it: without the /portal prefix.
    public static bool IsOwnDataExport(string? path) =>
        path != null
        && (path.Equals("/Clients/ExportCsv", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/ClientInvoices/Export", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/WebsiteLeads/Export", StringComparison.OrdinalIgnoreCase));
}
