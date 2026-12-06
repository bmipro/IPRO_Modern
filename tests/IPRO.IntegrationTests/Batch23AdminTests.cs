using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Admin.Models;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using EBilling = IPRO.Entities.Billing;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 23, group D: SuperAdmin's own doors and screens.
//   A01-10  an admin sign-in line in the audit log did not say which address it came from
//   A01-13  no SuperAdmin page or POST was protected by default; each depended on its own attribute
//   A01-18  the package chosen on Edit changed nothing for an adviser a PayPal subscription bills
//   A01-29  the Error action and the session were set up and never used
//   A02-20  the Subscriptions report loaded every table whole and listed 50 rows without saying so (coordinator)
//   A02-22  an AI top-up could only be added to, with no cap, no correction and no audit line
//   A03-08  "Preview on an agent's real site" used its own address setting, falling back to production
//   A03-10  saving a starter form deleted its fields, committed, then added them back one at a time
//   TODO 735 (3)  SuperAdmin's Sign out answered 400 after the sign-in had ended
//   TODO 735 (4)  SuperAdmin's package change kept the old 14 days of decision 36
public class Batch23AdminTests
{
    // ---------------------------------------------------------------- A01-10

    [Fact]
    public async Task Admin_sign_in_lines_in_the_audit_log_say_which_address_they_came_from()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await Lock583.SeedAdminAsync(testDb, "boss23");

        // Lock583.Prepare gives every request the address 198.51.100.7.
        Assert.IsType<RedirectToActionResult>(await Lock583.AdminSignInAsync(testDb, "boss23", Lock583.Password));
        Assert.Equal("Invalid credentials.", await Lock583.AdminRefusalAsync(testDb, "boss23", "wrong-one", new RecordingLogger()));

        await using var db = testDb.CreateContext();
        var succeeded = await db.AdminAuditLogEntries.AsNoTracking().SingleAsync(e => e.Action == "LoginSucceeded");
        Assert.Contains("From address 198.51.100.7.", succeeded.Details);
        var failed = await db.AdminAuditLogEntries.AsNoTracking().SingleAsync(e => e.Action == "LoginFailed");
        Assert.Contains("From address 198.51.100.7.", failed.Details);
    }

    // ---------------------------------------------------------------- A01-13

    // The only SuperAdmin actions a signed-out visitor reaches. A new one is a deliberate choice: add it here, with why.
    private static readonly string[] AnonymousActions =
    {
        "AdminController.Login",        // the sign-in page and its form
        "AdminController.Logout",       // Sign out, which an ended sign-in must still reach (TODO 735 item 3)
        "AdminController.LogoutPage",   // GET /Admin/Logout sends the visitor on
        "ErrorController.Status",       // the error pages, a signed-out visitor's 404 included
    };

    [Fact]
    public void Every_superadmin_page_needs_a_sign_in_unless_it_is_one_of_the_named_few()
    {
        var anonymous = AdminActions()
            .Where(a => a.Method.GetCustomAttributes(true).OfType<IAllowAnonymous>().Any()
                        || a.Method.DeclaringType!.GetCustomAttributes(true).OfType<IAllowAnonymous>().Any())
            .Select(a => a.Name)
            .Distinct()
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(AnonymousActions.OrderBy(n => n, StringComparer.Ordinal).ToList(), anonymous);

        // Only the error page skips the antiforgery check (it shows a refused POST's 400 by running that POST again).
        var ignoring = AdminActions()
            .Where(a => a.Method.GetCustomAttributes(true).OfType<IgnoreAntiforgeryTokenAttribute>().Any()
                        || a.Method.DeclaringType!.GetCustomAttributes(true).OfType<IgnoreAntiforgeryTokenAttribute>().Any())
            .Select(a => a.Name)
            .Distinct()
            .ToList();
        Assert.Equal(new[] { "ErrorController.Status" }, ignoring);
    }

    [Fact]
    public void The_superadmin_app_protects_every_page_and_post_by_default_and_keeps_its_open_doors_open()
    {
        var program = Lock583.Read(@"src\IPRO.Admin\Program.cs");
        Assert.Contains("o.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();", program);
        Assert.Contains("o.Filters.Add(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute());", program);

        // The deploy check and Azure read both health paths without a sign-in.
        Assert.Contains("app.MapHealthChecks(\"/health\").AllowAnonymous();", program);
        var version = program.IndexOf("app.MapGet(\"/health/version\"", StringComparison.Ordinal);
        Assert.True(version > 0);
        var versionEnd = program.IndexOf("})", version, StringComparison.Ordinal);
        Assert.StartsWith("}).AllowAnonymous();", program[versionEnd..]);

        // App Service's start-up probe and the Microsoft sign-in are answered before the sign-in rule is asked.
        var frontDoor = program.IndexOf("app.UseMicrosoftFrontDoor();", StringComparison.Ordinal);
        Assert.True(frontDoor > 0 && frontDoor < program.IndexOf("app.UseAuthorization();", StringComparison.Ordinal));
        Assert.Equal(IPRO.Admin.Infrastructure.MicrosoftFrontDoor.Answer.NotHere,
            IPRO.Admin.Infrastructure.MicrosoftFrontDoor.AnswerFor(true, "/robots933456.txt", null, null));
        Assert.True(IPRO.Admin.Infrastructure.MicrosoftFrontDoor.IsOpenPath("/health/version"));
    }

    // ---------------------------------------------------------------- TODO 735 item 3

    [Fact]
    public void Superadmin_sign_out_sends_an_already_signed_out_request_to_the_sign_in_page_before_the_token_is_checked()
    {
        var logout = typeof(AdminController).GetMethods().Single(m => m.Name == "Logout");
        var signedOut = Assert.Single(logout.GetCustomAttributes(typeof(IPRO.Admin.Infrastructure.AlreadySignedOutAttribute), false)
            .Cast<IPRO.Admin.Infrastructure.AlreadySignedOutAttribute>());
        var token = Assert.Single(logout.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), false).Cast<ValidateAntiForgeryTokenAttribute>());
        Assert.True(signedOut.Order < token.Order);
        Assert.Equal("Login", signedOut.Action);
        // And the sign-in rule (A01-13) lets it reach the filter.
        Assert.NotEmpty(logout.GetCustomAttributes(typeof(AllowAnonymousAttribute), false));

        // Signed out: straight to the sign-in page.
        var anonymous = FilterContext(new ClaimsPrincipal(new ClaimsIdentity()));
        signedOut.OnAuthorization(anonymous);
        Assert.Equal("Login", Assert.IsType<RedirectToActionResult>(anonymous.Result).ActionName);

        // Signed in: on to the token check and the action, as before.
        var signedIn = FilterContext(Lock583.User(new Claim(ClaimTypes.NameIdentifier, "7")));
        signedOut.OnAuthorization(signedIn);
        Assert.Null(signedIn.Result);
    }

    // ---------------------------------------------------------------- A01-29

    [Fact]
    public void The_unreachable_error_action_and_the_unused_session_are_gone()
    {
        Assert.DoesNotContain(typeof(AdminController).GetMethods(), m => m.Name == "Error");
        var program = Lock583.Read(@"src\IPRO.Admin\Program.cs");
        Assert.DoesNotContain("AddSession(", program);
        Assert.DoesNotContain("UseSession(", program);
        // Every error still ends at the branded page.
        Assert.Contains("app.UseExceptionHandler(\"/error/500\")", program);
    }

    // ---------------------------------------------------------------- A01-18

    [Fact]
    public async Task The_package_of_an_adviser_paypal_bills_is_shown_and_not_changed_on_edit()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var (id, gold, platinum) = await SeedAdviserAsync(testDb);
        await AddBillingAsync(testDb, id, gold, BillingStatus.Active, paidThrough: null);

        await using (var db = testDb.CreateContext())
        {
            var view = Assert.IsType<ViewResult>(await Agents(db, new Audit()).Edit(id));
            Assert.Equal(await PackageNameAsync(testDb, gold), view.ViewData["BilledPackage"]);
        }

        // The disabled select posts nothing: the form still saves, and the package stays.
        var (saved, _) = await EditAsync(testDb, id, m => { m.PackageId = 0; m.LastName = "Renamed"; });
        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(saved).ActionName);
        var stored = await StoredAsync(testDb, id);
        Assert.Equal(("Renamed", gold), (stored.LastName, stored.PackageId));

        // A posted change is refused, and the page says why.
        var (refused, controller) = await EditAsync(testDb, id, m => m.PackageId = platinum);
        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(refused).ActionName);
        Assert.Equal(gold, (await StoredAsync(testDb, id)).PackageId);
        Assert.Contains("not the package", Assert.IsType<string>(controller.TempData["Warning"]));
    }

    [Fact]
    public async Task A_cancelled_subscription_still_paid_through_holds_the_package_and_an_unbilled_adviser_can_be_moved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var (paidThroughId, gold, platinum) = await SeedAdviserAsync(testDb);
        await AddBillingAsync(testDb, paidThroughId, gold, BillingStatus.Cancelled, paidThrough: DateTime.UtcNow.AddDays(10));
        await EditAsync(testDb, paidThroughId, m => m.PackageId = platinum);
        Assert.Equal(gold, (await StoredAsync(testDb, paidThroughId)).PackageId);

        // Nothing bills this one (its subscription ended yesterday): the package is the form's, as before.
        var (freeId, _, otherPlatinum) = await SeedAdviserAsync(testDb);
        await AddBillingAsync(testDb, freeId, otherPlatinum, BillingStatus.Cancelled, paidThrough: DateTime.UtcNow.AddDays(-1));
        await using (var db = testDb.CreateContext())
            Assert.Null(Assert.IsType<ViewResult>(await Agents(db, new Audit()).Edit(freeId)).ViewData["BilledPackage"]);
        await EditAsync(testDb, freeId, m => m.PackageId = otherPlatinum);
        Assert.Equal(otherPlatinum, (await StoredAsync(testDb, freeId)).PackageId);
    }

    // ---------------------------------------------------------------- TODO 735 item 4

    [Fact]
    public async Task A_package_change_on_edit_clears_the_team_seats_date_and_another_edit_keeps_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var (id, _, platinum) = await SeedAdviserAsync(testDb);
        var since = DateTime.UtcNow.AddDays(-3);
        await SetOverSinceAsync(testDb, id, since);

        // Another field only: the 14 days run on.
        await EditAsync(testDb, id, m => m.LastName = "Renamed");
        Assert.NotNull((await StoredAsync(testDb, id)).TeamOverLimitSince);

        // A new package: the seats are counted afresh, and a later shortfall starts its own 14 days.
        var (result, _) = await EditAsync(testDb, id, m => m.PackageId = platinum);
        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(result).ActionName);
        var stored = await StoredAsync(testDb, id);
        Assert.Equal(platinum, stored.PackageId);
        Assert.Null(stored.TeamOverLimitSince);
    }

    // ---------------------------------------------------------------- A02-22

    [Fact]
    public async Task An_ai_top_up_is_capped_logged_and_the_total_can_be_corrected()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var audit = new Audit();
        var before = await TotalFundedAsync(testDb);

        // 2000 typed for 20.00 is refused and changes nothing.
        var page = AiUsage(db, audit);
        Assert.IsType<RedirectToActionResult>(await page.AddFunds(AiUsageController.MaxTopUpUsd + 1000m));
        Assert.Contains("at most", Assert.IsType<string>(page.TempData["Error"]));
        Assert.Equal(before, await TotalFundedAsync(testDb));
        Assert.Empty(audit.Entries);

        // A real top-up is added and leaves a line.
        Assert.IsType<RedirectToActionResult>(await AiUsage(db, audit).AddFunds(20m));
        Assert.Equal(before + 20m, await TotalFundedAsync(testDb));
        var added = Assert.Single(audit.Entries, e => e.Action == "AiFundsAdded");
        Assert.Contains("20.00", added.Details);

        // The total is set to what was really funded, with a line naming both amounts.
        Assert.IsType<RedirectToActionResult>(await AiUsage(db, audit).SetTotalFunded(55.5m));
        Assert.Equal(55.5m, await TotalFundedAsync(testDb));
        var corrected = Assert.Single(audit.Entries, e => e.Action == "AiFundsCorrected");
        Assert.Contains("55.50", corrected.Details);

        // Not below zero.
        var negative = AiUsage(db, audit);
        Assert.IsType<RedirectToActionResult>(await negative.SetTotalFunded(-1m));
        Assert.NotNull(negative.TempData["Error"]);
        Assert.Equal(55.5m, await TotalFundedAsync(testDb));
    }

    // ---------------------------------------------------------------- A03-08

    [Fact]
    public async Task The_template_preview_goes_to_the_portal_address_this_copy_of_ipro_is_set_to()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:BaseUrl"] = "https://staging-portal.example.test/",
            ["AdminPreview:SharedSecret"] = "b23-test-preview-secret",
        }).Build();
        var controller = Lock583.Prepare(
            new WebsiteTemplatesController(null!, null!, NullLogger<WebsiteTemplatesController>.Instance, configuration, new Audit()),
            SuperAdmin());

        var redirect = Assert.IsType<RedirectResult>(await controller.PreviewOnAgent(3, 4));
        Assert.StartsWith("https://staging-portal.example.test/PublicWebsite/PreviewTemplateForAdmin?token=", redirect.Url);
        Assert.DoesNotContain("ipro-prod-web", redirect.Url);
    }

    // ---------------------------------------------------------------- A03-10

    [Fact]
    public async Task A_starter_form_save_that_fails_part_way_leaves_the_form_as_it_was()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var formId = await SeedStarterFormAsync(testDb);
        await using var db = testDb.CreateContext();
        // The options fail to save, as a database error or a restart part-way would.
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER trg_b23d_options BEFORE INSERT ON WebsiteStarterFormFieldOptions FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'simulated failure while saving options'");
        try
        {
            var controller = Lock583.Prepare(new WebsiteStarterFormsController(db, new Audit()), SuperAdmin());
            await Assert.ThrowsAnyAsync<Exception>(() => controller.Edit(NewFields(formId)));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS trg_b23d_options");
        }

        await using var check = testDb.CreateContext();
        var fields = await check.WebsiteStarterFormFields.AsNoTracking().Where(f => f.WebsiteStarterFormId == formId).OrderBy(f => f.SortOrder).ToListAsync();
        Assert.Equal(new[] { "Your name", "Best time to call" }, fields.Select(f => f.Label).ToArray());
        var fieldIds = fields.Select(f => f.Id).ToList();
        Assert.Equal(2, await check.WebsiteStarterFormFieldOptions.CountAsync(o => fieldIds.Contains(o.WebsiteStarterFormFieldId)));
    }

    [Fact]
    public async Task A_starter_form_save_writes_every_field_with_its_options_in_order()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var formId = await SeedStarterFormAsync(testDb);
        List<int> oldFieldIds;
        await using (var before = testDb.CreateContext())
            oldFieldIds = await before.WebsiteStarterFormFields.Where(f => f.WebsiteStarterFormId == formId).Select(f => f.Id).ToListAsync();
        await using (var db = testDb.CreateContext())
        {
            var controller = Lock583.Prepare(new WebsiteStarterFormsController(db, new Audit()), SuperAdmin());
            Assert.IsType<RedirectToActionResult>(await controller.Edit(NewFields(formId)));
        }

        await using var check = testDb.CreateContext();
        var fields = await check.WebsiteStarterFormFields.AsNoTracking().Where(f => f.WebsiteStarterFormId == formId).OrderBy(f => f.SortOrder).ToListAsync();
        Assert.Equal(new[] { "Full name", "Province" }, fields.Select(f => f.Label).ToArray());
        var province = fields.Single(f => f.Label == "Province").Id;
        Assert.Equal(new[] { "Ontario", "Quebec" },
            (await check.WebsiteStarterFormFieldOptions.AsNoTracking().Where(o => o.WebsiteStarterFormFieldId == province).OrderBy(o => o.SortOrder).ToListAsync())
                .Select(o => o.Text).ToArray());
        // The old fields went, and their options with them.
        Assert.Equal(2, oldFieldIds.Count);
        Assert.False(await check.WebsiteStarterFormFields.AnyAsync(f => oldFieldIds.Contains(f.Id)));
        Assert.False(await check.WebsiteStarterFormFieldOptions.AnyAsync(o => oldFieldIds.Contains(o.WebsiteStarterFormFieldId)));
    }

    // ---------------------------------------------------------------- A02-20 (applied by the coordinator)

    [Fact]
    public async Task The_subscriptions_report_counts_every_subscription_and_says_it_lists_the_newest_fifty()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var shownAdviser = await SeedAdviserAsync(testDb);
        var oldAdviser = await SeedAdviserAsync(testDb);
        int oldestId;
        await using (var seed = testDb.CreateContext())
        {
            // The oldest subscription (another adviser): Active, with an unpaid failed-payment invoice.
            var oldest = new EBilling
            {
                AgentUserId = oldAdviser.Id, BillingRuleId = oldAdviser.Gold, Amount = 60m, Status = BillingStatus.Active,
                StartDate = DateTime.UtcNow.AddYears(-2), CreatedAt = DateTime.UtcNow.AddYears(-2),
                PayPalSubscriptionId = "I-B23R-OLDEST"
            };
            seed.Add(oldest);
            for (var i = 0; i < ReportsController.SubscriptionsShown; i++)
            {
                seed.Add(new EBilling
                {
                    AgentUserId = shownAdviser.Id, BillingRuleId = shownAdviser.Gold, Amount = 60m, Status = BillingStatus.Pending,
                    StartDate = DateTime.UtcNow, CreatedAt = DateTime.UtcNow.AddMinutes(-i), PayPalSubscriptionId = $"I-B23R-{i:D3}"
                });
            }
            await seed.SaveChangesAsync();
            oldestId = oldest.Id;
            seed.Add(new Invoice
            {
                BillingId = oldest.Id, AgentUserId = oldAdviser.Id, InvoiceNumber = "B23R-" + Guid.NewGuid().ToString("N")[..10],
                SubTotal = 60m, Total = 60m, PayPalTransactionId = "PAYPAL_FAILED:B23R", IsPaid = false
            });
            await seed.SaveChangesAsync();
        }

        await using var db = testDb.CreateContext();
        var controller = new ReportsController(new UnitOfWork(db));
        Assert.IsType<ViewResult>(await controller.Subscriptions());

        var total = await db.Billings.CountAsync();
        Assert.Equal(total, (int)controller.ViewData["BillingTotal"]!);
        Assert.Equal(await db.Billings.CountAsync(b => b.Status == BillingStatus.Active), (int)controller.ViewData["Active"]!);
        Assert.True((int)controller.ViewData["Active"]! >= 1);
        Assert.Equal(1, (int)controller.ViewData["FailedPayments"]!);

        var shown = Assert.IsAssignableFrom<IEnumerable<EBilling>>(controller.ViewData["Billings"]).ToList();
        Assert.Equal(ReportsController.SubscriptionsShown, shown.Count);
        Assert.DoesNotContain(shown, b => b.Id == oldestId);
        var agents = Assert.IsAssignableFrom<IDictionary<int, AgentUser>>(controller.ViewData["Agents"]);
        Assert.Contains(shownAdviser.Id, agents.Keys);
        Assert.DoesNotContain(oldAdviser.Id, agents.Keys);

        var view = Lock583.Read(@"src\IPRO.Admin\Views\Reports\Subscriptions.cshtml");
        Assert.Contains("subscriptions are listed. The counts above include all of them.", view);
    }

    // ---------------------------------------------------------------- review fix (batch 23), AD F7

    // The fallback policy sends a signed-out request for an address that does not exist to the sign-in page, so the
    // error page's comment no longer says a signed-out visitor's 404 stays a 404.
    [Fact]
    public void The_error_pages_comment_says_what_a_signed_out_visitor_gets()
    {
        var errors = Lock583.Read(@"src\IPRO.Admin\Controllers\ErrorController.cs");
        Assert.DoesNotContain("a signed-out visitor's 404 is", errors);
        Assert.Contains("a signed-out request for an address that does", errors);
    }

    // ---------------------------------------------------------------- helpers

    private static IEnumerable<(string Name, MethodInfo Method)> AdminActions() =>
        from type in typeof(AdminController).Assembly.GetTypes()
        where typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract && type.IsPublic
        from method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        where !method.IsSpecialName && method.GetCustomAttribute<NonActionAttribute>() == null
        select (type.Name + "." + method.Name, method);

    private static AuthorizationFilterContext FilterContext(ClaimsPrincipal user) =>
        new(new ActionContext(new DefaultHttpContext { User = user }, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>());

    private static ClaimsPrincipal SuperAdmin() =>
        Lock583.User(new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", AdminRoles.SuperAdmin));

    // An adviser on a "gold" package, and a "platinum" one to move them to (invented names, unique per test).
    private static async Task<(int Id, int Gold, int Platinum)> SeedAdviserAsync(TestDatabase testDb)
    {
        await using var seed = testDb.CreateContext();
        var gold = new BillingRule { PackageName = ($"B23G-{Guid.NewGuid():N}")[..20], MonthlyPrice = 60m, AnnualPrice = 600m, IsActive = true };
        var platinum = new BillingRule { PackageName = ($"B23P-{Guid.NewGuid():N}")[..20], MonthlyPrice = 90m, AnnualPrice = 900m, IsActive = true };
        seed.AddRange(gold, platinum);
        await seed.SaveChangesAsync();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var adviser = new AgentUser
        {
            UserName = $"b23d-{tag}", Email = $"b23d-{tag}@example.com", FirstName = "Noor", LastName = "Haddad", CompanyName = "Haddad Planning",
            DomainName = $"b23d-{tag}.247advisers.com", City = "Toronto", Province = "Ontario", PostalCode = "M5V 1A1", Country = "Canada",
            Phone = "416-555-0100", BusinessType = "Insurance", PackageId = gold.Id, IsActive = true
        };
        seed.Add(adviser);
        await seed.SaveChangesAsync();
        return (adviser.Id, gold.Id, platinum.Id);
    }

    private static async Task AddBillingAsync(TestDatabase testDb, int agentId, int packageId, BillingStatus status, DateTime? paidThrough)
    {
        await using var db = testDb.CreateContext();
        db.Add(new EBilling
        {
            AgentUserId = agentId, BillingRuleId = packageId, Amount = 60m, Period = BillingPeriod.Monthly, Status = status,
            StartDate = DateTime.UtcNow.AddMonths(-2), PayPalSubscriptionId = "I-B23D-" + Guid.NewGuid().ToString("N")[..8],
            CancelledAt = status == BillingStatus.Active ? null : DateTime.UtcNow.AddDays(-20), PaidThroughAt = paidThrough
        });
        await db.SaveChangesAsync();
    }

    private static async Task<string> PackageNameAsync(TestDatabase testDb, int packageId)
    {
        await using var db = testDb.CreateContext();
        return await db.BillingRules.AsNoTracking().Where(r => r.Id == packageId).Select(r => r.PackageName).SingleAsync();
    }

    private static async Task SetOverSinceAsync(TestDatabase testDb, int agentId, DateTime since)
    {
        await using var db = testDb.CreateContext();
        await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.TeamOverLimitSince, (DateTime?)since));
    }

    private static AgentsController Agents(IPRODbContext db, IAdminAuditLogService audit)
    {
        var uow = new UnitOfWork(db);
        return Lock583.Prepare(new AgentsController(
                new AgentService(uow, new PasswordHasher<AgentUser>()), new WebsiteService(uow), uow, null!,
                new PasswordHasher<AgentUser>(), NullLogger<AgentsController>.Instance, audit, db,
                new ServiceCollection().BuildServiceProvider()),
            SuperAdmin());
    }

    // The form as the page posts it for this adviser, then changed by the test.
    private static async Task<(IActionResult Result, AgentsController Controller)> EditAsync(TestDatabase testDb, int id, Action<AgentEditViewModel> change)
    {
        await using var db = testDb.CreateContext();
        var agent = await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == id);
        var model = new AgentEditViewModel
        {
            Id = id, UserName = agent.UserName, Email = agent.Email, FirstName = agent.FirstName, LastName = agent.LastName,
            CompanyName = agent.CompanyName, City = agent.City, Province = agent.Province, PostalCode = agent.PostalCode, Country = agent.Country,
            Phone = agent.Phone, BusinessType = agent.BusinessType, PackageId = agent.PackageId, DomainName = agent.DomainName,
            IsActive = agent.IsActive, MustChangePassword = agent.MustChangePassword
        };
        change(model);
        var controller = Agents(db, new Audit());
        return (await controller.Edit(id, model), controller);
    }

    private static async Task<AgentUser> StoredAsync(TestDatabase testDb, int id)
    {
        await using var db = testDb.CreateContext();
        return await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == id);
    }

    private static AiUsageController AiUsage(IPRODbContext db, IAdminAuditLogService audit) =>
        Lock583.Prepare(new AiUsageController(db, audit), SuperAdmin());

    private static async Task<decimal> TotalFundedAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();
        return (await db.AiBillingSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1))?.TotalFundedUsd ?? 0m;
    }

    // A starter form with a text field and a dropdown of two answers.
    private static async Task<int> SeedStarterFormAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();
        var form = new WebsiteStarterForm { BusinessType = "All", Title = "B23 Callback " + Guid.NewGuid().ToString("N")[..6], IsActive = true };
        db.WebsiteStarterForms.Add(form);
        await db.SaveChangesAsync();
        var name = new WebsiteStarterFormField { WebsiteStarterFormId = form.Id, FieldType = WebsiteFormFieldTypes.Text, Label = "Your name", SortOrder = 0 };
        var time = new WebsiteStarterFormField { WebsiteStarterFormId = form.Id, FieldType = WebsiteFormFieldTypes.Dropdown, Label = "Best time to call", SortOrder = 1 };
        db.WebsiteStarterFormFields.AddRange(name, time);
        await db.SaveChangesAsync();
        db.WebsiteStarterFormFieldOptions.AddRange(
            new WebsiteStarterFormFieldOption { WebsiteStarterFormFieldId = time.Id, Text = "Morning", SortOrder = 0 },
            new WebsiteStarterFormFieldOption { WebsiteStarterFormFieldId = time.Id, Text = "Evening", SortOrder = 1 });
        await db.SaveChangesAsync();
        return form.Id;
    }

    private static StarterFormBuilderViewModel NewFields(int formId) => new()
    {
        Id = formId, BusinessType = "All", Title = "B23 Callback (edited)", IsActive = true,
        Fields = new List<StarterFormFieldInput>
        {
            new() { FieldType = WebsiteFormFieldTypes.Text, Label = "Full name", IsRequired = true },
            new() { FieldType = WebsiteFormFieldTypes.Dropdown, Label = "Province", Options = new List<string> { "Ontario", "Quebec" } },
        }
    };

    private sealed class Audit : IAdminAuditLogService
    {
        public List<(string Action, string Details)> Entries { get; } = new();

        public Task LogAsync(int adminUserId, string adminUsername, string action, string details)
        {
            Entries.Add((action, details));
            return Task.CompletedTask;
        }
    }
}
