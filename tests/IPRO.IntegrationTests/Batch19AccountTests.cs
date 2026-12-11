using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Billing;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Models;
using IPRO.Web.ViewComponents;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewComponents;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 19, group C: profile and sign-up forms, the billing banner, invoices.
//   W01-15  the Profile page sent back with a message showed the sign-up package, no photo, and "upgrade" for Google
//   W01-16  over-long profile / sign-up / team values were a failed save (500); any text with an @ was a team email
//   W10-17  the same limits on the registration and profile models (one fix with W01-16)
//   W10-20  team members saw the owner's billing failure banner
//   W10-23  an invoice quantity of 0 or below was saved as 1 without a word
//   W10-24  a new recurring schedule offered its first run from the UTC date, not the adviser's
public class Batch19AccountTests
{
    // ---------------------------------------------------------------- W01-15

    [Fact]
    public async Task A_profile_sent_back_with_a_message_shows_the_active_package_the_photo_and_the_google_card()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var signedUp = new BillingRule { PackageName = ("B19S-" + Guid.NewGuid().ToString("N"))[..20], MonthlyPrice = 40m };
        var current = new BillingRule { PackageName = ("B19P-" + Guid.NewGuid().ToString("N"))[..20], MonthlyPrice = 90m };
        db.AddRange(signedUp, current);
        await db.SaveChangesAsync();
        var agent = NewAgent("w0115");
        agent.PackageId = signedUp.Id;
        agent.PhotoUrl = "https://blob.example.test/photos/w0115.jpg";
        agent.PromotionCode = "SIGNUP-EXAMPLE";
        db.AgentUsers.Add(agent);
        await db.SaveChangesAsync();
        db.Add(new IPRO.Entities.Billing
        {
            AgentUserId = agent.Id, BillingRuleId = current.Id, Status = BillingStatus.Active, Amount = 90m,
            PayPalSubscriptionId = "I-B19" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(), StartDate = DateTime.UtcNow.AddMonths(-2)
        });
        db.Add(new GoogleCalendarConnection
        {
            AgentUserId = agent.Id, GoogleAccountEmail = "w0115@example.test", EncryptedAccessToken = "a", EncryptedRefreshToken = "r",
            AccessTokenExpiresAt = DateTime.UtcNow.AddHours(1), IsActive = true
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = Account(db, agent.Id);
        var form = new AgentProfileViewModel
        {
            FirstName = "Pat", LastName = "Lee", Email = agent.Email, CompanyName = "Lee Advisory", City = "", Province = "ON",
            PostalCode = "M5V 1A1", Country = "Canada", Phone = "416-555-0100", BusinessType = "Accountants",
            PromotionCode = "TYPED-OVER-IT"
        };

        var view = Assert.IsType<ViewResult>(await controller.Profile(form));
        Assert.False(view.ViewData.ModelState.IsValid);
        var model = Assert.IsType<AgentProfileViewModel>(view.Model);
        Assert.Equal(current.PackageName, model.PackageName);
        Assert.Equal("https://blob.example.test/photos/w0115.jpg", model.PhotoUrl);
        Assert.Equal("SIGNUP-EXAMPLE", model.PromotionCode);
        var access = Assert.IsType<PackageFeatureAccess>((object?)view.ViewData["GoogleCalendarAccess"]);
        Assert.True(access.IsIncluded);
        Assert.NotNull(view.ViewData["GoogleCalendarConnection"]);
        Assert.NotNull(view.ViewData["ReferralSummary"]);
        Assert.NotNull(view.ViewData["TimeZones"]);
    }

    // ---------------------------------------------------------------- W01-16 / W10-17

    [Theory]
    [InlineData(nameof(AgentProfileViewModel.FirstName), 80)]
    [InlineData(nameof(AgentProfileViewModel.LastName), 80)]
    [InlineData(nameof(AgentProfileViewModel.Designation), 80)]
    [InlineData(nameof(AgentProfileViewModel.Email), 200)]
    [InlineData(nameof(AgentProfileViewModel.CompanyName), 150)]
    [InlineData(nameof(AgentProfileViewModel.CompanyAddress), 200)]
    [InlineData(nameof(AgentProfileViewModel.TaxRegistrationNumber), 60)]
    [InlineData(nameof(AgentProfileViewModel.City), 80)]
    [InlineData(nameof(AgentProfileViewModel.Province), 80)]
    [InlineData(nameof(AgentProfileViewModel.PostalCode), 20)]
    [InlineData(nameof(AgentProfileViewModel.Country), 80)]
    [InlineData(nameof(AgentProfileViewModel.TimeZone), 120)]
    [InlineData(nameof(AgentProfileViewModel.Phone), 40)]
    [InlineData(nameof(AgentProfileViewModel.BusinessFax), 40)]
    [InlineData(nameof(AgentProfileViewModel.CellPhone), 40)]
    [InlineData(nameof(AgentProfileViewModel.BusinessType), 80)]
    public void Every_profile_field_the_form_saves_is_limited_to_its_column(string field, int columnSize)
    {
        Assert.Equal(columnSize, ColumnSize(field));
        Assert.Equal(columnSize, Limit(typeof(AgentProfileViewModel), field));
    }

    [Theory]
    [InlineData(nameof(AgentRegistrationViewModel.FirstName), 80)]
    [InlineData(nameof(AgentRegistrationViewModel.LastName), 80)]
    [InlineData(nameof(AgentRegistrationViewModel.Designation), 80)]
    [InlineData(nameof(AgentRegistrationViewModel.Email), 200)]
    [InlineData(nameof(AgentRegistrationViewModel.CompanyName), 150)]
    [InlineData(nameof(AgentRegistrationViewModel.CompanyAddress), 200)]
    [InlineData(nameof(AgentRegistrationViewModel.City), 80)]
    [InlineData(nameof(AgentRegistrationViewModel.Province), 80)]
    [InlineData(nameof(AgentRegistrationViewModel.PostalCode), 20)]
    [InlineData(nameof(AgentRegistrationViewModel.Country), 80)]
    [InlineData(nameof(AgentRegistrationViewModel.TimeZone), 120)]
    [InlineData(nameof(AgentRegistrationViewModel.Phone), 40)]
    [InlineData(nameof(AgentRegistrationViewModel.BusinessFax), 40)]
    [InlineData(nameof(AgentRegistrationViewModel.CellPhone), 40)]
    [InlineData(nameof(AgentRegistrationViewModel.BusinessType), 80)]
    [InlineData(nameof(AgentRegistrationViewModel.PromotionCode), 80)]
    public void Every_sign_up_field_is_limited_to_its_column(string field, int columnSize)
    {
        Assert.Equal(columnSize, ColumnSize(field));
        Assert.Equal(columnSize, Limit(typeof(AgentRegistrationViewModel), field));
    }

    [Fact]
    public void An_over_long_city_on_the_profile_is_a_message_on_the_form()
    {
        var form = new AgentProfileViewModel
        {
            FirstName = "Pat", LastName = "Lee", Email = "pat@example.com", CompanyName = "Lee Advisory", City = new string('c', 81),
            Province = "ON", PostalCode = "M5V 1A1", Country = "Canada", Phone = "416-555-0100", BusinessType = "Accountants"
        };
        var errors = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(form, new ValidationContext(form), errors, validateAllProperties: true));
        Assert.Contains(errors, e => e.ErrorMessage == "City can be at most 80 characters.");

        form.City = new string('c', 80);
        errors.Clear();
        Assert.True(Validator.TryValidateObject(form, new ValidationContext(form), errors, validateAllProperties: true));
    }

    [Fact]
    public void Both_forms_show_every_message_the_server_gives()
    {
        // ValidationSummary() with no arguments lists the field messages as well as the form's own.
        Assert.Contains("@Html.ValidationSummary()", Lock583.Read(@"src\IPRO.Web\Views\Account\Profile.cshtml"));
        Assert.Contains("@Html.ValidationSummary()", Lock583.Read(@"src\IPRO.Web\Views\Account\Register.cshtml"));
    }

    [Fact]
    public async Task A_team_member_with_an_over_long_name_or_a_malformed_email_is_refused_with_a_message()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var rule = new BillingRule { PackageName = ("B19T-" + Guid.NewGuid().ToString("N"))[..20], MonthlyPrice = 90m };
        db.Add(rule);
        await db.SaveChangesAsync();
        db.Add(new PackageFeature { BillingRuleId = rule.Id, FeatureCode = PackageFeatureCodes.TeamMembers, FeatureName = "Team members", IsIncluded = true, LimitValue = 5 });
        var agent = NewAgent("w0116");
        agent.PackageId = rule.Id;
        db.AgentUsers.Add(agent);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var tooLong = Team(db, agent.Id);
        Assert.IsType<RedirectToActionResult>(await tooLong.Add(new string('n', 201), "long-name@example.com"));
        Assert.Equal("The name can be at most 200 characters, and the email must be a valid address of at most 255 characters.", tooLong.TempData["Error"]);

        var malformed = Team(db, agent.Id);
        Assert.IsType<RedirectToActionResult>(await malformed.Add("Alex Helper", "alex@"));
        Assert.Equal("The name can be at most 200 characters, and the email must be a valid address of at most 255 characters.", malformed.TempData["Error"]);

        db.ChangeTracker.Clear();
        Assert.False(await db.TeamMembers.AnyAsync(t => t.AgentUserId == agent.Id));

        // A name of exactly 200 characters still goes in.
        var fits = Team(db, agent.Id);
        Assert.IsType<RedirectToActionResult>(await fits.Add(new string('n', 200), "fits@example.com"));
        Assert.Null(fits.TempData["Error"]);
        db.ChangeTracker.Clear();
        Assert.True(await db.TeamMembers.AnyAsync(t => t.AgentUserId == agent.Id && t.Email == "fits@example.com"));
    }

    // ---------------------------------------------------------------- W10-20

    [Fact]
    public async Task The_billing_failure_banner_is_the_owners_and_never_a_team_members()
    {
        var billing = DispatchProxy.Create<IBillingService, OneIssue>();

        var owner = await InvokeBannerAsync(billing, new Claim(ClaimTypes.NameIdentifier, "41"));
        Assert.IsType<ViewViewComponentResult>(owner);

        var member = await InvokeBannerAsync(billing, new Claim(ClaimTypes.NameIdentifier, "41"), new Claim("TeamMemberId", "7"));
        var content = Assert.IsType<ContentViewComponentResult>(member);
        Assert.Equal(string.Empty, content.Content);
    }

    // ---------------------------------------------------------------- W10-23

    [Fact]
    public async Task A_recurring_schedule_with_a_quantity_of_0_or_below_is_refused_with_a_message()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedInvoicingAsync(db, null);

        var form = new RecurringInvoiceEditViewModel
        {
            ClientId = clientId, Frequency = RecurringInvoiceFrequency.Monthly, NextRunDate = DateTime.UtcNow.Date.AddDays(7), DueInDays = 15,
            LineItems =
            {
                new ClientInvoiceLineItemInputModel { Description = "Bookkeeping", Quantity = 1, UnitPrice = 250m },
                new ClientInvoiceLineItemInputModel { Description = "Credit for last month", Quantity = -1, UnitPrice = 50m },
                new ClientInvoiceLineItemInputModel { Description = "", Quantity = 0, UnitPrice = 0m }   // an empty row is not saved, so not checked
            }
        };
        var view = Assert.IsType<ViewResult>(await Recurring(db, agentId).Create(form));
        Assert.Contains(view.ViewData.ModelState["LineItems[1].Quantity"]!.Errors,
            e => e.ErrorMessage == "Line 2: the quantity must be more than 0. For a credit, put a minus sign on the unit price.");
        Assert.False(view.ViewData.ModelState.ContainsKey("LineItems[2].Quantity"));
        Assert.False(await db.RecurringInvoiceSchedules.AnyAsync(s => s.AgentUserId == agentId));

        // A credit written with a minus price is saved as typed.
        form.LineItems[1].Quantity = 1;
        form.LineItems[1].UnitPrice = -50m;
        Assert.IsType<RedirectToActionResult>(await Recurring(db, agentId).Create(form));
        var saved = await db.RecurringInvoiceSchedules.Include(s => s.LineItems).AsNoTracking().SingleAsync(s => s.AgentUserId == agentId);
        Assert.Contains(saved.LineItems, l => l.Description == "Credit for last month" && l.Quantity == 1 && l.UnitPrice == -50m);
    }

    [Fact]
    public async Task Editing_a_recurring_schedule_to_a_quantity_of_0_is_refused_too()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedInvoicingAsync(db, null);
        var form = new RecurringInvoiceEditViewModel
        {
            ClientId = clientId, Frequency = RecurringInvoiceFrequency.Monthly, NextRunDate = DateTime.UtcNow.Date.AddDays(7), DueInDays = 15,
            LineItems = { new ClientInvoiceLineItemInputModel { Description = "Bookkeeping", Quantity = 2, UnitPrice = 250m } }
        };
        Assert.IsType<RedirectToActionResult>(await Recurring(db, agentId).Create(form));
        var id = (await db.RecurringInvoiceSchedules.AsNoTracking().SingleAsync(s => s.AgentUserId == agentId)).Id;
        db.ChangeTracker.Clear();

        form.LineItems[0].Quantity = 0;
        var view = Assert.IsType<ViewResult>(await Recurring(db, agentId).Edit(id, form));
        Assert.Contains(view.ViewData.ModelState["LineItems[0].Quantity"]!.Errors, e => e.ErrorMessage.StartsWith("Line 1: the quantity must be more than 0."));
        db.ChangeTracker.Clear();
        Assert.Equal(2m, (await db.RecurringInvoiceLineItems.AsNoTracking().SingleAsync(l => l.RecurringInvoiceScheduleId == id)).Quantity);
    }

    // Needs the one-line hand-over to ClientInvoicesController.CheckFitsTheColumns (handover_C.md).
    [Fact]
    public async Task An_invoice_with_a_negative_quantity_is_refused_with_a_message_not_billed_as_1()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedInvoicingAsync(db, null);
        var order = new ClientInvoiceEditViewModel
        {
            ClientId = clientId, IssueDate = new DateTime(2026, 12, 4), DueDate = new DateTime(2026, 12, 19),
            LineItems =
            {
                new ClientInvoiceLineItemInputModel { Description = "Consulting", Quantity = 1, UnitPrice = 120m, IsTaxable = true },
                new ClientInvoiceLineItemInputModel { Description = "Credit", Quantity = -1, UnitPrice = 50m, IsTaxable = true }
            }
        };

        var view = Assert.IsType<ViewResult>(await Invoices(db, agentId).Create(order));
        Assert.Contains(view.ViewData.ModelState["LineItems[1].Quantity"]!.Errors,
            e => e.ErrorMessage == "Line 2: the quantity must be more than 0. For a credit, put a minus sign on the unit price.");
        Assert.False(await db.ClientInvoices.AnyAsync(i => i.AgentUserId == agentId));
    }

    [Fact]
    public void The_quantity_box_asks_for_more_than_0()
    {
        Assert.Contains("<input type=\"number\" step=\"0.01\" min=\"0.01\" name=\"LineItems[@i].Quantity\"",
            Lock583.Read(@"src\IPRO.Web\Views\Shared\_InvoiceLinesEditor.cshtml"));
    }

    // ---------------------------------------------------------------- W10-24

    // At any instant one of these two advisers is on a different calendar day from UTC (UTC-12 before noon UTC,
    // UTC+14 from 10:00 UTC), so a first run worked out from the UTC date is wrong for at least one of them.
    // (Around a month's end both days can land on the same date a month later; then the check cannot tell.)
    [Fact]
    public async Task A_new_recurring_schedule_offers_its_first_run_a_month_from_the_advisers_own_today()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        foreach (var zone in new[] { "Etc/GMT+12", "Pacific/Kiritimati" })
        {
            var (agentId, _) = await SeedInvoicingAsync(db, zone);
            // X06-08: the controller reads the clock itself, so the adviser's today is read just before and just
            // after the call. The answer must be a month from one of them: if the adviser's midnight passes during
            // the call (10:00 or 12:00 UTC for these zones) both are right, where one later read failed the run.
            var before = AgentLocalTime.FromUtc(DateTime.UtcNow, zone).Date;
            var view = Assert.IsType<ViewResult>(await Recurring(db, agentId).Create());
            var after = AgentLocalTime.FromUtc(DateTime.UtcNow, zone).Date;
            Assert.Equal("Edit", view.ViewName);
            var model = Assert.IsType<RecurringInvoiceEditViewModel>(view.Model);
            Assert.True(model.NextRunDate == before.AddMonths(1) || model.NextRunDate == after.AddMonths(1),
                $"{zone}: offered {model.NextRunDate:yyyy-MM-dd}, the adviser's today was {before:yyyy-MM-dd} (before) and {after:yyyy-MM-dd} (after)");
        }
    }

    // ---------------------------------------------------------------- helpers

    private static AgentUser NewAgent(string tag) => new()
    {
        UserName = (tag + "-" + Guid.NewGuid().ToString("N"))[..20], Email = $"{tag}-{Guid.NewGuid():N}@example.com",
        FirstName = "Pat", LastName = "Lee", CompanyName = "Lee Advisory", City = "Toronto", Province = "ON", PostalCode = "M5V 1A1",
        Country = "Canada", Phone = "416-555-0100", BusinessType = "Accountants",
        DomainName = (tag + "-" + Guid.NewGuid().ToString("N"))[..24], IsActive = true
    };

    private static async Task<(int AgentId, int ClientId)> SeedInvoicingAsync(IPRODbContext db, string? zone)
    {
        if (!await db.ProvinceTaxRates.AnyAsync(t => t.ProvinceCode == "ON"))
        {
            db.Add(new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "Ontario", Rate = 0.13m, TaxLabel = "13% HST", IsActive = true });
            await db.SaveChangesAsync();
        }
        var agent = NewAgent("b19i");
        agent.TimeZone = zone ?? "";
        db.AgentUsers.Add(agent);
        await db.SaveChangesAsync();
        var client = new Client { AgentUserId = agent.Id, FirstName = "Ava", LastName = "Chen", Email = $"{Guid.NewGuid():N}@example.com", Province = "ON" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return (agent.Id, client.Id);
    }

    private static int ColumnSize(string field)
    {
        using var db = new IPRODbContext(new DbContextOptionsBuilder<IPRODbContext>()
            .UseMySql("Server=localhost;Database=none", new MySqlServerVersion(new Version(8, 0, 44))).Options);
        return db.Model.FindEntityType(typeof(AgentUser))!.FindProperty(field)!.GetMaxLength()!.Value;
    }

    private static int Limit(Type model, string field) =>
        model.GetProperty(field)!.GetCustomAttribute<StringLengthAttribute>()!.MaximumLength;

    private static T Wire<T>(T controller, int agentId) where T : Controller
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    // The Profile actions use the account, billing, Google and referral tables; nothing else is needed for a form
    // that is sent back (the login email unchanged, so no proof, no session refresh).
    private static AccountController Account(IPRODbContext db, int agentId) =>
        Wire(new AccountController(new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()), null!, new UnitOfWork(db), null!, db,
            new GrantAll(), null!, NullLogger<AccountController>.Instance, new ConfigurationBuilder().Build(), null!,
            new PasswordHasher<TeamMember>(), null!, null!), agentId);

    private static TeamController Team(IPRODbContext db, int agentId) =>
        Wire(new TeamController(new UnitOfWork(db), new PasswordHasher<TeamMember>(), NullLogger<TeamController>.Instance), agentId);

    private static RecurringInvoicesController Recurring(IPRODbContext db, int agentId) =>
        Wire(new RecurringInvoicesController(db, new GrantAll()), agentId);

    private static ClientInvoicesController Invoices(IPRODbContext db, int agentId) =>
        Wire(new ClientInvoicesController(db, new GrantAll(), new ClientInvoiceService(new UnitOfWork(db)), null!,
            new ConfigurationBuilder().Build()), agentId);

    private static async Task<IViewComponentResult> InvokeBannerAsync(IBillingService billing, params Claim[] claims)
    {
        // The view engine is only handed to the result, never asked here; the page is not drawn.
        var component = new BillingIssueViewComponent(billing) { ViewEngine = DispatchProxy.Create<ICompositeViewEngine, NeverCalled>() };
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme))
        };
        component.ViewComponentContext = new ViewComponentContext
        {
            ViewContext = new ViewContext
            {
                HttpContext = http,
                ViewData = new ViewDataDictionary(new EmptyModelMetadataProvider(), new ModelStateDictionary())
            }
        };
        return await component.InvokeAsync();
    }

    // Every feature included. Also used by TwoStepBrowser (TwoStep593Tests.cs) since the sent-back Profile page
    // asks for the Google Calendar access (W01-15).
    public sealed class GrantAll : IPackageEntitlementService
    {
        public Task<PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new PackageFeatureAccess { FeatureCode = featureCode, FeatureName = featureCode, IsIncluded = true });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(true);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.Distinct().ToDictionary(a => a, _ => true));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    // A billing service whose only answer is a failed payment to show.
    public class OneIssue : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IBillingService.GetBillingIssueAsync))
                return Task.FromResult<BillingIssue?>(new BillingIssue { BillingId = 1, PackageName = "Gold", Status = "Failed", AmountDue = 79m, Message = "Your last payment failed." });
            throw new NotSupportedException(targetMethod.Name);
        }
    }

    public class NeverCalled : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException(targetMethod?.Name);
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
