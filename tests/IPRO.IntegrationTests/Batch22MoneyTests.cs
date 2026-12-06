using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using IPRO.Scheduler;
using IPRO.Utility;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using EBilling = IPRO.Entities.Billing;
using EmailSendResult = IPRO.Email.EmailSendResult;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 22, group C: money. Decision 38 (DAT-12) the adviser's own line descriptions in the Xero
// and QuickBooks files stay as typed; W04-17 the invoice list's glance and the statement read only what they show;
// PAY-7 the recurring-invoice job runs one at a time; PAY-9 Resume checks the rule that paused a schedule; A02-11 and
// B01-16 a referral reward is marked paid by one claim; B01-15 the same-payer check reads the referrer's paid
// subscription, and a subscription PayPal does not know is an answer; PAY-8 the setup-fee lines of the friend only;
// B01-12 a deferred re-subscription cancelled before it starts gets no second grace. Run against a real MySQL database.
public class Batch22MoneyTests
{
    private static readonly DateTime Now = new(2026, 10, 5, 15, 0, 0, DateTimeKind.Utc);
    private const string Zone = "America/Toronto";

    // ---- Decision 38 (DAT-12): the adviser's own descriptions -------------------------------------------------

    [Theory]
    [InlineData("- Tax return 2025", "- Tax return 2025")]
    [InlineData("=Plan, review", "\"=Plan, review\"")]
    [InlineData("Say \"hello\"", "\"Say \"\"hello\"\"\"")]
    [InlineData("+ two\nlines", "\"+ two\nlines\"")]
    [InlineData(null, "")]
    public void QuoteOnly_keeps_the_text_as_typed_and_still_quotes_what_CSV_needs(string? typed, string expected)
    {
        Assert.Equal(expected, CsvCell.QuoteOnly(typed));
        // Every other field keeps the protection.
        Assert.Equal("'- Tax return 2025", CsvCell.Escape("- Tax return 2025"));
    }

    [Fact]
    public async Task The_Xero_file_keeps_the_advisers_description_and_protects_the_clients_name()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22x");
        var issued = DateTime.UtcNow.Date.AddDays(-1);
        await SeedExportInvoiceAsync(db, agentId, issued);

        var file = Assert.IsType<FileContentResult>(await Invoices(db, agentId).ExportXero(issued.Year, issued.Month));
        var text = Encoding.UTF8.GetString(file.FileContents);

        Assert.Contains(",- Tax return 2025,", text);
        Assert.Contains(",\"=Plan, review\",", text);
        Assert.DoesNotContain("'- Tax return", text);
        Assert.Contains("'=HYPERLINK(1) Example", text);
        Assert.Contains("'@client.example.test", text);
    }

    [Fact]
    public async Task The_QuickBooks_file_keeps_the_advisers_description_and_protects_the_clients_name()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22q");
        await SeedExportInvoiceAsync(db, agentId, DateTime.UtcNow.Date.AddDays(-1));

        var file = Assert.IsType<FileContentResult>(await Invoices(db, agentId).ExportQuickBooks());
        var text = Encoding.UTF8.GetString(file.FileContents);

        Assert.Contains(",Services,- Tax return 2025,", text);
        Assert.Contains(",Services,\"=Plan, review\",", text);
        Assert.DoesNotContain("'- Tax return", text);
        Assert.Contains("'=HYPERLINK(1) Example", text);
    }

    [Fact]
    public async Task Every_other_invoice_export_still_protects_a_leading_formula_character()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22e");
        await SeedExportInvoiceAsync(db, agentId, DateTime.UtcNow.Date.AddDays(-1));

        var file = Assert.IsType<FileContentResult>(await Invoices(db, agentId).Export());
        Assert.Contains("'=HYPERLINK(1) Example", Encoding.UTF8.GetString(file.FileContents));
    }

    // ---- W04-17: the glance and the statement --------------------------------------------------------------

    [Fact]
    public async Task The_glance_shows_the_same_numbers_as_when_every_invoice_was_read()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22g", Zone);
        var today = IPRO.Web.Infrastructure.AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, Zone).Date;
        await SeedMixAsync(db, agentId, new DateTime(today.Year, today.Month, 1).AddMonths(-1));

        var controller = Invoices(db, agentId);
        Assert.IsType<ViewResult>(await controller.Index());
        var shown = Assert.IsType<ClientInvoiceGlance>(controller.ViewData["Glance"]);

        var all = await db.ClientInvoices.AsNoTracking().Where(i => i.AgentUserId == agentId && i.DocumentType == ClientInvoiceDocumentType.Invoice).ToListAsync();
        var expected = ClientInvoiceGlance.From(all, today, Zone);
        Assert.Equal(
            (expected.Currency, expected.Outstanding, expected.OutstandingCount, expected.Overdue, expected.OverdueCount, expected.PaidThisMonth,
             expected.PaidThisMonthCount, expected.PaidLastMonth, expected.PaidLastMonthCount, expected.AverageDaysToPay, expected.PaidInLastYearCount, expected.InvoiceCount),
            (shown.Currency, shown.Outstanding, shown.OutstandingCount, shown.Overdue, shown.OverdueCount, shown.PaidThisMonth,
             shown.PaidThisMonthCount, shown.PaidLastMonth, shown.PaidLastMonthCount, shown.AverageDaysToPay, shown.PaidInLastYearCount, shown.InvoiceCount));
        Assert.True(shown.PaidInLastYearCount > 0 && shown.OutstandingCount > 0, "the mix has paid and unpaid invoices");
    }

    [Fact]
    public async Task The_statement_shows_the_same_rows_and_totals_as_when_every_invoice_was_read()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22s", Zone);
        var today = IPRO.Web.Infrastructure.AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, Zone).Date;
        var start = new DateTime(today.Year, today.Month, 1).AddMonths(-1);
        await SeedMixAsync(db, agentId, start);

        var view = Assert.IsType<ViewResult>(await Invoices(db, agentId).Statement(start.Year, start.Month));
        var shown = Assert.IsType<ClientInvoiceStatement>(view.Model);

        var all = await db.ClientInvoices.AsNoTracking().Include(i => i.Client)
            .Where(i => i.AgentUserId == agentId && i.DocumentType == ClientInvoiceDocumentType.Invoice).ToListAsync();
        var expected = ClientInvoiceStatement.From(all, start, start.AddMonths(1).AddDays(-1), Zone);
        Assert.Equal(expected.Invoiced.Select(r => r.InvoiceId), shown.Invoiced.Select(r => r.InvoiceId));
        Assert.Equal(expected.Received.Select(r => r.InvoiceId), shown.Received.Select(r => r.InvoiceId));
        Assert.Equal(
            (expected.Currency, expected.InvoicedSubtotal, expected.InvoicedTax, expected.InvoicedTotal, expected.ReceivedTotal, expected.OwedAtEnd, expected.OwedAtEndCount, expected.TaxByRate.Count),
            (shown.Currency, shown.InvoicedSubtotal, shown.InvoicedTax, shown.InvoicedTotal, shown.ReceivedTotal, shown.OwedAtEnd, shown.OwedAtEndCount, shown.TaxByRate.Count));
        // The mix reaches every part: a payment late on the period's last evening, an old unpaid invoice, a paid one with no date.
        Assert.Contains(shown.Received, r => r.DocumentNumber.EndsWith("-LATE"));
        Assert.True(shown.OwedAtEndCount >= 3);

        // The file reads the same rows.
        var file = Assert.IsType<FileContentResult>(await Invoices(db, agentId).ExportStatement(start.Year, start.Month));
        var lines = Encoding.UTF8.GetString(file.FileContents).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(expected.Invoiced.Count + 1, lines.Length);
    }

    [Fact]
    public void The_glance_and_the_statement_no_longer_read_every_invoice()
    {
        var controller = Source("src", "IPRO.Web", "Controllers", "ClientInvoicesController.cs");
        Assert.DoesNotContain("var glanceInvoices = await _db.ClientInvoices.AsNoTracking()", controller);
        Assert.DoesNotContain("StatementInvoicesAsync()", controller);
        Assert.Contains("ViewBag.Glance = await GlanceAsync(glanceToday, glanceZone);", controller);
        Assert.Contains("|| (i.Status == ClientInvoiceStatus.Paid && i.PaidAt != null && i.PaidAt >= paidSince))", controller);
        Assert.Contains("|| (i.IssueDate < dayAfter && (i.Status != ClientInvoiceStatus.Paid || i.PaidAt == null || i.PaidAt >= paidAfterEnd))))", controller);
    }

    // ---- PAY-7: one run at a time ----------------------------------------------------------------------------

    [Fact]
    public void The_recurring_invoice_job_runs_one_at_a_time_and_skips_capped_advisers_in_later_pages()
    {
        var run = typeof(RecurringClientInvoiceJob).GetMethod(nameof(RecurringClientInvoiceJob.RunAsync), Type.EmptyTypes)!;
        Assert.NotNull(run.GetCustomAttribute<Hangfire.DisableConcurrentExecutionAttribute>());
        var job = Source("src", "IPRO.Scheduler", "RecurringClientInvoiceJob.cs");
        Assert.Contains("&& s.Id > lastId && !capped.Contains(s.AgentUserId))", job);
    }

    // ---- PAY-9: Resume checks the rule that paused it --------------------------------------------------------

    [Fact]
    public async Task A_schedule_paused_for_its_days_to_pay_is_not_resumed_and_the_adviser_is_told_what_to_change()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22r", Zone);
        var client = new Client { AgentUserId = agentId, FirstName = "Ava", LastName = "Example", Email = $"{Guid.NewGuid():N}"[..12] + "@example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var date = DateTime.UtcNow.Date.AddDays(9);
        var schedule = new RecurringInvoiceSchedule
        {
            AgentUserId = agentId, ClientId = client.Id, Frequency = RecurringInvoiceFrequency.Monthly, NextRunDate = date, AnchorDay = date.Day,
            DueInDays = 400, IsActive = false
        };
        db.Add(schedule);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = Wire(new RecurringInvoicesController(db, new GrantAll()), agentId);
        Assert.IsType<RedirectToActionResult>(await controller.Resume(schedule.Id));

        Assert.False((await db.RecurringInvoiceSchedules.AsNoTracking().SingleAsync(s => s.Id == schedule.Id)).IsActive);
        Assert.Contains("Days to pay must be between 0 and 365.", (string)controller.TempData["Error"]!);
        Assert.Null(controller.TempData["Success"]);
    }

    // ---- A02-11, B01-16: a reward marked paid ----------------------------------------------------------------

    [Fact]
    public async Task A_refund_id_longer_than_its_column_is_clipped_and_the_reward_is_numbered()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var referralId = await SeedEarnedReferralAsync(db);

        var paid = await ReferralProgram.MarkPaidAsync(db, referralId, " " + new string('R', 250) + " ", Now);

        Assert.NotNull(paid);
        Assert.Equal((ReferralStages.Paid, 200, $"CN-{Now:yyyy}-0001"), (paid!.Stage, paid.RefundTransactionId.Length, paid.CreditNoteNumber));
        Assert.Null(await ReferralProgram.MarkPaidAsync(db, referralId, "AGAIN", Now));
        Assert.Equal(1L, await LastCreditNoteAsync(db));
    }

    [Fact]
    public async Task Two_presses_at_once_mark_the_reward_once_and_take_one_credit_note_number()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var setup = testDb.CreateContext();
        var referralId = await SeedEarnedReferralAsync(setup);

        await using var one = testDb.CreateContext();
        await using var two = testDb.CreateContext();
        var results = await Task.WhenAll(
            ReferralProgram.MarkPaidAsync(one, referralId, "REFUND-ONE", Now),
            ReferralProgram.MarkPaidAsync(two, referralId, "REFUND-TWO", Now));

        var winner = Assert.Single(results, r => r != null);
        var stored = await setup.Referrals.AsNoTracking().SingleAsync(r => r.Id == referralId);
        Assert.Equal((winner!.CreditNoteNumber, winner.RefundTransactionId), (stored.CreditNoteNumber, stored.RefundTransactionId));
        Assert.Equal(1L, await LastCreditNoteAsync(setup));
    }

    // ---- B01-15: the referrer's subscription, and one PayPal does not know --------------------------------------

    [Fact]
    public async Task The_same_payer_block_reads_the_referrers_paid_subscription_not_a_newer_abandoned_checkout()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (referrerId, friendId, ruleId) = await SeedReferralAsync(db);
        await SeedBillingAsync(db, referrerId, ruleId, "I-B22-REFPAID", BillingStatus.Active, Now.AddMonths(-3));
        await SeedBillingAsync(db, referrerId, ruleId, "I-B22-ABANDON", BillingStatus.Pending, Now.AddDays(-1));
        await SeedBillingAsync(db, friendId, ruleId, "I-B22-FRIEND", BillingStatus.Active, Now.AddHours(-1));

        var payers = new Payers { ["I-B22-REFPAID"] = "PAYER-SAME", ["I-B22-FRIEND"] = "payer-same" };
        db.ChangeTracker.Clear();
        var run = await ReferralProgram.AdvanceAsync(db, new NoEmail(), new ConfigurationBuilder().Build(), NullLogger.Instance, payers, Now);

        Assert.Equal(1, run.Blocked);
        Assert.Equal(ReferralStages.Voided, (await db.Referrals.AsNoTracking().SingleAsync(r => r.FriendAgentUserId == friendId)).Stage);
    }

    [Fact]
    // Review fix: a 404 is NOT taken as "no payer" (that let a same-payer referral through when PayPal answered oddly);
    // abandoned checkouts are left out by the referrer query instead (B01-15), so a 404 still means "ask again later".
    public async Task A_subscription_PayPal_does_not_know_means_ask_again_later_not_a_different_payer()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var http = new NotFoundPayPal();
        var answer = await Service(db, http, withCredentials: true).PayerAsync("I-B22-UNKNOWN");

        Assert.False(answer.Reached);
        Assert.Equal(string.Empty, answer.PayerId);
        Assert.Equal(1, http.SubscriptionReads);
    }

    // ---- PAY-8: the friend's own setup-fee lines -----------------------------------------------------------------

    [Fact]
    public void The_referral_check_reads_only_the_friends_setup_fee_lines()
    {
        var referrals = Source("src", "IPRO.Billing", "ReferralProgram.cs");
        Assert.Contains(".Where(l => l.Description == PayPalBillingService.WebsiteSetupFeeLine && paidIds.Contains(l.InvoiceId))", referrals);
    }

    // ---- B01-12: no second grace on a deferred re-subscription ---------------------------------------------------

    [Fact]
    public async Task Cancelling_a_re_subscription_before_it_starts_ends_access_at_its_start_with_no_extra_grace()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, ruleId) = await SeedPayingAgentAsync(db);
        // Whole seconds, as PayPal's start time and the stored dates are.
        var paidThrough = DateTime.UtcNow.Date.AddDays(10).AddHours(12);
        // The first subscription, cancelled: access to its paid-through time, its grace days already in it.
        await SeedBillingAsync(db, agentId, ruleId, "I-B22-OLD", BillingStatus.Cancelled, DateTime.UtcNow.AddDays(-50), paidThroughAt: paidThrough);
        // The re-subscription that starts then; nothing billed on it yet.
        var deferred = await SeedBillingAsync(db, agentId, ruleId, "I-B22-NEW", BillingStatus.Active, DateTime.UtcNow, nextBillingDate: paidThrough);
        db.ChangeTracker.Clear();

        var tracked = await db.Billings.SingleAsync(b => b.Id == deferred.Id);
        await NewService(db).ApplyCancellationOutcomeAsync(tracked, BillingStatus.Cancelled, paidThrough, "b22 test");
        db.ChangeTracker.Clear();

        AssertClose(paidThrough, (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == deferred.Id)).PaidThroughAt);
    }

    [Fact]
    public async Task A_subscription_cancelled_with_no_earlier_paid_time_still_gets_its_grace_days()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, ruleId) = await SeedPayingAgentAsync(db);
        var next = DateTime.UtcNow.Date.AddDays(10).AddHours(12);
        var only = await SeedBillingAsync(db, agentId, ruleId, "I-B22-ONLY", BillingStatus.Active, DateTime.UtcNow.AddDays(-20), nextBillingDate: next);
        db.ChangeTracker.Clear();

        var tracked = await db.Billings.SingleAsync(b => b.Id == only.Id);
        await NewService(db).ApplyCancellationOutcomeAsync(tracked, BillingStatus.Cancelled, next, "b22 control");
        db.ChangeTracker.Clear();

        AssertClose(next.AddDays(PrepaidValue.CancellationGraceDays), (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == only.Id)).PaidThroughAt);
    }

    // ---- set-up ------------------------------------------------------------------------------------------------

    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine(new[] { PublicSitePages.RepoRoot() }.Concat(parts).ToArray()));

    private static void AssertClose(DateTime expected, DateTime? actual)
    {
        Assert.NotNull(actual);
        Assert.True(Math.Abs((actual!.Value - expected).TotalSeconds) < 2, $"expected {expected:O}, was {actual:O}");
    }

    private static async Task<int> SeedAgentAsync(IPRODbContext db, string prefix, string timeZone = "")
    {
        var rule = new BillingRule { PackageName = $"{prefix}-{Guid.NewGuid():N}"[..20], MonthlyPrice = 40m, IsActive = true };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"{prefix}-{Guid.NewGuid():N}"[..20],
            Email = $"{prefix}-{Guid.NewGuid():N}"[..14] + "@example.test",
            FirstName = "Pat", LastName = "Sample",
            DomainName = $"{prefix}-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario",
            PackageId = rule.Id, IsActive = true, TimeZone = timeZone
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<(int AgentId, int RuleId)> SeedPayingAgentAsync(IPRODbContext db)
    {
        if (!await db.ProvinceTaxRates.AnyAsync(t => t.ProvinceCode == "ON"))
            db.Add(new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "Ontario", Rate = 0.13m, TaxLabel = "ON 13% HST", IsActive = true });
        await db.SaveChangesAsync();
        var agentId = await SeedAgentAsync(db, "b22p");
        var ruleId = await db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.PackageId).SingleAsync();
        return (agentId, ruleId);
    }

    private static async Task<EBilling> SeedBillingAsync(IPRODbContext db, int agentId, int ruleId, string subscriptionId, BillingStatus status, DateTime start,
        DateTime? nextBillingDate = null, DateTime? paidThroughAt = null)
    {
        var billing = new EBilling
        {
            AgentUserId = agentId, BillingRuleId = ruleId, PayPalSubscriptionId = subscriptionId, Amount = 40m, Currency = "CAD", Status = status,
            Period = BillingPeriod.Monthly, StartDate = start, CreatedAt = start, NextBillingDate = nextBillingDate, PaidThroughAt = paidThroughAt,
            CancelledAt = status == BillingStatus.Cancelled ? start.AddDays(1) : null
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        return billing;
    }

    // A client whose name and email a spreadsheet would run, and the adviser's own lines starting with - and =.
    private static async Task SeedExportInvoiceAsync(IPRODbContext db, int agentId, DateTime issued)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "=HYPERLINK(1)", LastName = "Example", Email = "@client.example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var invoice = new ClientInvoice
        {
            AgentUserId = agentId, ClientId = client.Id,
            DocumentType = ClientInvoiceDocumentType.Invoice, Status = ClientInvoiceStatus.Sent,
            DocumentNumber = $"B22-{Guid.NewGuid():N}"[..20], SubTotal = 300m, Total = 300m, Currency = "CAD",
            ViewToken = Guid.NewGuid().ToString("N"), IssueDate = issued, DueDate = issued.AddDays(30)
        };
        invoice.LineItems.Add(new ClientInvoiceLineItem { Description = "- Tax return 2025", Quantity = 1, UnitPrice = 200m, Amount = 200m, IsTaxable = false, SortOrder = 0 });
        invoice.LineItems.Add(new ClientInvoiceLineItem { Description = "=Plan, review", Quantity = 1, UnitPrice = 100m, Amount = 100m, IsTaxable = false, SortOrder = 1 });
        db.ClientInvoices.Add(invoice);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    // Invoices around one month (`start`): in it, before it, after it, paid on its last evening in Toronto (after
    // midnight UTC), paid with no date, old and unpaid, drafts, void, an estimate, another currency.
    private static async Task SeedMixAsync(IPRODbContext db, int agentId, DateTime start)
    {
        var end = start.AddMonths(1).AddDays(-1);
        var client = new Client { AgentUserId = agentId, FirstName = "Ava", LastName = "Example", Email = $"{Guid.NewGuid():N}"[..12] + "@example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var n = 0;
        void Add(string tag, ClientInvoiceStatus status, DateTime issued, decimal total, DateTime? paidAt = null,
            ClientInvoiceDocumentType type = ClientInvoiceDocumentType.Invoice, string currency = "CAD", decimal taxRate = 0.13m)
        {
            var tax = Math.Round(total * taxRate / (1 + taxRate), 2);
            db.ClientInvoices.Add(new ClientInvoice
            {
                AgentUserId = agentId, ClientId = client.Id, DocumentType = type, Status = status,
                DocumentNumber = $"B22-{++n:00}-{tag}", SubTotal = total - tax, TaxAmount = tax, TaxRate = taxRate, TaxRegion = taxRate == 0 ? "" : "ON",
                Total = total, Currency = currency, ViewToken = Guid.NewGuid().ToString("N"),
                IssueDate = issued, DueDate = issued.AddDays(30), PaidAt = paidAt
            });
        }
        Add("SENT", ClientInvoiceStatus.Sent, start.AddDays(3), 113m);
        Add("LATE", ClientInvoiceStatus.Paid, start.AddDays(5), 226m, paidAt: end.AddDays(1).AddHours(2));     // 9 or 10 p.m. on the last day in Toronto
        Add("OLD", ClientInvoiceStatus.Sent, start.AddDays(-400), 339m);
        Add("EARLIER", ClientInvoiceStatus.Paid, start.AddDays(-60), 452m, paidAt: start.AddDays(10).AddHours(15));
        Add("BEFORE", ClientInvoiceStatus.Paid, start.AddDays(-90), 565m, paidAt: start.AddDays(-30));
        Add("AFTER", ClientInvoiceStatus.Paid, end.AddDays(3), 678m, paidAt: start.AddDays(12).AddHours(15));
        Add("NEXT", ClientInvoiceStatus.Paid, start.AddDays(8), 791m, paidAt: end.AddDays(2).AddHours(15));
        Add("NODATE", ClientInvoiceStatus.Paid, start.AddDays(1), 904m);
        Add("TWOYEARS", ClientInvoiceStatus.Paid, start.AddYears(-2), 1017m, paidAt: start.AddYears(-2).AddDays(5));
        Add("DRAFT", ClientInvoiceStatus.Draft, start.AddDays(2), 50m);
        Add("VOID", ClientInvoiceStatus.Void, start.AddDays(2), 60m);
        Add("DECLINED", ClientInvoiceStatus.Declined, start.AddDays(2), 70m);
        Add("EST", ClientInvoiceStatus.Sent, start.AddDays(2), 80m, type: ClientInvoiceDocumentType.Estimate);
        Add("USD", ClientInvoiceStatus.Approved, start.AddDays(4), 100m, currency: "USD", taxRate: 0m);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    // A referrer with a code, the program on, and a friend signed up with it (ReferAFriend532Tests' shape).
    private static async Task<(int ReferrerId, int FriendId, int RuleId)> SeedReferralAsync(IPRODbContext db)
    {
        await ReferralProgram.SaveSettingsAsync(db, true, 50m, 50m, Now);
        var referrerId = await SeedAgentAsync(db, "b22f");
        var ruleId = await db.AgentUsers.AsNoTracking().Where(a => a.Id == referrerId).Select(a => a.PackageId).SingleAsync();
        var referrer = await db.AgentUsers.SingleAsync(a => a.Id == referrerId);
        referrer.FirstName = "Jane";
        referrer.LastName = "Doe";
        referrer.Phone = "416-555-0101";
        referrer.RegistrationIpAddress = "198.51.100.11";
        await db.SaveChangesAsync();
        var code = await ReferralProgram.GetOrCreateCodeAsync(db, referrerId, referrer.FirstName, Now);
        var friend = new AgentUser
        {
            UserName = $"b22b-{Guid.NewGuid():N}"[..20], DomainName = $"b22b-{Guid.NewGuid():N}"[..24],
            FirstName = "Bob", LastName = "Moore", CompanyName = "Moore Group", Email = $"b22b-{Guid.NewGuid():N}"[..14] + "@example.test",
            Phone = "416-555-0202", RegistrationIpAddress = "198.51.100.22", PromotionCode = code.Code, PackageId = ruleId
        };
        db.Add(friend);
        await db.SaveChangesAsync();
        Assert.NotNull(await ReferralProgram.RecordSignupAsync(db, friend, Now.AddHours(-2)));
        db.ChangeTracker.Clear();
        return (referrerId, friend.Id, ruleId);
    }

    private static async Task<int> SeedEarnedReferralAsync(IPRODbContext db)
    {
        var referrerId = await SeedAgentAsync(db, "b22m");
        var referral = new Referral
        {
            AgentUserId = referrerId, FriendAgentUserId = 950000 + Random.Shared.Next(10000), Code = "TEST-B22",
            FriendName = "Bob Moore", RewardAmount = 50m, Stage = ReferralStages.Earned,
            SignedUpAt = Now.AddDays(-70), EarnedAt = Now.AddDays(-25), RewardNet = 50m, RewardTax = 6.50m, RewardGross = 56.50m,
            RewardTaxRate = 0.13m, RewardTaxRegion = "ON HST", RefundPlan = "SALE-B22=56.50", RefundWindowEndsAt = Now.AddDays(40)
        };
        db.Referrals.Add(referral);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return referral.Id;
    }

    private static Task<long> LastCreditNoteAsync(IPRODbContext db) =>
        db.NumberSequences.AsNoTracking().Where(n => n.Key == $"credit-note:{Now:yyyy}").Select(n => n.LastValue).SingleAsync();

    private static ClientInvoicesController Invoices(IPRODbContext db, int agentId) =>
        Wire(new ClientInvoicesController(db, new GrantAll(), new ClientInvoiceService(new UnitOfWork(db)), new NoEmail(),
            new ConfigurationBuilder().Build()), agentId);

    private static PayPalBillingService NewService(IPRODbContext db) => Service(db, new NoNetwork());

    private static PayPalBillingService Service(IPRODbContext db, IHttpClientFactory http, bool withCredentials = false) => new(
        new UnitOfWork(db), db, http, new NoEmail(),
        Options.Create(withCredentials ? new PayPalSettings { ClientId = "test-client", ClientSecret = "test-secret" } : new PayPalSettings()),
        new ConfigurationBuilder().Build(), NullLogger<PayPalBillingService>.Instance);

    private static T Wire<T>(T controller, int agentId) where T : Controller
    {
        var ctx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        controller.TempData = new TempDataDictionary(ctx, new NoTempData());
        return controller;
    }

    private sealed class Payers : Dictionary<string, string>, IReferralPayerLookup
    {
        public Task<(bool Reached, string PayerId)> PayerAsync(string subscriptionId) =>
            Task.FromResult((true, TryGetValue(subscriptionId, out var payer) ? payer : string.Empty));
    }

    private sealed class NoEmail : IEmailService
    {
        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            Task.FromResult(true);
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            Task.FromResult(EmailSendResult.Sent());
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }

    private sealed class GrantAll : IPRO.Business.Interfaces.IPackageEntitlementService
    {
        public Task<IPRO.Business.Interfaces.PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new IPRO.Business.Interfaces.PackageFeatureAccess { FeatureCode = featureCode, IsIncluded = true });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(true);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.Distinct().ToDictionary(a => a, _ => true));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class NoNetwork : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    // PayPal as it answers for a subscription id it does not know: a token, then 404 for the subscription.
    private sealed class NotFoundPayPal : IHttpClientFactory
    {
        public int SubscriptionReads;
        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler : HttpMessageHandler
        {
            private readonly NotFoundPayPal _owner;
            public Handler(NotFoundPayPal owner) => _owner = owner;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url.Contains("/v1/oauth2/token"))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"access_token\":\"token-b22\",\"expires_in\":32400}", Encoding.UTF8, "application/json")
                    });
                if (url.Contains("/v1/billing/subscriptions/")) Interlocked.Increment(ref _owner.SubscriptionReads);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"name\":\"RESOURCE_NOT_FOUND\"}", Encoding.UTF8, "application/json")
                });
            }
        }
    }
}
