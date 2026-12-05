using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Admin.Models;
using IPRO.Billing;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 20, group A: SuperAdmin money and support screens.
//   A02-12  waiving a refund overflowed the note column and could overwrite a refund already marked Refunded
//   A02-13  PayPal Setup said "Live" when the app was on the sandbox, and graded a BaseUrl setting nothing reads
//   A02-14  Email Setup judged the Azure connection string with the SendGrid check
//   A02-15  a promotion code could be saved with 0 cycles, over 100 percent or a cap below 1; a package without an
//           annual price failed every permanent discount
//   A02-17  (what A01-28 left) a trial package took a 0-day trial and reminder days that are not numbers
//   A02-21  a support reply whose email failed still said "Reply sent."
//   A02-23  a ticket status of any number was saved
//   A02-27  the ticket page links lost searches with an "&" and listed every page number
public class Batch20AdminMoneyTests
{
    // ---- A02-12: waiving a refund ---------------------------------------------------------------------------

    [Fact]
    public async Task A_long_waiver_reason_on_a_long_note_is_saved_within_the_column()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var id = await PendingRefundAsync(db, new string('n', 250));
        var reason = "Goodwill " + new string('r', 391);   // 400 characters

        var result = await Admin(new RefundsController(db, new NoAudit(), new RecordingEmail(), EmptyConfig(), NullLogger<RefundsController>.Instance))
            .MarkWaived(id, reason);

        Assert.IsType<RedirectToActionResult>(result);
        var row = await db.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.Id == id);
        Assert.Equal(RefundStatus.Waived, row.RefundStatus);
        Assert.True(row.RefundResolutionNote.Length <= 500, $"{row.RefundResolutionNote.Length} characters");
        Assert.EndsWith(" | Waived: " + reason, row.RefundResolutionNote);
        Assert.NotNull(row.RefundResolvedAt);
    }

    [Fact]
    public void The_waived_note_keeps_the_reason_and_gives_way_at_the_older_text()
    {
        Assert.Equal("Old note | Waived: kept the site", RefundsController.WaivedNote("Old note", "kept the site"));
        var note = RefundsController.WaivedNote(new string('n', 499), "short");
        Assert.Equal(500, note.Length);
        Assert.EndsWith(" | Waived: short", note);
        var huge = RefundsController.WaivedNote("Old note", new string('r', 900));
        Assert.Equal(500, huge.Length);
        Assert.StartsWith("Waived: rrr", huge);
    }

    [Fact]
    public async Task A_waiver_does_not_overwrite_a_refund_marked_refunded_in_the_meantime()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var id = await PendingRefundAsync(db, "Annual clawback.");
        // Another admin marked it Refunded after this page loaded it as pending.
        await db.SubscriptionChanges.Where(c => c.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.RefundStatus, RefundStatus.Refunded)
            .SetProperty(c => c.CreditNoteNumber, "CN-2026-0042"));

        Assert.False(await RefundsController.WaiveIfPendingAsync(db, id, "Annual clawback. | Waived: late click", DateTime.UtcNow));

        var row = await db.SubscriptionChanges.AsNoTracking().SingleAsync(c => c.Id == id);
        Assert.Equal((RefundStatus.Refunded, "CN-2026-0042", "Annual clawback."), (row.RefundStatus, row.CreditNoteNumber, row.RefundResolutionNote));
    }

    // ---- A02-13: PayPal Setup -------------------------------------------------------------------------------

    [Fact]
    public async Task PayPal_setup_shows_sandbox_when_IsSandbox_is_left_out_and_has_no_BaseUrl_row()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var config = Config(new() { ["PayPal:ClientId"] = "client-id-example-1234", ["PayPal:ClientSecret"] = "x" });
        // Bound exactly as IPRO.Admin/Program.cs binds it (Configure<PayPalSettings>(GetSection("PayPal"))).
        var settings = new PayPalSettings();
        config.GetSection("PayPal").Bind(settings);

        var controller = Admin(new PayPalSetupController(new UnitOfWork(db), config, new HostEnvironment("Production"), Options.Create(settings)));
        var model = Assert.IsType<PayPalSetupViewModel>(Assert.IsType<ViewResult>(await controller.Index()).Model);

        Assert.True(model.IsSandbox);
        Assert.Equal("https://api-m.sandbox.paypal.com", model.BaseUrl);
        Assert.DoesNotContain(model.Settings, s => s.Name == "PayPal__BaseUrl");
        Assert.Equal("true", model.Settings.Single(s => s.Name == "PayPal__IsSandbox").Value);
        Assert.Contains("builder.Services.Configure<PayPalSettings>(builder.Configuration.GetSection(\"PayPal\"));", Read(@"src\IPRO.Admin\Program.cs"));
    }

    [Fact]
    public async Task PayPal_setup_shows_live_when_IsSandbox_is_false()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var config = Config(new() { ["PayPal:IsSandbox"] = "false" });
        var settings = new PayPalSettings();
        config.GetSection("PayPal").Bind(settings);

        var controller = Admin(new PayPalSetupController(new UnitOfWork(db), config, new HostEnvironment("Production"), Options.Create(settings)));
        var model = Assert.IsType<PayPalSetupViewModel>(Assert.IsType<ViewResult>(await controller.Index()).Model);

        Assert.False(model.IsSandbox);
        Assert.Equal("https://api-m.paypal.com", model.BaseUrl);
    }

    // ---- A02-14: Email Setup --------------------------------------------------------------------------------

    [Fact]
    public async Task Email_setup_on_Azure_shows_the_endpoint_host_and_never_mentions_SendGrid()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var config = Config(new()
        {
            ["Email:Provider"] = "Azure",
            ["Email:AzureCommunicationConnectionString"] = "endpoint=https://acs-b20.canada.communication.azure.com/;accesskey=NOT-A-REAL-KEY-b20",
            ["Email:FromEmail"] = "donotreply@example.com",
            ["Email:FromName"] = "iPro",
            ["Email:ReplyToEmail"] = "support@example.com",
        });

        var controller = Admin(new EmailSetupController(new UnitOfWork(db), config, new HostEnvironment("Production")));
        var model = Assert.IsType<EmailSetupViewModel>(Assert.IsType<ViewResult>(await controller.Index()).Model);

        Assert.Equal("Configured (endpoint acs-b20.canada.communication.azure.com)", model.AzureConnectionStringPreview);
        Assert.True(model.HasSendingCredential);
        // The Provider row explains its own choices (Azure, or anything else for SendGrid); every other row is Azure's.
        foreach (var row in model.Settings.Where(s => s.Name != "Email__Provider"))
        {
            Assert.DoesNotContain("SendGrid", row.Value);
            Assert.DoesNotContain("SendGrid", row.HelpText);
            Assert.DoesNotContain("NOT-A-REAL-KEY", row.Value);
        }
    }

    [Fact]
    public void An_Azure_connection_string_is_judged_on_its_own_terms()
    {
        Assert.Equal("Missing", EmailSetupController.MaskAzureConnectionString(""));
        Assert.Equal("Configured but has no endpoint= part", EmailSetupController.MaskAzureConnectionString("accesskey=abc"));
        Assert.Equal("Configured (endpoint acs.example.com)", EmailSetupController.MaskAzureConnectionString("Endpoint=https://acs.example.com/; AccessKey=abc"));
        Assert.DoesNotContain("abc", EmailSetupController.MaskAzureConnectionString("endpoint=https://acs.example.com/;accesskey=abc"));
    }

    // ---- A02-15: promotion code ranges ----------------------------------------------------------------------

    [Theory]
    [InlineData("cycles")]
    [InlineData("percent")]
    [InlineData("setupPercent")]
    [InlineData("zeroCap")]
    [InlineData("negativeCap")]
    public async Task A_promotion_code_outside_its_ranges_is_refused_and_not_saved(string mistake)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var packageId = await PackageAsync(db, monthly: 60m, annual: 600m, setupFee: 0m);
        var code = new PromotionCode
        {
            Code = "B20RANGE", IsActive = true, RestrictedBillingRuleId = packageId,
            RecurringDiscountType = PromoDiscountType.PercentOff, RecurringDiscountValue = 50m, RecurringDurationCycles = 3,
        };
        string field;
        switch (mistake)
        {
            case "cycles": code.RecurringDurationCycles = 0; field = nameof(PromotionCode.RecurringDurationCycles); break;
            case "percent": code.RecurringDiscountValue = 150m; field = nameof(PromotionCode.RecurringDiscountValue); break;
            case "setupPercent":
                code.SetupFeeDiscountType = PromoDiscountType.PercentOff; code.SetupFeeDiscountValue = 101m;
                field = nameof(PromotionCode.SetupFeeDiscountValue); break;
            case "zeroCap": code.MaxRedemptions = 0; field = nameof(PromotionCode.MaxRedemptions); break;
            default: code.MaxRedemptions = -3; field = nameof(PromotionCode.MaxRedemptions); break;
        }

        var controller = Admin(new PromotionCodesController(new UnitOfWork(db), new NoAudit(), db));
        Assert.IsType<ViewResult>(await controller.Edit(code, ""));
        Assert.NotEmpty(controller.ModelState[field]!.Errors);
        Assert.False(await db.PromotionCodes.AsNoTracking().AnyAsync(p => p.Code == "B20RANGE"));
    }

    [Fact]
    public async Task A_promotion_code_inside_its_ranges_still_saves()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var packageId = await PackageAsync(db, monthly: 60m, annual: 600m, setupFee: 0m);
        var code = new PromotionCode
        {
            Code = "B20FINE", IsActive = true, RestrictedBillingRuleId = packageId, MaxRedemptions = 1,
            RecurringDiscountType = PromoDiscountType.PercentOff, RecurringDiscountValue = 100m, RecurringDurationCycles = 1,
            SetupFeeDiscountType = PromoDiscountType.PercentOff, SetupFeeDiscountValue = 100m,
        };
        Assert.IsType<RedirectToActionResult>(await Admin(new PromotionCodesController(new UnitOfWork(db), new NoAudit(), db)).Edit(code, ""));
        Assert.True(await db.PromotionCodes.AsNoTracking().AnyAsync(p => p.Code == "B20FINE"));
    }

    [Fact]
    public async Task A_permanent_discount_on_a_package_with_no_annual_price_is_not_refused_for_that_missing_price()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var packageId = await PackageAsync(db, monthly: 60m, annual: 0m, setupFee: 200m);
        var code = new PromotionCode
        {
            Code = "B20HALF", IsActive = true, RestrictedBillingRuleId = packageId,
            RecurringDiscountType = PromoDiscountType.PercentOff, RecurringDiscountValue = 50m, RecurringDurationCycles = null,
        };
        Assert.IsType<RedirectToActionResult>(await Admin(new PromotionCodesController(new UnitOfWork(db), new NoAudit(), db)).Edit(code, ""));
        Assert.True(await db.PromotionCodes.AsNoTracking().AnyAsync(p => p.Code == "B20HALF"));
    }

    [Fact]
    public async Task A_permanent_discount_to_zero_with_a_setup_fee_due_is_still_refused()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var packageId = await PackageAsync(db, monthly: 60m, annual: 0m, setupFee: 200m);
        var code = new PromotionCode
        {
            Code = "B20FREE", IsActive = true, RestrictedBillingRuleId = packageId,
            RecurringDiscountType = PromoDiscountType.PercentOff, RecurringDiscountValue = 100m, RecurringDurationCycles = null,
        };
        var controller = Admin(new PromotionCodesController(new UnitOfWork(db), new NoAudit(), db));
        Assert.IsType<ViewResult>(await controller.Edit(code, ""));
        Assert.NotEmpty(controller.ModelState[nameof(PromotionCode.RecurringDurationCycles)]!.Errors);
    }

    [Fact]
    public void The_promotion_code_form_shows_the_errors_of_the_fields_it_checks()
    {
        var form = Read(@"src\IPRO.Admin\Views\PromotionCodes\Edit.cshtml");
        foreach (var field in new[] { "MaxRedemptions", "RecurringDiscountValue", "RecurringDurationCycles", "SetupFeeDiscountValue" })
            Assert.Contains($"<span asp-validation-for=\"{field}\" class=\"text-danger small\"></span>", form);
    }

    // ---- A02-17: what A01-28 left on the package form -------------------------------------------------------

    [Theory]
    [InlineData(0, "7,3,1", nameof(PackageEditViewModel.TrialDurationDays))]
    [InlineData(14, "7, three, 1", nameof(PackageEditViewModel.TrialReminderDayOffsets))]
    [InlineData(14, "7,0", nameof(PackageEditViewModel.TrialReminderDayOffsets))]
    [InlineData(14, "-3", nameof(PackageEditViewModel.TrialReminderDayOffsets))]
    [InlineData(14, "4000", nameof(PackageEditViewModel.TrialReminderDayOffsets))]
    public void A_trial_package_with_a_0_day_trial_or_unreadable_reminder_days_is_refused(int days, string offsets, string field)
    {
        var model = new PackageEditViewModel { PackageName = "B20 Trial", IsTrialPackage = true, TrialDurationDays = days, TrialReminderDayOffsets = offsets };
        Assert.Contains(PackagesController.TrialFieldProblems(model), p => p.Field == field);
    }

    [Fact]
    public void Good_trial_fields_and_any_non_trial_package_pass()
    {
        Assert.Empty(PackagesController.TrialFieldProblems(new PackageEditViewModel { IsTrialPackage = true, TrialDurationDays = 30, TrialReminderDayOffsets = " 14, 7,3,1," }));
        Assert.Empty(PackagesController.TrialFieldProblems(new PackageEditViewModel { IsTrialPackage = true, TrialDurationDays = null, TrialReminderDayOffsets = null }));
        Assert.Empty(PackagesController.TrialFieldProblems(new PackageEditViewModel { IsTrialPackage = false, TrialDurationDays = 0, TrialReminderDayOffsets = "x" }));
    }

    [Fact]
    public void Both_package_forms_check_the_trial_fields_before_saving()
    {
        var source = Read(@"src\IPRO.Admin\Controllers\PackagesController.cs");
        Assert.Contains("public async Task<IActionResult> Create(PackageEditViewModel model)\n    {\n        AddTrialFieldErrors(model);\n        if (!ModelState.IsValid)", source);
        Assert.Contains("public async Task<IActionResult> Edit(PackageEditViewModel model)\n    {\n        AddTrialFieldErrors(model);\n        if (!ModelState.IsValid)", source);
    }

    // ---- A02-21 and A02-23: support tickets -----------------------------------------------------------------

    [Fact]
    public async Task A_reply_whose_email_fails_says_so_and_is_still_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var ticketId = await TicketAsync(db, SupportTicketStatus.Open);
        var email = new RecordingEmail { Fail = true };

        var controller = Admin(Tickets(db, email));
        Assert.IsType<RedirectToActionResult>(await controller.Reply(ticketId, "Please try again now."));

        Assert.Single(email.Attempts);
        Assert.Null(controller.TempData["Success"]);
        Assert.Contains("did NOT go out", (string)controller.TempData["Warning"]!);
        Assert.True(await db.SupportTicketMessages.AsNoTracking().AnyAsync(m => m.SupportTicketId == ticketId && m.IsFromAdmin && m.Body == "Please try again now."));
    }

    [Fact]
    public async Task A_reply_whose_email_goes_out_says_reply_sent()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var ticketId = await TicketAsync(db, SupportTicketStatus.Open);

        var controller = Admin(Tickets(db, new RecordingEmail()));
        await controller.Reply(ticketId, "Done on our side.");

        Assert.Equal("Reply sent.", controller.TempData["Success"]);
        Assert.Null(controller.TempData["Warning"]);
    }

    [Theory]
    [InlineData("7")]
    [InlineData("-1")]
    public async Task A_ticket_status_that_is_not_one_of_the_four_is_refused(string posted)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var ticketId = await TicketAsync(db, SupportTicketStatus.Open);

        Assert.IsType<BadRequestResult>(await Admin(Tickets(db, new RecordingEmail())).SetStatus(ticketId, posted));
        Assert.Equal(SupportTicketStatus.Open, (await db.SupportTickets.AsNoTracking().SingleAsync(t => t.Id == ticketId)).Status);
    }

    [Fact]
    public async Task A_real_ticket_status_is_still_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var ticketId = await TicketAsync(db, SupportTicketStatus.Open);

        Assert.IsType<RedirectToActionResult>(await Admin(Tickets(db, new RecordingEmail())).SetStatus(ticketId, "Resolved"));
        Assert.Equal(SupportTicketStatus.Resolved, (await db.SupportTickets.AsNoTracking().SingleAsync(t => t.Id == ticketId)).Status);
    }

    // ---- A02-27: ticket page links --------------------------------------------------------------------------

    [Fact]
    public void The_ticket_page_links_escape_the_search_and_show_only_nearby_pages()
    {
        var view = Read(@"src\IPRO.Admin\Views\SupportTickets\Index.cshtml");
        Assert.Contains("var pagerQuery = \"/SupportTickets?status=\" + Uri.EscapeDataString(status ?? string.Empty) + \"&search=\" + Uri.EscapeDataString(search ?? string.Empty) + \"&page=\";", view);
        Assert.Contains("var pagerFirst = Math.Max(1, (int)ViewBag.Page - 2);", view);
        Assert.Contains("var pagerLast = Math.Min((int)ViewBag.TotalPages, (int)ViewBag.Page + 2);", view);
        Assert.Contains("@for (var p = pagerFirst; p <= pagerLast; p++)", view);
        Assert.DoesNotContain("&search=@search", view);
        Assert.DoesNotContain("for (var p = 1; p <= (int)ViewBag.TotalPages; p++)", view);
    }

    // ---- harness --------------------------------------------------------------------------------------------

    private static async Task<int> PendingRefundAsync(IPRODbContext db, string note)
    {
        var (adviserId, packageId) = await AdviserAsync(db);
        var refund = new SubscriptionChange
        {
            AgentUserId = adviserId, CurrentBillingRuleId = packageId, RequestedBillingRuleId = packageId,
            ChangeType = SubscriptionChangeType.Cancel, Status = SubscriptionChangeStatus.Applied, Period = BillingPeriod.Annually,
            EffectiveDate = DateTime.UtcNow, AppliedAt = DateTime.UtcNow, Currency = "CAD",
            RefundNetAmount = 100m, RefundTaxAmount = 13m, RefundGrossAmount = 113m, RefundStatus = RefundStatus.Pending,
            RefundPayPalTransactionId = "SALE-B20", RefundWindowEndsAt = DateTime.UtcNow.AddDays(30), RefundResolutionNote = note,
        };
        db.Add(refund);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return refund.Id;
    }

    private static async Task<int> PackageAsync(IPRODbContext db, decimal monthly, decimal annual, decimal setupFee)
    {
        var rule = new BillingRule { PackageName = $"B20-{Guid.NewGuid():N}"[..20], MonthlyPrice = monthly, AnnualPrice = annual, SetupFee = setupFee, IsActive = true };
        db.Add(rule);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return rule.Id;
    }

    private static async Task<(int AdviserId, int PackageId)> AdviserAsync(IPRODbContext db)
    {
        var packageId = await PackageAsync(db, 60m, 600m, 0m);
        var adviser = new AgentUser
        {
            UserName = $"b20-{Guid.NewGuid():N}"[..20], DomainName = $"b20-{Guid.NewGuid():N}"[..24], Email = $"{Guid.NewGuid():N}@example.com",
            FirstName = "Robin", LastName = "Example", CompanyName = "Example Planning", PackageId = packageId,
        };
        db.Add(adviser);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (adviser.Id, packageId);
    }

    private static async Task<int> TicketAsync(IPRODbContext db, SupportTicketStatus status)
    {
        var (adviserId, _) = await AdviserAsync(db);
        var at = DateTime.UtcNow.AddHours(-1);
        var ticket = new SupportTicket { AgentUserId = adviserId, Subject = "Cannot upload a file", Status = status, CreatedAt = at, UpdatedAt = at, LastMessageAt = at };
        ticket.Messages.Add(new SupportTicketMessage { IsFromAdmin = false, AuthorName = "Robin Example", Body = "Help please", CreatedAt = at });
        db.SupportTickets.Add(ticket);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return ticket.Id;
    }

    private static SupportTicketsController Tickets(IPRODbContext db, IEmailService email) =>
        new(db, email, NullLogger<SupportTicketsController>.Instance, new NoAudit(), Config(new() { ["App:BaseUrl"] = "https://app.example.com" }));

    private static IConfiguration EmptyConfig() => Config(new());

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static T Admin<T>(T controller) where T : Controller
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "owner-b20"),
                new Claim("FullName", "Support Tester"), new Claim("Role", AdminRoles.SuperAdmin),
            }, "test")),
        };
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative)).Replace("\r\n", "\n");
    }

    private sealed class RecordingEmail : IEmailService
    {
        public bool Fail { get; init; }
        public List<string> Attempts { get; } = new();

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            Attempts.Add(toEmail);
            return Task.FromResult(Fail ? EmailSendResult.Failed("the provider refused the address") : EmailSendResult.Sent("msg-b20"));
        }

        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }

    private sealed class NoAudit : IPRO.Business.Interfaces.IAdminAuditLogService
    {
        public Task LogAsync(int adminUserId, string adminUsername, string action, string details) => Task.CompletedTask;
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class HostEnvironment(string name) : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "IPRO.Admin";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = name;
    }
}
