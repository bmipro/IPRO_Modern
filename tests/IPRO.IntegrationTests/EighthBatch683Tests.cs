using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Admin.Infrastructure;
using IPRO.Billing;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: an eighth batch, the four second-checked Mediums that needed the owner's
// decision (given 2026-11-29: "go with your recommendations"), and TODO 688, his own observation.
//   A02-03  the revenue period was cut by UTC day while each document is dated on its adviser's clock
//   A02-06  a tax rate change never reaches a running subscription, and the page did not say so
//   A01-04  SuperAdmin behind the Microsoft sign-in: the code now notices if that door is off; 12-character passwords
//   W01-03  sign-up emailed a welcome to an address nothing had proved; the owner's notice had no hourly limit
//   688     an invoice from an adviser with no payment method saved told the client nothing about how to pay
public class EighthBatch683Tests
{
    // ---------------------------------------------------------------- A02-03

    [Fact]
    public async Task A_revenue_period_holds_the_invoices_dated_inside_it_on_their_advisers_clock()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var toronto = await SeedAdviserAsync(db, "America/Toronto", "Ontario");
        var vancouver = await SeedAdviserAsync(db, "America/Vancouver", "British Columbia");
        // September 30, 9:30 in the evening in Toronto: October 1 in UTC. The page of this invoice says September 30.
        await SeedInvoiceAsync(db, toronto, "T-SEP30-EVENING", new DateTime(2026, 10, 1, 1, 30, 0, DateTimeKind.Utc));
        // October 1, 1:00 in the morning in Toronto.
        await SeedInvoiceAsync(db, toronto, "T-OCT01", new DateTime(2026, 10, 1, 5, 0, 0, DateTimeKind.Utc));
        // September 30, 11:30 at night in Vancouver: 6:30 in the morning of October 1 in UTC.
        await SeedInvoiceAsync(db, vancouver, "V-SEP30-NIGHT", new DateTime(2026, 10, 1, 6, 30, 0, DateTimeKind.Utc));
        // July 1, half past midnight in Toronto: the first day of the third quarter.
        await SeedInvoiceAsync(db, toronto, "T-JUL01", new DateTime(2026, 7, 1, 4, 30, 0, DateTimeKind.Utc));
        // June 30, 10 in the evening in Toronto: July 1 in UTC, and not in the third quarter.
        await SeedInvoiceAsync(db, toronto, "T-JUN30-EVENING", new DateTime(2026, 7, 1, 2, 0, 0, DateTimeKind.Utc));
        db.ChangeTracker.Clear();

        async Task<List<string>> NumbersAsync(DateTime from, DateTime to)
        {
            var view = Assert.IsType<ViewResult>(await new ReportsController(new UnitOfWork(db)).Revenue(from, to));
            return Assert.IsAssignableFrom<IEnumerable<Invoice>>(view.Model).Select(i => i.InvoiceNumber).OrderBy(n => n).ToList();
        }

        Assert.Equal(new[] { "T-JUL01", "T-SEP30-EVENING", "V-SEP30-NIGHT" }, await NumbersAsync(new DateTime(2026, 7, 1), new DateTime(2026, 9, 30)));
        Assert.Equal(new[] { "T-OCT01" }, await NumbersAsync(new DateTime(2026, 10, 1), new DateTime(2026, 12, 31)));
        Assert.Equal(new[] { "T-JUN30-EVENING" }, await NumbersAsync(new DateTime(2026, 4, 1), new DateTime(2026, 6, 30)));
        // One day: exactly the documents that carry that date.
        Assert.Equal(new[] { "T-SEP30-EVENING", "V-SEP30-NIGHT" }, await NumbersAsync(new DateTime(2026, 9, 30), new DateTime(2026, 9, 30)));

        // The export reads the same rows.
        var csv = Assert.IsType<FileContentResult>(await new ReportsController(new UnitOfWork(db)).InvoicesCsv(new DateTime(2026, 10, 1), new DateTime(2026, 12, 31)));
        var text = Encoding.UTF8.GetString(csv.FileContents);
        Assert.Contains("T-OCT01", text);
        Assert.DoesNotContain("T-SEP30-EVENING", text);
        Assert.DoesNotContain("V-SEP30-NIGHT", text);
    }

    // ---------------------------------------------------------------- A02-06

    [Fact]
    public async Task A_changed_tax_rate_lists_the_running_subscriptions_still_invoiced_at_the_old_one()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        db.AddRange(
            new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "Ontario", TaxLabel = "HST", Rate = 0.13m },
            new ProvinceTaxRate { ProvinceCode = "NS", ProvinceName = "Nova Scotia", TaxLabel = "HST", Rate = 0.15m },
            new ProvinceTaxRate { ProvinceCode = "AB", ProvinceName = "Alberta", TaxLabel = "GST", Rate = 0.05m });
        await db.SaveChangesAsync();
        var ontario = await SeedAdviserAsync(db, "America/Toronto", "Ontario");
        var novaScotia = await SeedAdviserAsync(db, "America/Halifax", "Nova Scotia");
        var american = await SeedAdviserAsync(db, "America/New_York", "New York", country: "United States");
        var comped = await SeedAdviserAsync(db, "America/Halifax", "Nova Scotia");
        var cancelled = await SeedAdviserAsync(db, "America/Halifax", "Nova Scotia");
        await SeedInvoiceAsync(db, ontario, "ON-1", DateTime.UtcNow.AddDays(-40), rate: 0.13m, region: "ON HST");
        await SeedInvoiceAsync(db, ontario, "ON-2", DateTime.UtcNow.AddDays(-10), rate: 0.13m, region: "ON HST");
        await SeedInvoiceAsync(db, novaScotia, "NS-1", DateTime.UtcNow.AddDays(-12), rate: 0.15m, region: "NS HST");
        await SeedInvoiceAsync(db, american, "US-1", DateTime.UtcNow.AddDays(-12), rate: 0m, region: "US");
        await SeedInvoiceAsync(db, comped, "NS-COMPED", DateTime.UtcNow.AddDays(-12), rate: 0.15m, region: "NS HST");
        await SeedInvoiceAsync(db, cancelled, "NS-CANCELLED", DateTime.UtcNow.AddDays(-12), rate: 0.15m, region: "NS HST");
        await db.Billings.Where(b => b.Id == comped.BillingId).ExecuteUpdateAsync(u => u.SetProperty(b => b.PayPalSubscriptionId, string.Empty));
        await db.Billings.Where(b => b.Id == cancelled.BillingId).ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, BillingStatus.Cancelled));
        db.ChangeTracker.Clear();

        // Every rate as invoiced: nobody is listed.
        Assert.Empty(await SubscriptionTaxDrift.ListAsync(db));

        // Nova Scotia goes from 15% to 14%, as it did. The running, paid subscription there is listed; the one that
        // costs nothing, the cancelled one, Ontario and the American are not.
        await db.ProvinceTaxRates.Where(t => t.ProvinceCode == "NS").ExecuteUpdateAsync(u => u.SetProperty(t => t.Rate, 0.14m));
        var listed = Assert.Single(await SubscriptionTaxDrift.ListAsync(db));
        Assert.Equal((novaScotia.AgentId, "NS-1", 0.15m, "NS HST", 0.14m, "NS HST"),
            (listed.AgentUserId, listed.LastInvoiceNumber, listed.InvoicedRate, listed.InvoicedRegion, listed.TodaysRate, listed.TodaysRegion));

        // An adviser who moved province is on another rate too: their LAST invoice decides, not an earlier one.
        await db.AgentUsers.Where(a => a.Id == ontario.AgentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.Province, "AB"));
        var two = await SubscriptionTaxDrift.ListAsync(db);
        Assert.Equal(new[] { "ON-2", "NS-1" }, two.Select(r => r.LastInvoiceNumber));
        Assert.Equal((0.13m, 0.05m, "AB GST"), (two[0].InvoicedRate, two[0].TodaysRate, two[0].TodaysRegion));

        // The rule for today's rate is the one a new subscription is taxed with.
        var rates = await db.ProvinceTaxRates.AsNoTracking().ToListAsync();
        Assert.Equal((0.14m, "NS HST"), SubscriptionTaxDrift.Today("Canada", "Nova Scotia", rates));
        Assert.Equal((0.13m, "ON HST"), SubscriptionTaxDrift.Today("CA", "on", rates));
        Assert.Equal((0m, "US"), SubscriptionTaxDrift.Today("USA", "Ontario", rates));
        Assert.Equal((0m, "France"), SubscriptionTaxDrift.Today("France", "", rates));
        Assert.Equal(0m, SubscriptionTaxDrift.Today("Canada", "Yukon", rates).Rate);   // no active row: none, as checkout does

        // The page says what a saved rate does and does not reach, and shows the list.
        var page = await RouteNameBinding686Tests.RenderAdminAsync("/Views/TaxRates/Index.cshtml",
            new IPRO.Admin.Models.TaxRateEditViewModel(), new Dictionary<string, object?> { ["Drift"] = two, ["Zone"] = "America/Toronto" });
        Assert.Contains("It does <strong>not</strong> change a subscription that is already running", page);
        Assert.Contains("every adviser's own invoices to their clients", page);
        Assert.Contains("These 2 running subscriptions were last invoiced at a different rate", page);
        Assert.Contains($"href=\"/Agents/Details/{novaScotia.AgentId}\"", page);
        Assert.Contains("15%", page);
        Assert.Contains("14%", page);
        var none = await RouteNameBinding686Tests.RenderAdminAsync("/Views/TaxRates/Index.cshtml",
            new IPRO.Admin.Models.TaxRateEditViewModel(), new Dictionary<string, object?> { ["Drift"] = Array.Empty<SubscriptionTaxDrift.Row>() });
        Assert.Contains("None. Every running, paid subscription was last invoiced at the rate its agent's address gives today.", none);
        var controller = Read(@"src\IPRO.Admin\Controllers\TaxRatesController.cs");
        Assert.Contains("ViewBag.Drift = await IPRO.Billing.SubscriptionTaxDrift.ListAsync(_uow.Context);", controller);
        Assert.Contains("still charged and invoiced at another rate: see the list below.", controller);
    }

    // ---------------------------------------------------------------- A01-04

    [Fact]
    public void SuperAdmin_serves_nothing_without_the_microsoft_sign_in_in_front_of_it()
    {
        // With the door on, App Service writes who signed in on every request it lets through.
        Assert.True(MicrosoftFrontDoor.Allows(required: true, "/AdminDashboard", personId: "0f8c1a6e-1111-2222-3333-444455556666", person: null));
        Assert.True(MicrosoftFrontDoor.Allows(required: true, "/Admin/Login", personId: null, person: "eyJhdXRoX3R5cCI6ImFhZCJ9"));
        // Without it: nothing but the two paths the door itself leaves open for the deploy check.
        foreach (var path in new[] { "/", "/Admin/Login", "/AdminUsers", "/hangfire", "/css/site.css", "/health/other", "/healthz" })
            Assert.False(MicrosoftFrontDoor.Allows(required: true, path, personId: null, person: " "));
        Assert.True(MicrosoftFrontDoor.Allows(required: true, "/health", null, null));
        Assert.True(MicrosoftFrontDoor.Allows(required: true, "/HEALTH/version", null, null));
        // Not required (this PC): everything passes.
        Assert.True(MicrosoftFrontDoor.Allows(required: false, "/Admin/Login", null, null));

        // 690: App Service's own start request, sent to the container past the sign-in, is answered "not here" by
        // the check itself (a 404, nothing of the app, no failure line); it is not let into the app, and no other
        // path gets that answer.
        Assert.Equal(MicrosoftFrontDoor.Answer.NotHere, MicrosoftFrontDoor.AnswerFor(true, "/robots933456.txt", null, null));
        Assert.Equal(MicrosoftFrontDoor.Answer.NotHere, MicrosoftFrontDoor.AnswerFor(true, "/ROBOTS933456.TXT", null, " "));
        Assert.False(MicrosoftFrontDoor.Allows(required: true, "/robots933456.txt", null, null));
        foreach (var path in new[] { "/robots.txt", "/robots933456.txt/", "/robots933456.txt/Admin/Login", "/x/robots933456.txt", "/", "/Admin/Login" })
            Assert.Equal(MicrosoftFrontDoor.Answer.Closed, MicrosoftFrontDoor.AnswerFor(true, path, null, null));
        Assert.Equal(MicrosoftFrontDoor.Answer.Serve, MicrosoftFrontDoor.AnswerFor(true, "/robots933456.txt", "0f8c1a6e-1111-2222-3333-444455556666", null));
        Assert.Equal(MicrosoftFrontDoor.Answer.Serve, MicrosoftFrontDoor.AnswerFor(true, "/health", null, null));
        Assert.Equal(MicrosoftFrontDoor.Answer.Serve, MicrosoftFrontDoor.AnswerFor(false, "/Admin/Login", null, null));
        var door = Read(@"src\IPRO.Admin\Infrastructure\MicrosoftFrontDoor.cs");
        var notHere = door.IndexOf("if (answer == Answer.NotHere)", StringComparison.Ordinal);
        Assert.True(notHere > 0 && notHere < door.IndexOf("logger.LogError(\"[FrontDoor]", StringComparison.Ordinal));
        Assert.Contains("context.Response.StatusCode = StatusCodes.Status404NotFound;", door);

        // Required everywhere but Development, unless the setting says otherwise.
        static IConfiguration Settings(string? value) => new ConfigurationBuilder()
            .AddInMemoryCollection(value == null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["Admin:RequireMicrosoftSignIn"] = value }).Build();
        Assert.True(MicrosoftFrontDoor.IsRequired(Settings(null), new Env("Production")));
        Assert.True(MicrosoftFrontDoor.IsRequired(Settings(null), new Env("Staging")));
        Assert.False(MicrosoftFrontDoor.IsRequired(Settings(null), new Env("Development")));
        Assert.False(MicrosoftFrontDoor.IsRequired(Settings("false"), new Env("Production")));
        Assert.True(MicrosoftFrontDoor.IsRequired(Settings("true"), new Env("Development")));

        // First in the pipeline, before a file or a page is served; and the door's own open paths are these two.
        var program = Read(@"src\IPRO.Admin\Program.cs");
        var guard = program.IndexOf("app.UseMicrosoftFrontDoor();", StringComparison.Ordinal);
        Assert.True(guard > 0 && guard < program.IndexOf("app.UseStaticFiles();", StringComparison.Ordinal));
        Assert.True(guard < program.IndexOf("app.UseExceptionHandler(", StringComparison.Ordinal));
        Assert.Contains("SuperAdmin is closed.", MicrosoftFrontDoor.ClosedText);
    }

    [Fact]
    public async Task A_new_or_changed_superadmin_password_needs_twelve_characters()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var boss = new AdminUser { Username = "boss", FullName = "The Boss", Role = "SuperAdmin", IsActive = true };
        boss.PasswordHash = new PasswordHasher<AdminUser>().HashPassword(boss, "short-pw");   // 8 characters, from before
        var other = new AdminUser { Username = "helper", FullName = "A Helper", Role = "Support", IsActive = true };
        other.PasswordHash = new PasswordHasher<AdminUser>().HashPassword(other, "another-old");
        db.AddRange(boss, other);
        await db.SaveChangesAsync();
        var before = other.PasswordHash;
        AdminUsersController Screen() => Lock583.Prepare(new AdminUsersController(new UnitOfWork(db), new PasswordHasher<AdminUser>(),
                new AdminAuditLogService(new UnitOfWork(db)), new RecordingLogger().For<AdminUsersController>()),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, boss.Id.ToString()), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", "SuperAdmin")));

        Assert.Equal(12, AdminUsersController.MinimumPasswordLength);
        var refused = Screen();
        await refused.ResetPassword(other.Id, "eleven-char");   // 11
        Assert.Equal("Password must be at least 12 characters.", refused.TempData["Error"]);
        Assert.Equal(before, await db.AdminUsers.AsNoTracking().Where(u => u.Id == other.Id).Select(u => u.PasswordHash).SingleAsync());

        var taken = Screen();
        await taken.ResetPassword(other.Id, "twelve-chars");    // 12
        Assert.Null(taken.TempData["Error"]);
        Assert.NotEqual(before, await db.AdminUsers.AsNoTracking().Where(u => u.Id == other.Id).Select(u => u.PasswordHash).SingleAsync());

        foreach (var view in new[] { @"src\IPRO.Admin\Views\AdminUsers\Create.cshtml", @"src\IPRO.Admin\Views\AdminUsers\Edit.cshtml" })
            Assert.Contains("At least 12 characters.", Read(view));
    }

    // ---------------------------------------------------------------- W01-03

    [Fact]
    public async Task A_sign_up_is_welcomed_by_email_when_its_subscription_starts_and_only_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0103", "w0103@example.test");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:PortalBaseUrl"] = "https://app.example.test" }).Build();
        var email = new PortalBatch598Tests.RecordingEmail();
        var plan = new Gate { Gated = true };

        async Task<bool> AskAsync()
        {
            await using var db = testDb.CreateContext();
            return await SignupWelcome.SendIfOwedAsync(db, plan, email, config, agentId, NullLogger.Instance);
        }

        // Nothing owed (an account from before, or one welcomed at sign-up with a trial invitation): nothing sent.
        plan.Gated = false;
        Assert.False(await AskAsync());
        plan.Gated = true;

        await using (var db = testDb.CreateContext())
        {
            Assert.True(await SignupWelcome.QueueAsync(db, agentId));
            Assert.True(await SignupWelcome.QueueAsync(db, agentId));   // twice over: still one row
            Assert.Equal(1, await db.PendingSignupWelcomes.CountAsync(w => w.AgentUserId == agentId));
        }

        // Still limited to Billing (they have not paid): the welcome stays owed, whoever asks and however often.
        Assert.False(await AskAsync());
        Assert.False(await AskAsync());
        Assert.Empty(email.Sent);

        // The subscription has started. Asked from several pages at once: one email.
        plan.Gated = false;
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => AskAsync()));
        Assert.Single(answers, sent => sent);
        var welcome = Assert.Single(email.Sent);
        Assert.Equal(("w0103@example.test", "Account Registration"), (welcome.To, welcome.Subject));
        Assert.False(await AskAsync());
        Assert.Single(email.Sent);
        await using (var db = testDb.CreateContext())
            Assert.Equal(0, await db.PendingSignupWelcomes.CountAsync());

        // The row goes with the account, and without the table sign-up welcomes at once, as it always did.
        Assert.Contains("PendingSignupWelcomes", AgentDataEraser.CoveredTables);
        await using (var db = testDb.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE `PendingSignupWelcomes`");
            Assert.False(await SignupWelcome.QueueAsync(db, agentId));
            Assert.False(await SignupWelcome.SendIfOwedAsync(db, plan, email, config, agentId, NullLogger.Instance));
            await StartupSchemaRepair.EnsurePendingSignupWelcomeSchemaAsync(db);
            await StartupSchemaRepair.EnsurePendingSignupWelcomeSchemaAsync(db);
            Assert.True(await SignupWelcome.QueueAsync(db, agentId));
        }
        foreach (var program in new[] { @"src\IPRO.Web\Program.cs", @"src\IPRO.Admin\Program.cs" })
            Assert.Contains("StartupSchemaRepair.EnsurePendingSignupWelcomeSchemaAsync(db)", Read(program));

        // Where sign-up decides, and where a started subscription is noticed.
        var account = Read(@"src\IPRO.Web\Controllers\AccountController.cs");
        Assert.Contains("if (trialInvite != null || !await SignupWelcome.QueueAsync(_db, agent.Id))", account);
        Assert.Contains("await SignupWelcome.SendIfOwedAsync(HttpContext, agent.Id);", account);
        var billing = Read(@"src\IPRO.Web\Controllers\BillingController.cs");
        Assert.Equal(2, billing.Split("await SignupWelcome.SendIfOwedAsync(HttpContext, AgentId);").Length - 1);
        Assert.Contains("await SignupWelcome.SendIfOwedAsync(HttpContext, agentId);", Read(@"src\IPRO.Web\Controllers\DashboardController.cs"));
        // A page with no services (a controller made by a test) is not cost anything.
        await SignupWelcome.SendIfOwedAsync(null, agentId);
        await SignupWelcome.SendIfOwedAsync(new Microsoft.AspNetCore.Http.DefaultHttpContext(), agentId);
    }

    [Fact]
    public async Task The_owners_sign_up_notice_goes_ten_times_an_hour_and_the_tenth_says_so()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var now = DateTime.UtcNow;
        Task<bool> TakeAsync(DateTime at) => AdviserSendAllowances.TryTakeAsync(db, AdviserSendAllowances.Platform, AdviserSendAllowances.SignupNotice,
            TimeSpan.Zero, IPRO.Web.Controllers.AccountController.SignupNoticesAnHour, TimeSpan.FromHours(1), at);

        Assert.Equal(10, IPRO.Web.Controllers.AccountController.SignupNoticesAnHour);
        for (var i = 1; i <= 10; i++) Assert.True(await TakeAsync(now.AddSeconds(i)));   // no wait between them
        Assert.Equal(10, await AdviserSendAllowances.SentInWindowAsync(db, AdviserSendAllowances.Platform, AdviserSendAllowances.SignupNotice));
        Assert.Equal(0, await AdviserSendAllowances.SentInWindowAsync(db, 12345, AdviserSendAllowances.SignupNotice));
        Assert.False(await TakeAsync(now.AddMinutes(30)));
        Assert.False(await TakeAsync(now.AddMinutes(59)));
        Assert.True(await TakeAsync(now.AddMinutes(61)));    // the next hour starts again

        // Without the table (its start-up step failed) the notice still goes, and nothing is counted.
        await db.Database.ExecuteSqlRawAsync("DROP TABLE `AdviserSendAllowances`");
        Assert.True(await TakeAsync(now.AddMinutes(62)));
        Assert.Equal(0, await AdviserSendAllowances.SentInWindowAsync(db, AdviserSendAllowances.Platform, AdviserSendAllowances.SignupNotice));

        // The notice stays at sign-up, before PayPal (551), and the tenth of an hour says it is the last.
        var account = Read(@"src\IPRO.Web\Controllers\AccountController.cs");
        Assert.Contains("if (sentThisHour >= SignupNoticesAnHour)", account);
        Assert.Contains("await SignupNotice.SendAsync(_email, _configuration, _logger, notice);", account);
        Assert.Contains("This is sign-up notice number 10 in one hour.", IPRO.Web.Controllers.AccountController.SignupNoticesLastText);
        Assert.Contains("every sign-up is listed under Agents in SuperAdmin", IPRO.Web.Controllers.AccountController.SignupNoticesLastText);
    }

    // ---------------------------------------------------------------- 688

    [Fact]
    public async Task An_invoice_with_no_way_to_pay_online_tells_the_client_whom_to_contact_and_tells_the_adviser()
    {
        var agent = new AgentUser { Id = 7, FirstName = "Pat", LastName = "Lee", CompanyName = "Lee Advisory", Email = "pat@lee.example", Phone = "416-555-0146", TimeZone = "America/Toronto" };
        ClientInvoice Document(ClientInvoiceDocumentType type, ClientInvoiceStatus status) => new()
        {
            Id = 12, AgentUserId = 7, ClientId = 31, DocumentType = type, Status = status, DocumentNumber = "INV-1003",
            ViewToken = "380b85aca14c4433bcfee5fc9b054592", IssueDate = new DateTime(2026, 11, 29), DueDate = new DateTime(2026, 12, 14), SubTotal = 100m, Total = 100m, Currency = "CAD",
            AgentUser = agent, Client = new Client { Id = 31, AgentUserId = 7, FirstName = "Ava", LastName = "Chen", Email = "ava@example.test" },
            LineItems = new List<ClientInvoiceLineItem> { new() { Description = "Planning session", Quantity = 1, UnitPrice = 100m, Amount = 100m, SortOrder = 0 } }
        };
        var paypal = new List<PayOption> { new("PayPal", "Pay with PayPal", "https://paypal.me/leeadvisory/100.00CAD", null, null) };
        Task<string> ClientPageAsync(ClientInvoice document, IReadOnlyList<PayOption> options) =>
            PortalScreens637Tests.RenderAsync("/Views/ClientDocument/Show.cshtml", "/invoice/380b85aca14c4433bcfee5fc9b054592", document,
                new Dictionary<string, object?> { ["Agent"] = agent, ["IsPublicView"] = true, ["PayOptions"] = options });
        Task<string> AdviserPageAsync(ClientInvoice document, IReadOnlyList<PayOption>? options) =>
            PortalScreens637Tests.RenderAsync("/Views/ClientInvoices/Details.cshtml", "/portal/ClientInvoices/Details/12", document,
                new Dictionary<string, object?> { ["Agent"] = agent, ["PublicUrl"] = "https://app.example.test/invoice/x", ["PayOptions"] = options });
        static string Flat(string html) => System.Text.RegularExpressions.Regex.Replace(html, @"\s+", " ");
        var sent = Document(ClientInvoiceDocumentType.Invoice, ClientInvoiceStatus.Sent);

        // The client: no pay option, so how to reach the business (it used to be the status and nothing else).
        var bare = Flat(await ClientPageAsync(sent, Array.Empty<PayOption>()));
        Assert.Contains("To pay this invoice, contact Lee Advisory at <a href=\"tel:416-555-0146\">416-555-0146</a> or <a href=\"mailto:pat@lee.example\">pat@lee.example</a>.", bare);
        Assert.DoesNotContain("Pay online now", bare);
        Assert.DoesNotContain("page-notice", bare);          // the adviser's hint is never on the client's page
        // With a method saved: the Pay button and its sentence, as before, and not the new one.
        var withPay = Flat(await ClientPageAsync(sent, paypal));
        Assert.Contains("Pay online now, or contact Lee Advisory to pay another way.", withPay);
        Assert.Contains("Pay with PayPal", withPay);
        Assert.DoesNotContain("To pay this invoice, contact", withPay);
        // A paid invoice, and an estimate, ask for no payment.
        Assert.DoesNotContain("To pay this invoice, contact", await ClientPageAsync(Document(ClientInvoiceDocumentType.Invoice, ClientInvoiceStatus.Paid), Array.Empty<PayOption>()));
        Assert.DoesNotContain("To pay this invoice, contact", await ClientPageAsync(Document(ClientInvoiceDocumentType.Estimate, ClientInvoiceStatus.Sent), Array.Empty<PayOption>()));
        // No phone on file: the email alone.
        agent.Phone = string.Empty;
        Assert.Contains("To pay this invoice, contact Lee Advisory at <a href=\"mailto:pat@lee.example\">pat@lee.example</a>.", Flat(await ClientPageAsync(sent, Array.Empty<PayOption>())));
        agent.Phone = "416-555-0146";

        // The adviser: told on the invoice, before and after sending, until a method is saved.
        foreach (var status in new[] { ClientInvoiceStatus.Draft, ClientInvoiceStatus.Sent })
        {
            var hint = Flat(await AdviserPageAsync(Document(ClientInvoiceDocumentType.Invoice, status), Array.Empty<PayOption>()));
            Assert.Contains("Your client will see no Pay button on this invoice, only how to reach you.", hint);
            Assert.Contains("<a href=\"/portal/Payments\">Client Invoices &rarr; Payments</a>.", hint);
        }
        Assert.DoesNotContain("Your client will see no Pay button", await AdviserPageAsync(sent, paypal));
        Assert.DoesNotContain("Your client will see no Pay button", await AdviserPageAsync(Document(ClientInvoiceDocumentType.Invoice, ClientInvoiceStatus.Paid), Array.Empty<PayOption>()));
        Assert.DoesNotContain("Your client will see no Pay button", await AdviserPageAsync(Document(ClientInvoiceDocumentType.Estimate, ClientInvoiceStatus.Sent), Array.Empty<PayOption>()));
        // The page is given the pay options the client will see.
        Assert.Contains("ViewBag.PayOptions = PaymentMethodLinks.OptionsFor(methods, (ViewBag.Agent as AgentUser)?.DefaultPaymentLink, invoice);",
            Read(@"src\IPRO.Web\Controllers\ClientInvoicesController.cs"));
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Seeded(int AgentId, int BillingId);

    private static async Task<Seeded> SeedAdviserAsync(IPRODbContext db, string timeZone, string province, string country = "Canada")
    {
        var rule = new BillingRule { PackageName = $"IPro-{Guid.NewGuid():N}"[..20], MonthlyPrice = 40m, AnnualPrice = 400m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"b8-{Guid.NewGuid():N}"[..20], Email = $"b8-{Guid.NewGuid():N}"[..12] + "@example.test",
            FirstName = "Bea", LastName = "Eight", CompanyName = "Eight Advisory", DomainName = $"b8-{Guid.NewGuid():N}"[..24],
            Country = country, Province = province, TimeZone = timeZone, PackageId = rule.Id, IsActive = true
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var billing = new IPRO.Entities.Billing
        {
            AgentUserId = agent.Id, BillingRuleId = rule.Id, Amount = 40m, Status = BillingStatus.Active, Period = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow.AddDays(-60), PayPalSubscriptionId = $"I-{Guid.NewGuid():N}"[..14]
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        return new Seeded(agent.Id, billing.Id);
    }

    private static async Task SeedInvoiceAsync(IPRODbContext db, Seeded adviser, string number, DateTime issuedAtUtc, decimal rate = 0.13m, string region = "ON HST")
    {
        db.Add(new Invoice
        {
            BillingId = adviser.BillingId, AgentUserId = adviser.AgentId, InvoiceNumber = number,
            SubTotal = 40m, TaxRate = rate, TaxAmount = Math.Round(40m * rate, 2), TaxRegion = region, Total = 40m + Math.Round(40m * rate, 2),
            PayPalTransactionId = $"TXN-{number}", IssuedAt = issuedAtUtc, IsPaid = true
        });
        await db.SaveChangesAsync();
    }

    private sealed class Gate : IPackageEntitlementService
    {
        public bool Gated { get; set; }
        public Task<PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new PackageFeatureAccess { FeatureCode = featureCode, FeatureName = featureCode, IsIncluded = !Gated });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(!Gated);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.ToDictionary(id => id, _ => !Gated));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(Gated);
    }

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "IPRO.Admin";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
