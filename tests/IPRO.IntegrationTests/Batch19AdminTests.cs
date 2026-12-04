using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Admin.Infrastructure;
using IPRO.Admin.Models;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Verdict = IPRO.Admin.Infrastructure.AdminCookieRevalidator.PrincipalVerdict;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 19, group D: the SuperAdmin site.
//   A01-14  a Support admin could never change their own password (Change my password, for every admin)
//   A01-21  an invoice's Email column said "Email failed" after a resend that went through, and read only 25 entries
//   A01-22  the Dashboard's reset button described a last-name password; Reset and Delete were shown to Support
//   A01-23  the Agents list's page links did not escape the search
//   A01-28  the package form took negative prices and limits
public class Batch19AdminTests
{
    private const string NewPassword = "a-brand-new-password-19";

    // ---- A01-14: Change my password ------------------------------------------------------------------------

    [Fact]
    public async Task A_support_admin_changes_their_own_password_and_keeps_this_sign_in()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var staffId = await SeedSupportAdminAsync(testDb, "support-b19");
        var here = await SignInAsync(testDb, "support-b19");
        var elsewhere = await SignInAsync(testDb, "support-b19");

        ClaimsPrincipal? remade;
        await using (var db = testDb.CreateContext())
        {
            var controller = AdminFor(db, here);
            var auth = Record(controller);
            var result = await controller.ChangePassword(Lock583.Password, NewPassword, NewPassword);
            Assert.Equal("ChangePassword", Assert.IsType<RedirectToActionResult>(result).ActionName);
            Assert.Equal("Your password is changed. Every other sign-in of this account has ended; this one stays.", controller.TempData["Success"]);
            remade = auth.SignedIn;
        }

        await using (var db = testDb.CreateContext())
        {
            var account = await db.AdminUsers.AsNoTracking().SingleAsync(a => a.Id == staffId);
            Assert.NotEqual(PasswordVerificationResult.Failed, new PasswordHasher<AdminUser>().VerifyHashedPassword(account, account.PasswordHash, NewPassword));
            Assert.Equal(PasswordVerificationResult.Failed, new PasswordHasher<AdminUser>().VerifyHashedPassword(account, account.PasswordHash, Lock583.Password));
            Assert.Equal(AdminRoles.Support, account.Role);   // only the password was written

            // This sign-in is made again with the new stamp and its first start time; the one elsewhere ends.
            Assert.NotNull(remade);
            Assert.Equal(AdminSignIn.SignedInAtOf(here), AdminSignIn.SignedInAtOf(remade));
            Assert.Equal(Verdict.Ok, AdminCookieRevalidator.EvaluateSignIn(account, remade!.FindFirstValue(AdminSignIn.StampClaimType),
                AdminSignIn.SignedInAtOf(remade), DateTime.UtcNow));
            Assert.Equal(Verdict.Reject, AdminCookieRevalidator.EvaluateSignIn(account, elsewhere.FindFirstValue(AdminSignIn.StampClaimType),
                AdminSignIn.SignedInAtOf(elsewhere), DateTime.UtcNow));

            var entry = await db.AdminAuditLogEntries.AsNoTracking().SingleAsync(e => e.Action == "AdminUserPasswordChanged");
            Assert.Equal(staffId, entry.AdminUserId);
            Assert.Equal("'support-b19' changed their own password.", entry.Details);
        }

        // The new password signs in.
        Assert.IsType<RedirectToActionResult>(await Lock583.AdminSignInAsync(testDb, "support-b19", NewPassword));
    }

    [Fact]
    public async Task A_wrong_current_password_is_refused_and_counts_towards_the_sign_in_lock()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var staffId = await SeedSupportAdminAsync(testDb, "support-lock-b19");
        var here = await SignInAsync(testDb, "support-lock-b19");

        await using (var db = testDb.CreateContext())
        {
            var controller = AdminFor(db, here);
            Assert.IsType<ViewResult>(await controller.ChangePassword("not-the-password", NewPassword, NewPassword));
            Assert.Equal("Your current password is not right.", Assert.Single(controller.ModelState["currentPassword"]!.Errors).ErrorMessage);
        }
        Assert.Equal(1, await Lock583.CountAsync(testDb, "AdminUsers", staffId));

        // Four more wrong ones lock the account; then even the right password is not checked.
        for (var i = 0; i < 4; i++)
        {
            await using var db = testDb.CreateContext();
            Assert.IsType<ViewResult>(await AdminFor(db, here).ChangePassword("still-not-it", NewPassword, NewPassword));
        }
        Assert.NotNull(await Lock583.LockedUntilAsync(testDb, "AdminUsers", staffId));
        await using (var db = testDb.CreateContext())
        {
            var controller = AdminFor(db, here);
            Assert.IsType<ViewResult>(await controller.ChangePassword(Lock583.Password, NewPassword, NewPassword));
            Assert.Equal(AdminController.LockedMessage, Assert.Single(controller.ModelState["currentPassword"]!.Errors).ErrorMessage);
        }

        await using (var db = testDb.CreateContext())
        {
            var account = await db.AdminUsers.AsNoTracking().SingleAsync(a => a.Id == staffId);
            Assert.NotEqual(PasswordVerificationResult.Failed, new PasswordHasher<AdminUser>().VerifyHashedPassword(account, account.PasswordHash, Lock583.Password));
            Assert.False(await db.AdminAuditLogEntries.AnyAsync(e => e.Action == "AdminUserPasswordChanged"));
            Assert.True(await db.AdminAuditLogEntries.AnyAsync(e => e.Action == "SignInLocked" && e.AdminUserId == staffId));
        }
    }

    [Fact]
    public async Task A_short_or_mismatched_new_password_is_refused_and_nothing_changes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var staffId = await SeedSupportAdminAsync(testDb, "support-rule-b19");
        var here = await SignInAsync(testDb, "support-rule-b19");

        await using (var db = testDb.CreateContext())
        {
            var controller = AdminFor(db, here);
            Assert.IsType<ViewResult>(await controller.ChangePassword(Lock583.Password, "short-11ch", "short-11ch"));
            Assert.Equal($"The new password must be at least {AdminUsersController.MinimumPasswordLength} characters.",
                Assert.Single(controller.ModelState["newPassword"]!.Errors).ErrorMessage);
        }
        await using (var db = testDb.CreateContext())
        {
            // Twelve spaces are refused, as Create and Reset Password refuse them.
            var controller = AdminFor(db, here);
            Assert.IsType<ViewResult>(await controller.ChangePassword(Lock583.Password, new string(' ', 12), new string(' ', 12)));
            Assert.Single(controller.ModelState["newPassword"]!.Errors);
        }
        await using (var db = testDb.CreateContext())
        {
            var controller = AdminFor(db, here);
            Assert.IsType<ViewResult>(await controller.ChangePassword(Lock583.Password, NewPassword, NewPassword + "x"));
            Assert.Equal("The two new passwords do not match.", Assert.Single(controller.ModelState["confirmPassword"]!.Errors).ErrorMessage);
        }

        await using (var db = testDb.CreateContext())
        {
            var account = await db.AdminUsers.AsNoTracking().SingleAsync(a => a.Id == staffId);
            Assert.NotEqual(PasswordVerificationResult.Failed, new PasswordHasher<AdminUser>().VerifyHashedPassword(account, account.PasswordHash, Lock583.Password));
        }
    }

    [Fact]
    public void Change_my_password_is_for_every_signed_in_admin_and_posts_with_its_token()
    {
        var actions = typeof(AdminController).GetMethods().Where(m => m.Name == nameof(AdminController.ChangePassword)).ToList();
        Assert.Equal(2, actions.Count);
        foreach (var action in actions)
        {
            var authorize = Assert.Single(action.GetCustomAttributes<AuthorizeAttribute>());
            Assert.Null(authorize.Policy);   // signed in is enough: Support too, not only SuperAdmin
        }
        var post = actions.Single(m => m.GetParameters().Length == 3);
        Assert.NotNull(post.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(post.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());

        // The menu link sits outside the Super Admin blocks, next to Logout.
        var layout = Lock583.Read(@"src\IPRO.Admin\Views\Shared\_Layout.cshtml");
        var link = layout.IndexOf("href=\"/Admin/ChangePassword\"", StringComparison.Ordinal);
        Assert.True(link > 0);
        Assert.True(link > layout.IndexOf("<i class=\"fas fa-cogs\"></i>Job Scheduler", StringComparison.Ordinal));
        Assert.True(link < layout.IndexOf("<form method=\"post\" action=\"/Admin/Logout\"", StringComparison.Ordinal));

        var view = Lock583.Read(@"src\IPRO.Admin\Views\Admin\ChangePassword.cshtml");
        Assert.Contains("<form method=\"post\" action=\"/Admin/ChangePassword\">\n      @Html.AntiForgeryToken()", view);
        foreach (var field in new[] { "currentPassword", "newPassword", "confirmPassword" })
            Assert.Contains($"<label for=\"{field}\"", view);

        Assert.DoesNotContain("they cannot change it themselves", Lock583.Read(@"src\IPRO.Admin\Views\AdminUsers\Create.cshtml"));
    }

    // ---- A01-21: invoice email status ----------------------------------------------------------------------

    [Fact]
    public void The_newest_email_entry_of_an_invoice_decides_its_status()
    {
        var at = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        var failedThenSent = new List<OperateLog>
        {
            new() { Id = 1, Action = "InvoiceEmailFailed", Description = "Invoice:7:Email:pat@example.com:Reason:mailbox full", CreatedAt = at },
            new() { Id = 2, Action = "InvoiceEmail", Description = "Invoice:7", CreatedAt = at.AddMinutes(5) },
            // Another invoice whose number starts with the same digit is not this one's.
            new() { Id = 3, Action = "InvoiceEmailFailed", Description = "Invoice:77:Email:pat@example.com:Reason:mailbox full", CreatedAt = at.AddMinutes(9) },
        };
        Assert.Equal("InvoiceEmail", AgentsController.NewestInvoiceEmail(failedThenSent, 7)!.Action);
        Assert.Equal("InvoiceEmailFailed", AgentsController.NewestInvoiceEmail(failedThenSent, 77)!.Action);

        var sentThenFailed = new List<OperateLog>
        {
            new() { Id = 4, Action = "InvoiceEmail", Description = "Invoice:8", CreatedAt = at },
            new() { Id = 5, Action = "InvoiceEmailFailed", Description = "Invoice:8:Email:pat@example.com:Reason:refused", CreatedAt = at.AddMinutes(5) },
        };
        Assert.Equal("InvoiceEmailFailed", AgentsController.NewestInvoiceEmail(sentThenFailed, 8)!.Action);
        Assert.Null(AgentsController.NewestInvoiceEmail(sentThenFailed, 9));

        // The page asks the helper and no longer looks for a failure first among the newest 25 billing entries.
        var view = Lock583.Read(@"src\IPRO.Admin\Views\Agents\Details.cshtml");
        Assert.Contains("IPRO.Admin.Controllers.AgentsController.NewestInvoiceEmail(invoiceEmailLogs, invoice.Id)", view);
        Assert.DoesNotContain("paidInvoiceEmailLogs", view);
        Assert.Contains("ViewBag.InvoiceEmailLogs = await LoadDetailsPanelAsync(\n            () => InvoiceEmailLogsAsync(_db, id, shownInvoiceIds),",
            Lock583.Read(@"src\IPRO.Admin\Controllers\AgentsController.cs"));
    }

    [Fact]
    public async Task An_invoices_email_entries_are_read_however_many_billing_entries_came_after_them()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b19-adviser", "b19-adviser@example.com");
        var otherId = await Lock583.SeedAgentAsync(testDb, "b19-other", "b19-other@example.com");
        var old = DateTime.UtcNow.AddDays(-60);
        await using (var db = testDb.CreateContext())
        {
            db.OperateLogs.Add(new OperateLog { AgentUserId = agentId, Module = "Billing", Action = "InvoiceEmailFailed", Description = "Invoice:501:Email:b19-adviser@example.com:Reason:busy", CreatedAt = old });
            db.OperateLogs.Add(new OperateLog { AgentUserId = agentId, Module = "Billing", Action = "InvoiceEmail", Description = "Invoice:501", CreatedAt = old.AddMinutes(10) });
            db.OperateLogs.Add(new OperateLog { AgentUserId = agentId, Module = "Billing", Action = "InvoiceEmail", Description = "Invoice:999", CreatedAt = old });   // not shown
            db.OperateLogs.Add(new OperateLog { AgentUserId = otherId, Module = "Billing", Action = "InvoiceEmailFailed", Description = "Invoice:501:Email:b19-other@example.com:Reason:busy", CreatedAt = DateTime.UtcNow });
            for (var i = 0; i < 30; i++)
                db.OperateLogs.Add(new OperateLog { AgentUserId = agentId, Module = "Billing", Action = "BillingSync", Description = $"Sync {i}", CreatedAt = DateTime.UtcNow.AddMinutes(-i) });
            await db.SaveChangesAsync();
        }

        await using (var db = testDb.CreateContext())
        {
            var logs = await AgentsController.InvoiceEmailLogsAsync(db, agentId, new List<int> { 501 });
            Assert.Equal(2, logs.Count);
            Assert.All(logs, l => Assert.Equal(agentId, l.AgentUserId));
            Assert.Equal("InvoiceEmail", AgentsController.NewestInvoiceEmail(logs, 501)!.Action);
            Assert.Empty(await AgentsController.InvoiceEmailLogsAsync(db, agentId, new List<int>()));
        }
    }

    // ---- A01-22: the Dashboard's reset and delete buttons ---------------------------------------------------

    [Fact]
    public void The_dashboard_reset_says_what_the_reset_does_and_both_buttons_are_for_super_admins_only()
    {
        const string wording = "The temporary password is shown here on screen, for you to pass on to the agent; it is not emailed.";
        foreach (var path in new[] { @"src\IPRO.Admin\Views\AdminDashboard\Index.cshtml", @"src\IPRO.Admin\Views\Agents\Index.cshtml" })
        {
            var view = Lock583.Read(path);
            Assert.DoesNotContain("to their last name", view);
            Assert.Contains(wording, view);
            foreach (var action in new[] { "asp-action=\"ResetPassword\"", "asp-action=\"Delete\"" })
            {
                var index = view.IndexOf(action, StringComparison.Ordinal);
                Assert.True(index > 0, $"{path}: the {action} form moved; this pin needs updating");
                var window = view[Math.Max(0, index - 1200)..index];
                Assert.True(window.Contains("AdminRoles.SuperAdmin", StringComparison.Ordinal) || window.Contains("@if (isSuperAdmin)", StringComparison.Ordinal),
                    $"{path}: {action} is not behind the Super Admin check");
            }
        }
        Assert.Contains("var isSuperAdmin = User.HasClaim(\"Role\", IPRO.Entities.AdminRoles.SuperAdmin);", Lock583.Read(@"src\IPRO.Admin\Views\Agents\Index.cshtml"));
    }

    // ---- A01-23: the Agents list's page links -----------------------------------------------------------------

    [Fact]
    public void The_agents_page_links_carry_the_search_escaped()
    {
        var view = Lock583.Read(@"src\IPRO.Admin\Views\Agents\Index.cshtml");
        Assert.Contains("var pagerQuery = \"&search=\" + Uri.EscapeDataString((string?)ViewBag.Search ?? string.Empty) + \"&status=\" + Uri.EscapeDataString((string?)ViewBag.Status ?? string.Empty);", view);
        Assert.Contains("href=\"?page=@(Model.Page-1)@pagerQuery\"", view);
        Assert.Contains("href=\"?page=@(Model.Page+1)@pagerQuery\"", view);
        Assert.DoesNotContain("search=@ViewBag.Search", view);
        // What the escaping does to the two searches the finding names.
        Assert.Equal("anna%2Btest%40example.com", Uri.EscapeDataString("anna+test@example.com"));
        Assert.Equal("A%26B", Uri.EscapeDataString("A&B"));
    }

    // ---- A01-28: package form ranges ------------------------------------------------------------------------

    [Theory]
    [InlineData(nameof(PackageEditViewModel.MonthlyPrice))]
    [InlineData(nameof(PackageEditViewModel.SetupFee))]
    [InlineData(nameof(PackageEditViewModel.QuarterlyPrice))]
    [InlineData(nameof(PackageEditViewModel.AnnualPrice))]
    [InlineData(nameof(PackageEditViewModel.MaxClients))]
    [InlineData(nameof(PackageEditViewModel.MaxNewsletters))]
    [InlineData(nameof(PackageEditViewModel.TrialDurationDays))]
    public void A_negative_price_or_limit_on_the_package_form_is_refused(string field)
    {
        var model = ValidPackage();
        switch (field)
        {
            case nameof(PackageEditViewModel.MonthlyPrice): model.MonthlyPrice = -50m; break;
            case nameof(PackageEditViewModel.SetupFee): model.SetupFee = -50m; break;
            case nameof(PackageEditViewModel.QuarterlyPrice): model.QuarterlyPrice = -1m; break;
            case nameof(PackageEditViewModel.AnnualPrice): model.AnnualPrice = -1m; break;
            case nameof(PackageEditViewModel.MaxClients): model.MaxClients = -2; break;
            case nameof(PackageEditViewModel.MaxNewsletters): model.MaxNewsletters = -2; break;
            case nameof(PackageEditViewModel.TrialDurationDays): model.TrialDurationDays = -1; break;
        }
        var results = Validate(model);
        Assert.Contains(results, r => r.MemberNames.Contains(field));
    }

    [Fact]
    public void A_free_package_with_unlimited_clients_and_newsletters_still_saves()
    {
        var model = ValidPackage();
        model.MonthlyPrice = 0m;
        model.SetupFee = 0m;
        model.QuarterlyPrice = null;
        model.AnnualPrice = null;
        model.MaxClients = -1;          // PackagesController.Unlimited, as the seeded Gold and Platinum have
        model.MaxNewsletters = -1;
        model.TrialDurationDays = null;
        Assert.Empty(Validate(model));
    }

    [Fact]
    public void A_typed_feature_limit_below_minus_1_or_a_negative_storage_size_is_refused()
    {
        PackageFeatureEditViewModel Row(string code, int? limit) => new() { FeatureCode = code, FeatureName = code, IsIncluded = true, LimitValue = limit };
        Assert.Single(Validate(Row(PackageFeatureCodes.Contacts, -50)));
        Assert.Empty(Validate(Row(PackageFeatureCodes.Contacts, -1)));        // -1 = not limited, as the seeded Unlimited rows
        Assert.Empty(Validate(Row(PackageFeatureCodes.Contacts, 500)));
        Assert.Single(Validate(Row(PackageFeatureCodes.FileUploadCapacity, -1)));   // storage has no "not limited"
        Assert.Empty(Validate(Row(PackageFeatureCodes.FileUploadCapacity, null)));  // blank = the default size
        Assert.Empty(Validate(Row(PackageFeatureCodes.FileUploadCapacity, 500)));
    }

    // ---- harness -------------------------------------------------------------------------------------------

    private static PackageEditViewModel ValidPackage() => new()
    {
        PackageName = "B19 Package", MonthlyPrice = 60m, SetupFee = 200m, QuarterlyPrice = 180m, AnnualPrice = 600m,
        MaxClients = 500, MaxNewsletters = 12, TrialDurationDays = 14, IsActive = true
    };

    private static List<ValidationResult> Validate(object model)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(model, new ValidationContext(model), results, validateAllProperties: true);
        return results;
    }

    private static async Task<int> SeedSupportAdminAsync(TestDatabase testDb, string username)
    {
        var id = await Lock583.SeedAdminAsync(testDb, username);
        await using var db = testDb.CreateContext();
        await db.AdminUsers.Where(a => a.Id == id).ExecuteUpdateAsync(u => u.SetProperty(a => a.Role, AdminRoles.Support));
        return id;
    }

    // The real sign-in action against the test database; returns the principal it signed in.
    private static async Task<ClaimsPrincipal> SignInAsync(TestDatabase testDb, string name)
    {
        await using var db = testDb.CreateContext();
        var controller = Lock583.Prepare(new AdminController(new UnitOfWork(db), new PasswordHasher<AdminUser>(),
            new AdminAuditLogService(new UnitOfWork(db)), new RecordingLogger().For<AdminController>()));
        var auth = Record(controller);
        Assert.IsType<RedirectToActionResult>(await controller.Login(name, Lock583.Password));
        Assert.NotNull(auth.SignedIn);
        return auth.SignedIn!;
    }

    private static AdminController AdminFor(IPRODbContext db, ClaimsPrincipal user) =>
        Lock583.Prepare(new AdminController(new UnitOfWork(db), new PasswordHasher<AdminUser>(),
            new AdminAuditLogService(new UnitOfWork(db)), new RecordingLogger().For<AdminController>()), user);

    private static RecordingAuthentication Record(Controller controller)
    {
        var auth = new RecordingAuthentication();
        var services = new ServiceCollection();
        services.AddSingleton<IAuthenticationService>(auth);
        controller.HttpContext.RequestServices = services.BuildServiceProvider();
        return auth;
    }

    private sealed class RecordingAuthentication : IAuthenticationService
    {
        public ClaimsPrincipal? SignedIn { get; private set; }
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) => Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
        {
            SignedIn = principal;
            return Task.CompletedTask;
        }
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
    }
}
