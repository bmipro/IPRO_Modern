using System.Globalization;
using System.Net;
using System.Text;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// 683 (audit 2026-11-26, O02-07; the owner's decision 25, 2026-12-02): the privacy policy and the Terms say an account
// is kept 30 days after it is cancelled and then deleted, and nothing did the deleting or reminded anyone: only
// SuperAdmin's Delete, pressed by hand. Deleting cannot be undone, so it stays a person's press. Once a night this
// job works out the accounts more than 30 days past the date they were paid up to (ListAsync; SuperAdmin -> Agents,
// "Cancelled more than 30 days ago", shows the same list with Delete beside each) and, when the list has accounts it
// did not have at the last email, sends ONE email to iPro's own mailbox naming them. Nothing is ever deleted here.
//
// Who is due (each rule read from what the billing code writes):
//   - the account still exists and was not suspended in SuperAdmin (SuspendedAt: SuspendedAccountReviewJob asks
//     about those once a year);
//   - it has no subscription that is Active and no checkout under way (Pending): someone who came back is not due;
//   - it has at least one subscription that ended (Cancelled, Expired, or Failed: PayPal's SUSPENDED for a payment
//     that did not go through) and that ran: a paid-through date was written for it (every cancellation by the
//     adviser, by PayPal or found by the reconcile, through ApplyCancellationOutcomeAsync) or it has a paid invoice.
//     A checkout nobody finished has neither, so a sign-up that never paid is never here (UnpaidSignupRemovalJob
//     handles those, decision 24);
//   - the date it was paid up to is more than DueAfterDays whole days ago (UTC dates: day 30 is not due, day 31 is).
//     That date is the latest, over the subscriptions that ran, of: the paid-through date; for a suspended one, the
//     payment date that failed (NextBillingDate); otherwise the day it ended (CancelledAt; a row replaced by an
//     upgrade, or cancelled before paid-through dates existed, 2026-08-20).
// Team members are not accounts of their own (TeamMembers: they go with their adviser's account), and SuperAdmin's
// own users are AdminUsers: neither is ever on the list.
//
// "Not on the list the night before": each email is a line in the audit log (SentAction). An account is new when the
// moment it became due (DueSince) is after the last email. A night with nothing new writes nothing.
// At most one email a night, also with two copies of the job (two app instances, a retry): before sending, the run
// writes its claim (ClaimAction) and leaves alone a night that already has one; the claim becomes the sent line once
// the email went, and is taken back when it did not, so the next run tries again.
public class CancelledAccountsDueJob
{
    public const int DueAfterDays = 30;
    public const int MaxListedInEmail = 50;
    public const string StatusFilter = "cancelled-due";
    public const string ListPath = "/Agents?status=" + StatusFilter;
    public const string AuditUser = "system (cancelled accounts)";
    public const string SentAction = "CancelledAccountsDueNotice";
    public const string ClaimAction = "CancelledAccountsDueNoticeClaim";

    public sealed record DueAccount(
        int AgentUserId, string Name, string Company, string Email, string UserName, string Plan,
        DateTime PaidUpTo, DateTime DueSince, int DaysPast30);

    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CancelledAccountsDueJob> _logger;

    public CancelledAccountsDueJob(IPRODbContext db, IEmailService email, IConfiguration configuration, ILogger<CancelledAccountsDueJob> logger)
    {
        _db = db; _email = email; _configuration = configuration; _logger = logger;
    }

    // Every account due tonight, the longest past first. Read-only; SuperAdmin's list calls this too.
    public static async Task<List<DueAccount>> ListAsync(IPRODbContext db, DateTime nowUtc)
    {
        var staleCheckout = nowUtc.AddDays(-DueAfterDays);
        var ended = await db.Billings.AsNoTracking()
            .Where(b => (b.Status == BillingStatus.Cancelled || b.Status == BillingStatus.Expired || b.Status == BillingStatus.Failed)
                        && (b.PaidThroughAt != null || db.Invoices.Any(i => i.BillingId == b.Id && i.IsPaid))
                        && db.AgentUsers.Any(a => a.Id == b.AgentUserId && a.SuspendedAt == null)
                        // A checkout started and never approved stays Pending for good (nothing closes it), so it keeps
                        // the account off the list only while it is recent (the batch 14 review).
                        && !db.Billings.Any(o => o.AgentUserId == b.AgentUserId
                                                 && (o.Status == BillingStatus.Active
                                                     || (o.Status == BillingStatus.Pending && o.CreatedAt > staleCheckout))))
            .Select(b => new { b.AgentUserId, b.BillingRuleId, b.Status, b.PaidThroughAt, b.NextBillingDate, b.CancelledAt, b.StartDate })
            .ToListAsync();
        if (ended.Count == 0) return new List<DueAccount>();

        var today = nowUtc.Date;
        var accounts = ended
            .Select(b => new
            {
                b.AgentUserId,
                b.BillingRuleId,
                PaidUpTo = b.PaidThroughAt ?? (b.Status == BillingStatus.Failed ? b.NextBillingDate : null) ?? b.CancelledAt ?? b.StartDate,
                b.CancelledAt
            })
            .GroupBy(b => b.AgentUserId)
            .Select(g =>
            {
                var last = g.OrderByDescending(b => b.PaidUpTo).First();
                var endedAt = g.Max(b => b.CancelledAt) ?? last.PaidUpTo;
                var dueFrom = last.PaidUpTo.Date.AddDays(DueAfterDays + 1);
                return new { AgentUserId = g.Key, last.BillingRuleId, last.PaidUpTo, DueSince = endedAt > dueFrom ? endedAt : dueFrom };
            })
            .Where(x => (today - x.PaidUpTo.Date).Days > DueAfterDays)
            .ToList();
        if (accounts.Count == 0) return new List<DueAccount>();

        var ids = accounts.Select(x => x.AgentUserId).ToList();
        var agents = await db.AgentUsers.AsNoTracking()
            .Where(a => ids.Contains(a.Id))
            .Select(a => new { a.Id, a.FirstName, a.LastName, a.CompanyName, a.Email, a.UserName })
            .ToDictionaryAsync(a => a.Id);
        var ruleIds = accounts.Select(x => x.BillingRuleId).Distinct().ToList();
        var plans = await db.BillingRules.AsNoTracking()
            .Where(r => ruleIds.Contains(r.Id))
            .Select(r => new { r.Id, r.PackageName })
            .ToDictionaryAsync(r => r.Id, r => r.PackageName);

        return accounts
            .Where(x => agents.ContainsKey(x.AgentUserId))
            .Select(x =>
            {
                var a = agents[x.AgentUserId];
                return new DueAccount(
                    x.AgentUserId,
                    $"{a.FirstName} {a.LastName}".Trim(),
                    (a.CompanyName ?? string.Empty).Trim(),
                    a.Email,
                    a.UserName,
                    plans.TryGetValue(x.BillingRuleId, out var plan) ? plan : string.Empty,
                    x.PaidUpTo,
                    x.DueSince,
                    (today - x.PaidUpTo.Date).Days - DueAfterDays);
            })
            .OrderBy(d => d.PaidUpTo).ThenBy(d => d.AgentUserId)
            .ToList();
    }

    // Returns how many accounts the email named (0 when none was sent).
    [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
    [Hangfire.AutomaticRetry(Attempts = 0)]
    public Task<int> RunAsync() => RunAsync(DateTime.UtcNow);

    public async Task<int> RunAsync(DateTime nowUtc)
    {
        var due = await ListAsync(_db, nowUtc);
        if (due.Count == 0) return 0;

        var lines = _db.AdminAuditLogEntries.AsNoTracking().Where(e => e.AdminUsername == AuditUser);
        var tonight = nowUtc.Date;
        if (await lines.AnyAsync(e => (e.Action == SentAction || e.Action == ClaimAction) && e.CreatedAt >= tonight))
            return 0;   // tonight's email went already, or another copy of this job is sending it
        var lastSent = await lines.Where(e => e.Action == SentAction).MaxAsync(e => (DateTime?)e.CreatedAt);
        var fresh = lastSent == null ? due : due.Where(d => d.DueSince > lastSent.Value).ToList();
        if (fresh.Count == 0) return 0;

        var to = SignupNotice.Recipient(_configuration);
        if (string.IsNullOrWhiteSpace(to))
        {
            _logger.LogWarning("Cancelled accounts: {Count} account(s) newly more than {Days} days past their paid-up date, but no Signups:NotificationEmail or Support:NotificationEmail is set.",
                fresh.Count, DueAfterDays);
            return 0;
        }

        var ids = string.Join(", ", fresh.Select(d => d.AgentUserId.ToString(CultureInfo.InvariantCulture)));
        var details = $"Emailed iPro's mailbox: {fresh.Count} account(s) newly cancelled more than {DueAfterDays} days ago, ready to delete (ids {ids}).";
        var claim = new AdminAuditLogEntry
        {
            AdminUserId = 0,
            AdminUsername = AuditUser,
            Action = ClaimAction,
            Details = details.Length > 500 ? details[..497] + "..." : details,
            CreatedAt = nowUtc
        };
        _db.AdminAuditLogEntries.Add(claim);
        await _db.SaveChangesAsync();

        var (subject, html, text) = Compose(fresh, due.Count);
        EmailSendResult result;
        try
        {
            result = await _email.SendDetailedAsync(to, "iPro", subject, html, text);
        }
        catch (Exception ex)
        {
            result = EmailSendResult.Failed(ex.Message);
        }

        if (!result.Success)
        {
            await _db.AdminAuditLogEntries.Where(e => e.Id == claim.Id).ExecuteDeleteAsync();
            // TODO 748 (X04-03): the log gets the provider's own answer, not the sentence an adviser reads.
            _logger.LogWarning("Cancelled accounts: the email naming {Count} account(s) was not sent ({Message}); the next run tries again.",
                fresh.Count, result.DetailOrMessage);
            return 0;
        }

        await _db.AdminAuditLogEntries.Where(e => e.Id == claim.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Action, SentAction));
        _logger.LogWarning("Cancelled accounts: {Count} account(s) newly more than {Days} days past their paid-up date were emailed to iPro's mailbox ({Total} on the list in all).",
            fresh.Count, DueAfterDays, due.Count);
        return fresh.Count;
    }

    private (string Subject, string Html, string Text) Compose(List<DueAccount> fresh, int total)
    {
        var baseUrl = _configuration[SignupNotice.AdminBaseUrlSetting];
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = SignupNotice.DefaultAdminBaseUrl;
        var link = baseUrl.Trim().TrimEnd('/') + ListPath;

        var subject = fresh.Count == 1
            ? $"Cancelled more than {DueAfterDays} days ago: 1 account ready to delete"
            : $"Cancelled more than {DueAfterDays} days ago: {fresh.Count} accounts ready to delete";
        var lead = $"Cancelled more than {DueAfterDays} days ago: ready to delete. Deleting keeps iPro's invoices to them.";
        var listed = fresh.Take(MaxListedInEmail).ToList();
        var more = fresh.Count - listed.Count;
        var closing = (total > fresh.Count ? $"The list in SuperAdmin has {total} accounts in all; the others were in an earlier email. " : string.Empty) +
                      "Nothing is deleted unless you press Delete. Each account is in one email only.";

        var rows = new StringBuilder();
        var plain = new StringBuilder();
        foreach (var d in listed)
        {
            var who = string.IsNullOrWhiteSpace(d.Company) ? d.Name : $"{d.Company} ({d.Name})";
            var paidUpTo = d.PaidUpTo.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
            var days = d.DaysPast30 == 1 ? "1 day" : $"{d.DaysPast30} days";
            rows.Append("<tr>")
                .Append("<td style=\"padding:6px 8px;border-bottom:1px solid #dce4ef\">").Append(WebUtility.HtmlEncode(who)).Append("</td>")
                .Append("<td style=\"padding:6px 8px;border-bottom:1px solid #dce4ef\">").Append(WebUtility.HtmlEncode(d.Email)).Append("</td>")
                .Append("<td style=\"padding:6px 8px;border-bottom:1px solid #dce4ef\">").Append(WebUtility.HtmlEncode(d.Plan)).Append("</td>")
                .Append("<td style=\"padding:6px 8px;border-bottom:1px solid #dce4ef\">").Append(WebUtility.HtmlEncode(paidUpTo)).Append("</td>")
                .Append("<td style=\"padding:6px 8px;border-bottom:1px solid #dce4ef\">").Append(WebUtility.HtmlEncode(days)).Append("</td>")
                .Append("</tr>");
            plain.Append("- ").Append(who).Append(", ").Append(d.Email).Append(", ").Append(d.Plan)
                .Append(", paid up to ").Append(paidUpTo).Append(", ").Append(days).Append(" past 30\n");
        }
        if (more > 0)
        {
            rows.Append("<tr><td colspan=\"5\" style=\"padding:6px 8px\">and ").Append(more).Append(" more on the list in SuperAdmin</td></tr>");
            plain.Append("and ").Append(more).Append(" more on the list in SuperAdmin\n");
        }

        var html = $"""
            <div style="font-family:Arial,sans-serif;max-width:720px;margin:auto;color:#17223a">
              <div style="padding:22px;background:#0f3f8f;color:white"><h1 style="margin:0;font-size:22px">Cancelled accounts ready to delete</h1></div>
              <div style="padding:24px;border:1px solid #dce4ef;border-top:0">
                <p>{WebUtility.HtmlEncode(lead)}</p>
                <table style="border-collapse:collapse;width:100%;font-size:14px">
                  <tr><th style="text-align:left;padding:6px 8px">Account</th><th style="text-align:left;padding:6px 8px">Email</th><th style="text-align:left;padding:6px 8px">Plan</th><th style="text-align:left;padding:6px 8px">Paid up to</th><th style="text-align:left;padding:6px 8px">Past 30 days by</th></tr>
                  {rows}
                </table>
                <p><a href="{WebUtility.HtmlEncode(link)}" style="display:inline-block;padding:11px 18px;background:#0f3f8f;color:white;text-decoration:none;border-radius:6px">Open the list in SuperAdmin</a></p>
                <p style="color:#5b6b7a;font-size:13px">{WebUtility.HtmlEncode(closing)}</p>
              </div>
            </div>
            """;
        var text = $"{lead}\n\n{plain}\nOpen the list in SuperAdmin: {link}\n\n{closing}\n";
        return (subject, html, text);
    }
}
