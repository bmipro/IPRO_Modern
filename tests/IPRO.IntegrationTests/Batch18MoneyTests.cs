using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 18, group D: the money screens. The client filter kept by paging and both exports
// (W04-08), the paid day in the adviser's zone in both invoice files (W04-09), an honest answer to Cancel Subscription
// when nothing is active, read from the subscription just cancelled (W04-10), no "Subscription activated!" page
// (W04-20), the billing page's dates in the adviser's zone (W04-22), and the reminders page saying what the button
// keeps (W04-23). The controllers run against a real MySQL database; the pages are drawn by the real Razor views.
public class Batch18MoneyTests
{
    private const string Pacific = "(GMT-08:00) Pacific Time (US & Canada)";

    // ---- W04-08: the client filter -----------------------------------------------------------------------

    [Fact]
    public async Task Paging_and_both_exports_keep_the_chosen_client_and_encode_the_search()
    {
        var page = await DrawInvoiceListAsync(clientId: 42, search: "a&b c");

        Assert.Contains("href=\"/portal/ClientInvoices/Export?documentType=all&amp;status=all&amp;clientId=42&amp;search=a%26b%20c\"", page);
        Assert.Contains("href=\"/portal/ClientInvoices/ExportQuickBooks?status=all&amp;clientId=42&amp;search=a%26b%20c\"", page);
        Assert.Contains("href=\"/portal/ClientInvoices?documentType=all&amp;status=all&amp;clientId=42&amp;search=a%26b%20c&amp;page=2\"", page);
        Assert.DoesNotContain("search=a&amp;b c", page);
    }

    [Fact]
    public async Task With_no_client_chosen_the_links_carry_no_client()
    {
        var page = await DrawInvoiceListAsync(clientId: null, search: null);

        Assert.Contains("href=\"/portal/ClientInvoices/Export?documentType=all&amp;status=all&amp;search=\"", page);
        Assert.Contains("href=\"/portal/ClientInvoices?documentType=all&amp;status=all&amp;search=&amp;page=3\"", page);
        Assert.DoesNotContain("clientId=", page);
    }

    private static Task<string> DrawInvoiceListAsync(int? clientId, string? search) =>
        PortalScreens637Tests.RenderAsync<IReadOnlyCollection<ClientInvoice>>("/Views/ClientInvoices/Index.cshtml", "/portal/ClientInvoices",
            new List<ClientInvoice>(), new Dictionary<string, object?>
            {
                ["DocumentType"] = "all",
                ["Status"] = "all",
                ["ClientId"] = clientId,
                ["Search"] = search,
                ["Page"] = 1,
                ["TotalPages"] = 3,
                ["TotalCount"] = 45,
                ["Clients"] = new List<Client>(),
            });

    // ---- W04-09: the paid day in the files ---------------------------------------------------------------

    [Fact]
    public async Task Both_invoice_files_give_the_paid_day_in_the_advisers_zone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedInvoicingAsync(db, timeZone: string.Empty);   // Eastern, the default
        // Paid at 8 p.m. in Toronto on December 31: 01:00 UTC on January 1.
        db.ClientInvoices.Add(new ClientInvoice
        {
            AgentUserId = agentId, ClientId = clientId, DocumentType = ClientInvoiceDocumentType.Invoice, Status = ClientInvoiceStatus.Paid,
            DocumentNumber = "INV-1801", ViewToken = Guid.NewGuid().ToString("N"), IssueDate = new DateTime(2025, 12, 15), DueDate = new DateTime(2025, 12, 30),
            Currency = "CAD", TaxRegion = "ON", TaxRate = 0.13m, SubTotal = 100m, TaxAmount = 13m, Total = 113m,
            PaidAt = new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc), PaidMethod = ClientInvoicePaymentMethod.EFT
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var export = Lines(Assert.IsType<FileContentResult>(await Invoices(db, agentId).Export()));
        var row = Assert.Single(export.Where(l => l.StartsWith("INV-1801,", StringComparison.Ordinal))).Split(',');
        Assert.Equal("2025-12-31", row[10]);   // Paid At

        var quickBooks = Lines(Assert.IsType<FileContentResult>(await Invoices(db, agentId).ExportQuickBooks()));
        var qbRow = Assert.Single(quickBooks.Where(l => l.StartsWith("INV-1801,", StringComparison.Ordinal))).Split(',');
        Assert.Equal("2025-12-31", qbRow[^1]);   // PaidDate
        Assert.DoesNotContain("2026-01-01", string.Join("\n", export.Concat(quickBooks)));
    }

    [Fact]
    public void An_unpaid_invoice_has_no_paid_day()
    {
        Assert.Equal(string.Empty, ClientInvoicesController.PaidDay(new ClientInvoice(), Pacific));
    }

    private static string[] Lines(FileContentResult file) =>
        Encoding.UTF8.GetString(file.FileContents).Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    // ---- W04-10: Cancel Subscription ---------------------------------------------------------------------

    [Fact]
    public async Task Cancelling_with_nothing_active_says_so_and_never_that_billing_may_continue()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await SeedInvoicingAsync(db, timeZone: string.Empty);

        var controller = Billing(db, agentId);
        Assert.IsType<RedirectToActionResult>(await controller.CancelSubscription());

        Assert.Equal(BillingController.NothingActiveToCancel, controller.TempData["Warning"]);
        Assert.False(controller.TempData.ContainsKey("Error"));
        Assert.False(controller.TempData.ContainsKey("Success"));
    }

    [Fact]
    public async Task The_cancel_message_reads_the_subscription_it_cancelled_and_gives_its_last_day_in_the_advisers_zone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await SeedInvoicingAsync(db, timeZone: Pacific);
        var ruleId = await db.AgentUsers.Where(a => a.Id == agentId).Select(a => a.PackageId).SingleAsync();
        // A monthly plan whose next billing is 03:00 UTC: in Vancouver that is the evening before.
        var nextBilling = DateTime.UtcNow.Date.AddDays(20).AddHours(3);
        var active = new IPRO.Entities.Billing
        {
            AgentUserId = agentId, BillingRuleId = ruleId, PayPalSubscriptionId = string.Empty, PayPalPlanId = string.Empty,
            Amount = 40m, Currency = "CAD", Status = BillingStatus.Active, Period = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow.AddDays(-10), NextBillingDate = nextBilling
        };
        db.Add(active);
        await db.SaveChangesAsync();
        // An older cancelled row with a later id and a far paid-through date: the newest Cancelled row, not this cancel's.
        db.Add(new IPRO.Entities.Billing
        {
            AgentUserId = agentId, BillingRuleId = ruleId, PayPalSubscriptionId = string.Empty, PayPalPlanId = string.Empty,
            Amount = 40m, Currency = "CAD", Status = BillingStatus.Cancelled, Period = BillingPeriod.Monthly,
            StartDate = new DateTime(2026, 1, 1), CancelledAt = new DateTime(2026, 2, 1), PaidThroughAt = new DateTime(2031, 6, 15, 12, 0, 0, DateTimeKind.Utc)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = Billing(db, agentId);
        Assert.IsType<RedirectToActionResult>(await controller.CancelSubscription());
        var message = Assert.IsType<string>(controller.TempData["Success"]);

        var paidThrough = (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == active.Id)).PaidThroughAt!.Value;
        var localDay = AgentTimeZoneHelper.FromUtc(paidThrough, Pacific).ToString("MMMM d, yyyy");
        var utcDay = paidThrough.ToString("MMMM d, yyyy");
        Assert.NotEqual(utcDay, localDay);   // the set-up itself: 03:00 UTC is the day before in Vancouver
        Assert.Contains($"You keep full access until {localDay}.", message);
        Assert.DoesNotContain(utcDay, message);
        Assert.DoesNotContain("2031", message);
    }

    // ---- W04-20: no "Subscription activated!" ------------------------------------------------------------

    [Fact]
    public void The_billing_controller_has_no_Success_page()
    {
        Assert.Null(typeof(BillingController).GetMethod("Success"));
        Assert.DoesNotContain("Subscription activated!", Read(@"src\IPRO.Web\Controllers\BillingController.cs"));
    }

    // ---- W04-22: the billing page's dates ----------------------------------------------------------------

    [Fact]
    public async Task The_billing_page_gives_access_trial_charge_and_change_dates_in_the_advisers_zone()
    {
        var gold = new BillingRule { Id = 2, PackageName = "IPro Gold", MonthlyPrice = 49m, IsActive = true };
        var silver = new BillingRule { Id = 1, PackageName = "IPro Silver", MonthlyPrice = 29m, IsActive = true };
        Dictionary<string, object?> Data() => new()
        {
            ["Packages"] = new List<BillingRule> { silver, gold },
            ["AllPackages"] = new List<BillingRule> { silver, gold },
            ["PackageFeatures"] = new List<PackageFeature>(),
            ["Invoices"] = new List<Invoice>(),
            ["IsAccessGated"] = false,
            ["AgentTimeZone"] = Pacific,
        };
        Task<string> DrawAsync(Dictionary<string, object?> data) =>
            PortalScreens637Tests.RenderAsync<object?>("/Views/Billing/Index.cshtml", "/portal/Billing", null, data);

        // Cancelled, paid through 03:00 UTC on December 1: the evening of November 30 in Vancouver.
        var cancelled = Data();
        cancelled["PaidThroughBilling"] = new IPRO.Entities.Billing { Id = 9, BillingRuleId = gold.Id, Status = BillingStatus.Cancelled, PaidThroughAt = new DateTime(2030, 12, 1, 3, 0, 0, DateTimeKind.Utc) };
        var page = await DrawAsync(cancelled);
        Assert.Contains("until November 30, 2030", page);
        Assert.Contains("paid period ends on November 30, 2030", page);
        Assert.DoesNotContain("December 1, 2030", page);

        // A trial that ends at 03:00 UTC on March 1.
        var trial = Data();
        trial["TrialEndsAt"] = new DateTime(2030, 3, 1, 3, 0, 0, DateTimeKind.Utc);
        var trialPage = await DrawAsync(trial);
        // 792 (the owner, 2026-12-22): the line takes the countdown's sentence and colour, and is the one box about the trial.
        Assert.Contains(", on February 28.", trialPage);
        Assert.Contains("alert-info border-0 shadow-sm mb-4 d-flex align-items-center gap-3\" data-trial-line", trialPage);
        Assert.DoesNotContain("No active subscription", trialPage);
        var lastDays = Data();
        lastDays["TrialEndsAt"] = DateTime.UtcNow.AddHours(40);
        var lastDaysPage = await DrawAsync(lastDays);
        Assert.Contains("alert-warning border-0 shadow-sm mb-4 d-flex align-items-center gap-3\" data-trial-line", lastDaysPage);
        Assert.Contains("Your free trial ends ", lastDaysPage);
        Assert.DoesNotContain("No active subscription", lastDaysPage);
        Assert.DoesNotContain("March 1, 2030", trialPage);

        // An active plan billed next at 03:00 UTC on January 1, with a downgrade taking effect then.
        var subscribed = Data();
        var when = new DateTime(2030, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        subscribed["Subscription"] = new IPRO.Entities.Billing
        {
            Id = 10, BillingRuleId = gold.Id, Status = BillingStatus.Active, Amount = 49m, Currency = "CAD", PayPalSubscriptionId = "I-TEST1801",
            Period = BillingPeriod.Monthly, StartDate = new DateTime(2029, 12, 1), NextBillingDate = when
        };
        subscribed["PendingChange"] = new SubscriptionChange
        {
            Id = 11, ChangeType = SubscriptionChangeType.Downgrade, Status = SubscriptionChangeStatus.Pending, RequestedBillingRuleId = silver.Id,
            CurrentBillingRuleId = gold.Id, Period = BillingPeriod.Monthly, EffectiveDate = when, AmountDue = 0m
        };
        var subscribedPage = await DrawAsync(subscribed);
        Assert.Contains("Next billing: December 31, 2029", subscribedPage);
        Assert.Contains("will take effect on December 31, 2029", subscribedPage);
        Assert.DoesNotContain("January 1, 2030", subscribedPage);
    }

    // ---- W04-23: what the reminders page promises --------------------------------------------------------

    [Fact]
    public void The_reminders_page_says_the_button_waits_one_day_as_the_button_does()
    {
        var page = Read(@"src\IPRO.Web\Views\ClientInvoices\Reminders.cshtml");
        Assert.DoesNotContain("no two reminders go within five days of each other, your own \"Send reminder\" button included", page);
        Assert.Contains("The button itself waits one day between reminders.", page);
        Assert.Contains("invoice.LastReminderSentAt.Value > DateTime.UtcNow.AddHours(-24)", Read(@"src\IPRO.Web\Controllers\ClientInvoicesController.cs"));
    }

    // ---- set-up ------------------------------------------------------------------------------------------

    private static ClientInvoicesController Invoices(IPRODbContext db, int agentId) =>
        Wire(new ClientInvoicesController(db, new GrantAll(), new ClientInvoiceService(new UnitOfWork(db)), null!,
            new ConfigurationBuilder().Build()), agentId);

    private static BillingController Billing(IPRODbContext db, int agentId) =>
        Wire(new BillingController(NewService(db), new UnitOfWork(db), new ConfigurationBuilder().Build(), new GrantAll(), db,
            NullLogger<BillingController>.Instance), agentId);

    private static PayPalBillingService NewService(IPRODbContext db) => new(
        new UnitOfWork(db),
        db,
        new StubHttpClientFactory(),
        new StubEmailService(),
        Options.Create(new PayPalSettings()),
        new ConfigurationBuilder().Build(),
        NullLogger<PayPalBillingService>.Instance);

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

    private static async Task<(int AgentId, int ClientId)> SeedInvoicingAsync(IPRODbContext db, string timeZone)
    {
        if (!await db.ProvinceTaxRates.AnyAsync(t => t.ProvinceCode == "ON"))
        {
            db.Add(new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "Ontario", Rate = 0.13m, TaxLabel = "13% HST", IsActive = true });
            await db.SaveChangesAsync();
        }
        var rule = new BillingRule { PackageName = ($"T18D-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t18d-{Guid.NewGuid():N}")[..20], Email = $"{Guid.NewGuid():N}@example.test", FirstName = "Pat", LastName = "Sample",
            CompanyName = "Sample Advice", Country = "Canada", Province = "ON", DomainName = ($"t18d-{Guid.NewGuid():N}")[..24], PackageId = rule.Id,
            TimeZone = timeZone
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var client = new Client { AgentUserId = agent.Id, FirstName = "Ava", LastName = "Example", Email = $"{Guid.NewGuid():N}@example.test", Province = "ON" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return (agent.Id, client.Id);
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

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class StubEmailService : IPRO.Email.IEmailService
    {
        public Task<bool> SendAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null) => Task.FromResult(true);
        public Task<IPRO.Email.EmailSendResult> SendDetailedAsync(string a, string b, string c, string d, string? e = null, IDictionary<string, string>? f = null, string? g = null, string? h = null, string? i = null) => Task.FromResult(IPRO.Email.EmailSendResult.Sent());
        public Task<bool> SendBulkAsync(IEnumerable<IPRO.Email.EmailRecipient> r, string s, string h, string? t = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string a, string b, string c, object d) => Task.FromResult(true);
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
