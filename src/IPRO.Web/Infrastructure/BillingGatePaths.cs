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

    // 683 (audit 2026-11-26, W09-10): Disconnect on the (open) Profile page posts here. A lapsed account could not
    // take its Google data (tokens and copied events) out of iPro without paying: the post went to /Billing.
    // 774: and Turn it off, for the calendar link on the same page.
    public static bool IsOwnDataWithdrawal(string? path) =>
        path != null && (path.Equals("/GoogleCalendar/Disconnect", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/CalendarLink/Remove", StringComparison.OrdinalIgnoreCase));

    // Review fix (batch 23): Profile (open to a lapsed adviser) sends the email-change link; its page and its
    // confirm post must be open too, or the change can never be finished while the account is gated.
    public static bool IsOwnEmailChange(string? path) =>
        path != null && path.StartsWith("/Account/ConfirmEmailChange", StringComparison.OrdinalIgnoreCase);

    // 683 (W10-02): where the gate sends a session it limits. The owner goes to Billing, where the account is
    // renewed. A team member may not open Billing, so they go to the one portal page left open to them that has
    // the menu, Change Password and Logout, and are told why.
    public const string TeamMemberLanding = "/portal/Account/Profile";
    public const string TeamMemberNotice = "This account's subscription has ended. Only the account owner can renew it. Until then you can change your password or sign out.";
    public static string GatedLanding(bool teamMember) => teamMember ? TeamMemberLanding : "/Billing";

    // 683 (W10-04): where the gate leaves its answer for the rest of the request (HttpContext.Items): false when it
    // asked and the account is not gated. The portal layout reads it and does not ask the database again.
    public const string GateAnswerItem = "IproAccessGated";
}
