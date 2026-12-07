using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Admin.Models;
using IPRO.Billing;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Xunit;
using EBilling = IPRO.Entities.Billing;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 24, group C: money, PayPal and SuperAdmin's reports.
//   Decision 47 (A02-19)  Revenue, its invoices, credit notes and CSV are for the Super Admin role; other admin
//                         accounts get the not-allowed page and do not see the menu item, the tile or the invoices
//   A01-25        the dashboard loaded whole tables, and its revenue tile was not the report's number
//   A02-16        PayPal plan ids were written back on every package save, with the old plan's recorded price kept
//   W11-12        BillingController had no team-member check of its own
//   TODO 736 (11) one credit note covered every identical PayPal refund of the same payment (C L2)
//   TODO 736 (12) on a free cycle the upgrade credit counted a payment PayPal had refunded (C L6)
// Every id, name and amount is invented.
public class Batch24MoneyTests
{
    // ---------------------------------------------------------------- Decision 47 (A02-19)

    private static readonly string[] MoneyReports = { "Revenue", "Invoices", "Invoice", "CreditNote", "InvoicesCsv" };

    [Fact]
    public void Revenue_invoices_credit_notes_and_the_export_need_the_Super_Admin_role()
    {
        var actions = typeof(ReportsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .ToList();

        foreach (var name in MoneyReports)
        {
            var action = Assert.Single(actions, m => m.Name == name);
            Assert.True(action.GetCustomAttributes<AuthorizeAttribute>().Any(a => a.Policy == "SuperAdmin"),
                $"ReportsController.{name} shows the company's books and must need the Super Admin role");
        }

        // Agent Stats (no money) stays open to every admin (the class's own rule). Decision 52 (2026-12-07) closed
        // Subscriptions too: Batch25MoneyTests.
        foreach (var name in new[] { "Agents" })
            Assert.Empty(Assert.Single(actions, m => m.Name == name).GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal("AdminAccess", Assert.Single(typeof(ReportsController).GetCustomAttributes<AuthorizeAttribute>()).Policy);

        // The role is the one the app already has, and a refused admin lands on the app's not-allowed page.
        var program = Lock583.Read(@"src\IPRO.Admin\Program.cs");
        Assert.Contains("o.AddPolicy(\"SuperAdmin\", p => p.RequireClaim(\"Role\", \"SuperAdmin\"));", program);
        Assert.Contains("o.AccessDeniedPath = \"/Admin/AccessDenied\";", program);
    }

    [Fact]
    public void The_menu_shows_Revenue_to_Super_Admins_only()
    {
        var layout = Lock583.Read(@"src\IPRO.Admin\Views\Shared\_Layout.cshtml");
        var link = layout.IndexOf("href=\"/Reports/Revenue\"", StringComparison.Ordinal);
        Assert.True(link > 0, "the Revenue menu item moved; this pin needs updating");
        Assert.Equal(link, layout.LastIndexOf("href=\"/Reports/Revenue\"", StringComparison.Ordinal));   // one menu item

        // The check opens just before the link and closes just after it.
        var before = layout[..link];
        var check = before.LastIndexOf("@if (User.HasClaim(\"Role\", IPRO.Entities.AdminRoles.SuperAdmin))", StringComparison.Ordinal);
        Assert.True(check > 0);
        var between = before[check..];
        Assert.Equal(1, between.Count(c => c == '{'));
        Assert.Equal(0, between.Count(c => c == '}'));
        Assert.DoesNotContain("<a class=\"nav-link", between[..between.LastIndexOf("<a class=\"nav-link", StringComparison.Ordinal)]);
    }

    [Fact]
    public async Task The_dashboard_works_out_and_shows_the_money_for_Super_Admins_only()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-B24DASH0001", hiddenTestPackage: false);
        await AddInvoiceAsync(testDb, seed, "IPRO-2098-240001", 113.00m, DateTime.UtcNow.AddDays(-3), "8SA24001AA000001A");

        // A Support account: neither figure is worked out, and the page has no tile, no invoices and no link.
        await using (var db = testDb.CreateContext())
        {
            var support = Dashboard(db, Lock583.User(new Claim(ClaimTypes.NameIdentifier, "2"), new Claim(ClaimTypes.Name, "helper"), new Claim("Role", AdminRoles.Support)));
            Assert.IsType<ViewResult>(await support.Index());
            Assert.Null(support.ViewData["MonthRevenue"]);
            Assert.Null(support.ViewData["RecentInvoices"]);
            Assert.Equal(1, support.ViewData["TotalAgents"]);

            support.ViewData["RecentAgents"] = new List<AgentUser>();   // the rows' forms are not what is looked at here
            var html = await RenderAdminAsync("~/Views/AdminDashboard/Index.cshtml", support.ViewData, support.User);
            Assert.Contains("Total Agents", html);
            Assert.DoesNotContain("Net revenue (30 days)", html);
            Assert.DoesNotContain("Recent Invoices", html);
            Assert.DoesNotContain("IPRO-2098-240001", html);
            Assert.DoesNotContain("/Reports/Revenue", html);
        }

        // The Super Admin sees all three.
        await using (var db = testDb.CreateContext())
        {
            var owner = Dashboard(db, SuperAdmin());
            Assert.IsType<ViewResult>(await owner.Index());
            Assert.Equal(113.00m, Assert.IsType<decimal>(owner.ViewData["MonthRevenue"]));
            Assert.Single(Assert.IsType<List<Invoice>>(owner.ViewData["RecentInvoices"]));

            owner.ViewData["RecentAgents"] = new List<AgentUser>();
            var html = await RenderAdminAsync("~/Views/AdminDashboard/Index.cshtml", owner.ViewData, owner.User);
            Assert.Contains("Net revenue (30 days)", html);
            Assert.Contains("$113", html);
            Assert.Contains("Recent Invoices", html);
            Assert.Contains("IPRO-2098-240001", html);
            Assert.Contains("/Reports/Revenue", html);
        }
    }

    // ---------------------------------------------------------------- A01-25

    [Fact]
    public async Task The_dashboard_tile_is_the_net_revenue_the_report_shows()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-B24TILE0001", hiddenTestPackage: false);
        var sandbox = await SeedAsync(testDb, "I-B24TILE0002", hiddenTestPackage: true);
        await AddInvoiceAsync(testDb, seed, "IPRO-2098-240010", 100.00m, DateTime.UtcNow.AddDays(-3), "8SA24010AA000010A");
        await AddInvoiceAsync(testDb, sandbox, "IPRO-2098-240011", 50.00m, DateTime.UtcNow.AddDays(-3), "8SA24011AA000011A");   // a test package: not revenue
        await AddInvoiceAsync(testDb, seed, "IPRO-2098-240012", 70.00m, DateTime.UtcNow.AddDays(-45), "8SA24012AA000012A");     // before the 30 days
        await using (var db = testDb.CreateContext())
        {
            var rule = await db.BillingRules.AsNoTracking().FirstAsync();
            // A credit note of iPro's own (a refund marked in SuperAdmin) ...
            db.Add(new SubscriptionChange
            {
                AgentUserId = seed.AgentId, RequestedBillingRuleId = rule.Id, BillingId = seed.BillingId,
                ChangeType = SubscriptionChangeType.Cancel, Status = SubscriptionChangeStatus.Applied, EffectiveDate = DateTime.UtcNow,
                RefundStatus = RefundStatus.Refunded, RefundGrossAmount = 30.00m, RefundNetAmount = 30.00m,
                CreditNoteNumber = "CN-2098-0010", CreditNoteIssuedAt = DateTime.UtcNow.AddDays(-2), PayPalRefundId = "RF24000000000010"
            });
            // ... and a refund PayPal reported that no credit note covers.
            db.Add(Refund("RF24000000000011", "8SA24010AA000010A", 20.00m, DateTime.UtcNow.AddDays(-1), seed));
            await db.SaveChangesAsync();
        }

        await using var read = testDb.CreateContext();
        var tile = await RevenueFigures.NetSinceAsync(read, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);
        Assert.Equal(50.00m, tile);   // 100 - 30 - 20; before: 150 - 20 = 130 (test package counted, credit note not netted)

        var report = Assert.IsType<ViewResult>(await new ReportsController(new UnitOfWork(read)).Revenue(DateTime.UtcNow.AddDays(-30)));
        Assert.Equal(tile, (decimal)report.ViewData["NetTotal"]!);

        var dashboard = Dashboard(read, SuperAdmin());
        await dashboard.Index();
        Assert.Equal(tile, Assert.IsType<decimal>(dashboard.ViewData["MonthRevenue"]));
    }

    [Fact]
    public async Task The_dashboard_counts_in_the_database_and_reads_only_the_eight_rows_it_shows()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-B24ROWS0001", hiddenTestPackage: false);
        await using (var db = testDb.CreateContext())
        {
            for (var i = 0; i < 9; i++)
            {
                db.Add(NewAgent(seed.RuleId, isActive: i % 3 != 0, createdAt: DateTime.UtcNow.AddDays(-20 + i)));
                db.Add(NewInvoice(seed, $"IPRO-2098-2401{i:D2}", 10m + i, DateTime.UtcNow.AddDays(-20 + i), $"8SA241{i:D2}AA0000000A"));
            }
            await db.SaveChangesAsync();
        }

        await using var read = testDb.CreateContext();
        var dashboard = Dashboard(read, SuperAdmin());
        await dashboard.Index();

        Assert.Equal(10, dashboard.ViewData["TotalAgents"]);     // the seeded adviser and the nine
        Assert.Equal(7, dashboard.ViewData["ActiveAgents"]);     // three of the nine are inactive
        Assert.Equal(1, dashboard.ViewData["ActiveSubs"]);
        var agents = Assert.IsType<List<AgentUser>>(dashboard.ViewData["RecentAgents"]);
        Assert.Equal(8, agents.Count);
        Assert.Equal(agents.OrderByDescending(a => a.CreatedAt).Select(a => a.Id), agents.Select(a => a.Id));
        var invoices = Assert.IsType<List<Invoice>>(dashboard.ViewData["RecentInvoices"]);
        Assert.Equal(8, invoices.Count);
        Assert.Equal("IPRO-2098-240108", invoices[0].InvoiceNumber);   // the newest first
        // Nothing was loaded to be counted: the context tracks no adviser, subscription or invoice.
        Assert.Empty(read.ChangeTracker.Entries<AgentUser>());
        Assert.Empty(read.ChangeTracker.Entries<EBilling>());
        Assert.Empty(read.ChangeTracker.Entries<Invoice>());

        var source = Lock583.Read(@"src\IPRO.Admin\Controllers\AdminDashboardController.cs");
        Assert.DoesNotContain("_agents.GetAllAsync()", source);
        Assert.DoesNotContain("_uow.Billings.GetAllAsync()", source);
        Assert.DoesNotContain("_uow.Invoices.FindAsync(", source);
    }

    // ---------------------------------------------------------------- A02-16

    [Fact]
    public void A_plan_id_box_left_as_shown_keeps_the_stored_plan_and_a_typed_one_loses_its_recorded_price()
    {
        // Left as the page showed it, though the plans were replaced since: the new plan and its price stay.
        Assert.Equal(("P-NEW", (decimal?)65m), PackagesController.PlanIdToSave("P-NEW", 65m, posted: "P-OLD", shownOnForm: "P-OLD"));
        Assert.Equal(("P-NEW", (decimal?)65m), PackagesController.PlanIdToSave("P-NEW", 65m, posted: null, shownOnForm: ""));
        // Typed by hand: saved without its spaces, and the old plan's price no longer describes it.
        Assert.Equal(("P-HAND", (decimal?)null), PackagesController.PlanIdToSave("P-NEW", 65m, posted: " P-HAND ", shownOnForm: "P-NEW"));
        // Cleared by hand.
        Assert.Equal((string.Empty, (decimal?)null), PackagesController.PlanIdToSave("P-NEW", 65m, posted: "", shownOnForm: "P-NEW"));
        // Typed back to what is stored: nothing changes.
        Assert.Equal(("P-NEW", (decimal?)65m), PackagesController.PlanIdToSave("P-NEW", 65m, posted: "P-NEW", shownOnForm: "P-OLD"));
        // A form that does not say what it showed: the posted id is compared with the stored one.
        Assert.Equal(("P-NEW", (decimal?)65m), PackagesController.PlanIdToSave("P-NEW", 65m, posted: "P-NEW", shownOnForm: null));
        Assert.Equal(("P-OTHER", (decimal?)null), PackagesController.PlanIdToSave("P-NEW", 65m, posted: "P-OTHER", shownOnForm: null));

        // The Edit page says what its two boxes showed.
        var view = Lock583.Read(@"src\IPRO.Admin\Views\Packages\Edit.cshtml");
        Assert.Contains("<input type=\"hidden\" name=\"@IPRO.Admin.Controllers.PackagesController.ShownMonthlyPlanIdField\" value=\"@ShownPlanId(IPRO.Admin.Controllers.PackagesController.ShownMonthlyPlanIdField, Model.PayPalMonthlyPlanId)\" />", view);
        Assert.Contains("<input type=\"hidden\" name=\"@IPRO.Admin.Controllers.PackagesController.ShownAnnualPlanIdField\" value=\"@ShownPlanId(IPRO.Admin.Controllers.PackagesController.ShownAnnualPlanIdField, Model.PayPalAnnualPlanId)\" />", view);
    }

    // Review fix (batch 24): Firefox puts typed text back into a box on a reload but not a hidden field's value, so the
    // box could show the old plan beside a fresh "shown" value, and Save would read that as typed by hand.
    [Fact]
    public void The_two_plan_id_boxes_are_not_filled_in_again_by_the_browser()
    {
        var view = Lock583.Read(@"src\IPRO.Admin\Views\Packages\Edit.cshtml");
        Assert.Contains("<input asp-for=\"PayPalMonthlyPlanId\" class=\"form-control\" autocomplete=\"off\"/>", view);
        Assert.Contains("<input asp-for=\"PayPalAnnualPlanId\" class=\"form-control\" autocomplete=\"off\"/>", view);
    }

    [Fact]
    public async Task A_package_page_opened_before_the_plans_were_replaced_does_not_put_the_old_plans_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var rule = new BillingRule
        {
            PackageName = "B24 Example Gold", MonthlyPrice = 65m, AnnualPrice = 650m, IsActive = true,
            PayPalMonthlyPlanId = "P-NEWMONTHLY", PayPalAnnualPlanId = "P-NEWANNUAL", PayPalMonthlyPlanPrice = 65m, PayPalAnnualPlanPrice = 650m
        };
        db.Add(rule);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        PackageEditViewModel Form(string? monthly, string? annual) => new()
        {
            Id = rule.Id, PackageName = "B24 Example Gold", MonthlyPrice = 65m, AnnualPrice = 650m, IsActive = true,
            PayPalMonthlyPlanId = monthly, PayPalAnnualPlanId = annual
        };

        // The page was opened when the plans were P-OLD...; Create / Replace PayPal Plans ran since; then Save here.
        var stale = Packages(db, shownMonthly: "P-OLDMONTHLY", shownAnnual: "P-OLDANNUAL");
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await stale.Edit(Form("P-OLDMONTHLY", "P-OLDANNUAL"))).ActionName);
        Assert.Null(stale.TempData["Warning"]);
        db.ChangeTracker.Clear();
        var kept = await db.BillingRules.AsNoTracking().SingleAsync(r => r.Id == rule.Id);
        Assert.Equal(("P-NEWMONTHLY", "P-NEWANNUAL"), (kept.PayPalMonthlyPlanId, kept.PayPalAnnualPlanId));
        Assert.Equal(((decimal?)65m, (decimal?)650m), (kept.PayPalMonthlyPlanPrice, kept.PayPalAnnualPlanPrice));

        // A monthly plan id typed by hand: saved, its recorded price cleared, said on the page and in the audit log.
        var typed = Packages(db, shownMonthly: "P-NEWMONTHLY", shownAnnual: "P-NEWANNUAL");
        Assert.IsType<RedirectToActionResult>(await typed.Edit(Form("P-TYPEDBYHAND", "P-NEWANNUAL")));
        Assert.Contains("typed by hand", Assert.IsType<string>(typed.TempData["Warning"]));
        db.ChangeTracker.Clear();
        var changed = await db.BillingRules.AsNoTracking().SingleAsync(r => r.Id == rule.Id);
        Assert.Equal("P-TYPEDBYHAND", changed.PayPalMonthlyPlanId);
        Assert.Null(changed.PayPalMonthlyPlanPrice);
        Assert.Equal(("P-NEWANNUAL", (decimal?)650m), (changed.PayPalAnnualPlanId, changed.PayPalAnnualPlanPrice));
        Assert.Contains(await db.AdminAuditLogEntries.AsNoTracking().Where(e => e.Action == "PackageEdit").Select(e => e.Details).ToListAsync(),
            details => details.Contains("PayPal monthly plan id typed by hand", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- W11-12

    [Fact]
    public void Billing_refuses_a_team_member_itself_whatever_the_path()
    {
        IPRO.Web.Controllers.BillingController Billing(params Claim[] claims)
        {
            var controller = new IPRO.Web.Controllers.BillingController(null!, null!, new ConfigurationBuilder().Build(), null!, null!,
                NullLogger<IPRO.Web.Controllers.BillingController>.Instance);
            var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
            controller.ControllerContext = new ControllerContext { HttpContext = http };
            controller.TempData = new TempDataDictionary(http, new NoTempData());
            return controller;
        }
        static ActionExecutingContext Executing(Controller controller) => new(
            new ActionContext(controller.HttpContext, new RouteData(), new ActionDescriptor()),
            new List<IFilterMetadata>(), new Dictionary<string, object?>(), controller);

        // A team member's sign-in: sent to the Dashboard with the owner-only message, before any action runs.
        var teamMember = Billing(new Claim(ClaimTypes.NameIdentifier, "41"), new Claim("TeamMemberId", "7"));
        var refused = Executing(teamMember);
        teamMember.OnActionExecuting(refused);
        Assert.Equal("/portal/Dashboard", Assert.IsType<RedirectResult>(refused.Result).Url);
        Assert.Equal(OwnerOnlyAreas.Message, teamMember.TempData["Error"]);

        // The account owner goes on to the action.
        var owner = Billing(new Claim(ClaimTypes.NameIdentifier, "41"));
        var allowed = Executing(owner);
        owner.OnActionExecuting(allowed);
        Assert.Null(allowed.Result);
        Assert.Null(owner.TempData["Error"]);

        // The check is not an action of its own, and PayPal's webhook (no sign-in) is never a team member.
        var check = typeof(IPRO.Web.Controllers.BillingController).GetMethod("OnActionExecuting")!;
        Assert.NotNull(check.GetCustomAttribute<NonActionAttribute>());
        var signedOut = Billing();
        var webhook = Executing(signedOut);
        signedOut.OnActionExecuting(webhook);
        Assert.Null(webhook.Result);
    }

    // ---------------------------------------------------------------- TODO 736 (11), C L2

    [Fact]
    public async Task One_credit_note_covers_one_refund_and_a_second_identical_refund_needs_attention()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-B24TWICE001", hiddenTestPackage: false);
        await AddInvoiceAsync(testDb, seed, "IPRO-2098-240020", 45.20m, DateTime.UtcNow.AddDays(-10), "8SA24020AA000020A");
        int firstId, secondId;
        await using (var db = testDb.CreateContext())
        {
            var rule = await db.BillingRules.AsNoTracking().FirstAsync();
            // The refund marked in SuperAdmin, with the payment's id typed where PayPal's refund id belongs.
            db.Add(new SubscriptionChange
            {
                AgentUserId = seed.AgentId, RequestedBillingRuleId = rule.Id, BillingId = seed.BillingId,
                ChangeType = SubscriptionChangeType.Cancel, Status = SubscriptionChangeStatus.Applied, EffectiveDate = DateTime.UtcNow,
                RefundStatus = RefundStatus.Refunded, RefundGrossAmount = 45.20m, RefundNetAmount = 45.20m,
                RefundPayPalTransactionId = "8SA24020AA000020A",
                CreditNoteNumber = "CN-2098-0020", CreditNoteIssuedAt = DateTime.UtcNow.AddDays(-3), PayPalRefundId = "8SA24020AA000020A"
            });
            // The payment was refunded twice at PayPal, the same amount each time.
            var first = Refund("RF24000000000020", "8SA24020AA000020A", 45.20m, DateTime.UtcNow.AddDays(-3), seed);
            var second = Refund("RF24000000000021", "8SA24020AA000020A", 45.20m, DateTime.UtcNow.AddHours(-2), seed);
            db.AddRange(first, second);
            await db.SaveChangesAsync();
            (firstId, secondId) = (first.Id, second.Id);
        }

        await using var read = testDb.CreateContext();
        var listed = await PayPalSaleReversals.ListAsync(read);
        Assert.True(listed.Single(e => e.Row.Id == firstId).CoveredByCreditNote);
        Assert.False(listed.Single(e => e.Row.Id == secondId).CoveredByCreditNote);   // before: both "covered"

        // The second refund is listed for attention and comes off revenue; the first is the credit note's.
        Assert.Equal(secondId, Assert.Single(await PayPalSaleReversals.NeedingAttentionAsync(read)).Row.Id);
        Assert.Equal(secondId, Assert.Single(await PayPalSaleReversals.LedgerEntriesAsync(read, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow.AddDays(1))).SourceId);
        // Asked about the last day alone (only the second refund is in it), the answer is the same.
        Assert.Equal(secondId, Assert.Single(await PayPalSaleReversals.LedgerEntriesAsync(read, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1))).SourceId);
    }

    [Fact]
    public async Task A_credit_note_that_names_its_refund_stands_for_that_one_not_for_an_earlier_twin()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-B24NAMED001", hiddenTestPackage: false);
        await AddInvoiceAsync(testDb, seed, "IPRO-2098-240030", 45.20m, DateTime.UtcNow.AddDays(-10), "8SA24030AA000030A");
        int firstId, secondId;
        await using (var db = testDb.CreateContext())
        {
            var rule = await db.BillingRules.AsNoTracking().FirstAsync();
            db.Add(new SubscriptionChange
            {
                AgentUserId = seed.AgentId, RequestedBillingRuleId = rule.Id, BillingId = seed.BillingId,
                ChangeType = SubscriptionChangeType.Cancel, Status = SubscriptionChangeStatus.Applied, EffectiveDate = DateTime.UtcNow,
                RefundStatus = RefundStatus.Refunded, RefundGrossAmount = 45.20m, RefundNetAmount = 45.20m,
                RefundPayPalTransactionId = "8SA24030AA000030A",
                CreditNoteNumber = "CN-2098-0030", CreditNoteIssuedAt = DateTime.UtcNow.AddDays(-1), PayPalRefundId = "RF24000000000031"
            });
            var first = Refund("RF24000000000030", "8SA24030AA000030A", 45.20m, DateTime.UtcNow.AddDays(-3), seed);
            var second = Refund("RF24000000000031", "8SA24030AA000030A", 45.20m, DateTime.UtcNow.AddDays(-1), seed);
            db.AddRange(first, second);
            await db.SaveChangesAsync();
            (firstId, secondId) = (first.Id, second.Id);
        }

        await using var read = testDb.CreateContext();
        var listed = await PayPalSaleReversals.ListAsync(read);
        Assert.True(listed.Single(e => e.Row.Id == secondId).CoveredByCreditNote);    // by PayPal's own refund id
        Assert.False(listed.Single(e => e.Row.Id == firstId).CoveredByCreditNote);    // the credit note is spoken for
    }

    // Review fix (batch 24): the refund a credit note names is the note's even when PayPal recorded it with another
    // amount, or against another payment. The note covers no second refund on top of it.
    [Fact]
    public async Task A_credit_note_that_names_a_refund_of_another_amount_or_payment_covers_no_second_refund()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-B24AMOUNT01", hiddenTestPackage: false);
        await AddInvoiceAsync(testDb, seed, "IPRO-2098-240040", 45.20m, DateTime.UtcNow.AddDays(-10), "8SA24040AA000040A");
        int namedId, secondId, elsewhereId, otherSecondId;
        await using (var db = testDb.CreateContext())
        {
            var rule = await db.BillingRules.AsNoTracking().FirstAsync();
            SubscriptionChange Note(string number, string sale, string refundId) => new()
            {
                AgentUserId = seed.AgentId, RequestedBillingRuleId = rule.Id, BillingId = seed.BillingId,
                ChangeType = SubscriptionChangeType.Cancel, Status = SubscriptionChangeStatus.Applied, EffectiveDate = DateTime.UtcNow,
                RefundStatus = RefundStatus.Refunded, RefundGrossAmount = 45.20m, RefundNetAmount = 45.20m,
                RefundPayPalTransactionId = sale,
                CreditNoteNumber = number, CreditNoteIssuedAt = DateTime.UtcNow.AddDays(-3), PayPalRefundId = refundId
            };

            // The credit note says 45.20 and names RF...40; PayPal recorded that refund as 45.00. Then a second refund of
            // 45.20 on the same payment arrives.
            db.Add(Note("CN-2098-0040", "8SA24040AA000040A", "RF24000000000040"));
            var named = Refund("RF24000000000040", "8SA24040AA000040A", 45.00m, DateTime.UtcNow.AddDays(-3), seed);
            var second = Refund("RF24000000000041", "8SA24040AA000040A", 45.20m, DateTime.UtcNow.AddHours(-2), seed);

            // Another credit note names RF...50, which PayPal recorded against ANOTHER payment (no credit note there).
            // A refund of 45.20 on the note's own payment arrives.
            db.Add(Note("CN-2098-0050", "8SA24050AA000050A", "RF24000000000050"));
            var elsewhere = Refund("RF24000000000050", "8SA24059AA000059A", 45.20m, DateTime.UtcNow.AddDays(-3), seed);
            var otherSecond = Refund("RF24000000000051", "8SA24050AA000050A", 45.20m, DateTime.UtcNow.AddHours(-2), seed);

            db.AddRange(named, second, elsewhere, otherSecond);
            await db.SaveChangesAsync();
            (namedId, secondId, elsewhereId, otherSecondId) = (named.Id, second.Id, elsewhere.Id, otherSecond.Id);
        }

        await using var read = testDb.CreateContext();
        var listed = await PayPalSaleReversals.ListAsync(read);
        Assert.True(listed.Single(e => e.Row.Id == namedId).CoveredByCreditNote);        // by PayPal's own refund id
        Assert.False(listed.Single(e => e.Row.Id == secondId).CoveredByCreditNote);      // before: covered as well
        Assert.True(listed.Single(e => e.Row.Id == elsewhereId).CoveredByCreditNote);
        Assert.False(listed.Single(e => e.Row.Id == otherSecondId).CoveredByCreditNote);

        // The two second refunds are listed for attention and come off revenue.
        var expected = new[] { secondId, otherSecondId }.OrderBy(id => id).ToArray();
        Assert.Equal(expected, (await PayPalSaleReversals.NeedingAttentionAsync(read)).Select(e => e.Row.Id).OrderBy(id => id).ToArray());
        Assert.Equal(expected,
            (await PayPalSaleReversals.LedgerEntriesAsync(read, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow.AddDays(1))).Select(e => e.SourceId).OrderBy(id => id).ToArray());
        // Asked about the last day alone (the named refunds are not in it, one of them is on another payment), the same.
        Assert.Equal(expected,
            (await PayPalSaleReversals.LedgerEntriesAsync(read, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1))).Select(e => e.SourceId).OrderBy(id => id).ToArray());
    }

    // ---------------------------------------------------------------- TODO 736 (12), C L6

    [Fact]
    public async Task What_settled_for_the_cycle_leaves_out_money_PayPal_gave_back_but_not_a_reward()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-B24SETT0001", hiddenTestPackage: false);
        var cycleStart = DateTime.UtcNow.AddDays(-10);
        int invoiceId;
        await using (var db = testDb.CreateContext())
        {
            var invoice = NewInvoice(seed, "IPRO-2098-240040", 70m, cycleStart.AddHours(-2), "8SA24040AA000040A");
            db.Add(invoice);
            await db.SaveChangesAsync();
            invoiceId = invoice.Id;
            db.Add(new InvoiceLineItem { InvoiceId = invoiceId, Description = "Silver - monthly", Amount = 20m, SortOrder = 1 });
            db.Add(new InvoiceLineItem { InvoiceId = invoiceId, Description = "Website setup fee", Amount = 50m, SortOrder = 2 });

            // PayPal refunded 15.00 of this cycle's payment ...
            var refund = Refund("RF24000000000040", "8SA24040AA000040A", 15.00m, DateTime.UtcNow.AddDays(-2), seed);
            refund.InvoiceId = invoiceId;
            // ... and 4.00 more went back as a Refer a Friend reward, which is not money back for the service.
            var reward = Refund("RF24000000000041", "8SA24040AA000040A", 4.00m, DateTime.UtcNow.AddDays(-1), seed);
            reward.InvoiceId = invoiceId;
            db.AddRange(refund, reward);
            db.Referrals.Add(new Referral
            {
                AgentUserId = seed.AgentId, FriendAgentUserId = 980000 + Random.Shared.Next(1, 9999), Code = "B24-RWD",
                FriendName = "Sam Friend", RewardAmount = 4m, Stage = ReferralStages.Paid, SignedUpAt = DateTime.UtcNow.AddDays(-60),
                EarnedAt = DateTime.UtcNow.AddDays(-5), RewardNet = 4m, RewardTax = 0m, RewardGross = 4m, RewardTaxRate = 0m,
                RefundPlan = "8SA24040AA000040A=4.00", CreditNoteNumber = "CN-2098-0040", PaidAt = DateTime.UtcNow.AddDays(-1),
                RefundTransactionId = "RF24000000000041"
            });
            // A chargeback iPro won back is money iPro has.
            var wonBack = Refund("RV24000000000042", "8SA24040AA000040A", 9.00m, DateTime.UtcNow.AddDays(-1), seed);
            wonBack.Kind = PayPalSaleReversal.ReversalKind;
            wonBack.InvoiceId = invoiceId;
            wonBack.FundsReturnedAt = DateTime.UtcNow;
            db.Add(wonBack);
            await db.SaveChangesAsync();
        }

        await using var read = testDb.CreateContext();
        var returned = await PayPalSaleReversals.ReturnedOnInvoicesAsync(read, new List<int> { invoiceId });
        Assert.Equal(15.00m, Assert.Single(returned).Value);
        Assert.Equal(5m, await NewService(read).SettledForCycleAsync(seed.BillingId, cycleStart));   // 20 paid for the cycle, 15 given back; before: 20
    }

    [Fact]
    public async Task Money_given_back_comes_off_what_settled_net_of_the_invoices_tax()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedAsync(testDb, "I-B24SETT0002", hiddenTestPackage: false);
        var cycleStart = DateTime.UtcNow.AddDays(-10);
        await using (var db = testDb.CreateContext())
        {
            var invoice = NewInvoice(seed, "IPRO-2098-240050", 113m, cycleStart.AddHours(1), "8SA24050AA000050A");
            invoice.SubTotal = 100m;
            invoice.TaxRate = 0.13m;
            invoice.TaxAmount = 13m;
            invoice.TaxRegion = "ON HST";
            db.Add(invoice);
            await db.SaveChangesAsync();
            var refund = Refund("RF24000000000050", "8SA24050AA000050A", 56.50m, DateTime.UtcNow.AddDays(-2), seed);
            refund.InvoiceId = invoice.Id;
            db.Add(refund);
            await db.SaveChangesAsync();
        }

        await using var read = testDb.CreateContext();
        Assert.Equal(50m, await NewService(read).SettledForCycleAsync(seed.BillingId, cycleStart));   // 100 - 56.50 / 1.13
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Seed(int AgentId, int BillingId, int RuleId);

    private static AgentUser NewAgent(int ruleId, bool isActive = true, DateTime? createdAt = null) => new()
    {
        UserName = $"b24-{Guid.NewGuid():N}"[..20],
        Email = $"b24-{Guid.NewGuid():N}"[..12] + "@example.com",
        FirstName = "Test",
        LastName = "Adviser",
        DomainName = $"b24-{Guid.NewGuid():N}"[..24],
        PackageId = ruleId,
        IsActive = isActive,
        CreatedAt = createdAt ?? DateTime.UtcNow.AddDays(-40)
    };

    private static async Task<Seed> SeedAsync(TestDatabase testDb, string subscriptionId, bool hiddenTestPackage)
    {
        await using var db = testDb.CreateContext();
        var rule = new BillingRule { PackageName = $"Pk-{Guid.NewGuid():N}"[..20], MonthlyPrice = 40m, IsHiddenTestPackage = hiddenTestPackage };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = NewAgent(rule.Id);
        db.Add(agent);
        await db.SaveChangesAsync();
        var billing = new EBilling
        {
            AgentUserId = agent.Id,
            BillingRuleId = rule.Id,
            PayPalSubscriptionId = subscriptionId,
            Amount = 40m,
            Status = hiddenTestPackage ? BillingStatus.Cancelled : BillingStatus.Active,
            Period = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow.AddMonths(-1)
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        return new Seed(agent.Id, billing.Id, rule.Id);
    }

    private static Invoice NewInvoice(Seed seed, string number, decimal total, DateTime issuedAt, string transactionId) => new()
    {
        AgentUserId = seed.AgentId,
        BillingId = seed.BillingId,
        InvoiceNumber = number,
        SubTotal = total,
        TaxAmount = 0m,
        TaxRate = 0m,
        TaxRegion = "No tax",
        Total = total,
        Currency = "CAD",
        PayPalTransactionId = transactionId,
        IssuedAt = issuedAt,
        IsPaid = true
    };

    private static async Task AddInvoiceAsync(TestDatabase testDb, Seed seed, string number, decimal total, DateTime issuedAt, string transactionId)
    {
        await using var db = testDb.CreateContext();
        db.Add(NewInvoice(seed, number, total, issuedAt, transactionId));
        await db.SaveChangesAsync();
    }

    // A refund as PayPal's notice records it (PayPalSaleReversals.RecordAsync), written straight to its table.
    private static PayPalSaleReversal Refund(string refundId, string saleId, decimal amount, DateTime occurredAt, Seed seed) => new()
    {
        Kind = PayPalSaleReversal.RefundKind,
        PayPalReference = refundId,
        PayPalSaleId = saleId,
        AgentUserId = seed.AgentId,
        BillingId = seed.BillingId,
        Amount = amount,
        Currency = "CAD",
        OccurredAt = occurredAt
    };

    private static ClaimsPrincipal SuperAdmin() =>
        Lock583.User(new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", AdminRoles.SuperAdmin));

    private static AdminDashboardController Dashboard(IPRODbContext db, ClaimsPrincipal user)
    {
        var uow = new UnitOfWork(db);
        return new AdminDashboardController(new AgentService(uow, new PasswordHasher<AgentUser>()), uow, db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
        };
    }

    // The Edit form as the browser posts it: the two hidden fields say what the plan id boxes showed.
    private static PackagesController Packages(IPRODbContext db, string shownMonthly, string shownAnnual)
    {
        var controller = Lock583.Prepare(new PackagesController(new UnitOfWork(db), null!, new AdminAuditLogService(new UnitOfWork(db))), SuperAdmin());
        controller.Request.ContentType = "application/x-www-form-urlencoded";
        controller.Request.Form = new FormCollection(new Dictionary<string, StringValues>
        {
            [PackagesController.ShownMonthlyPlanIdField] = shownMonthly,
            [PackagesController.ShownAnnualPlanIdField] = shownAnnual
        });
        return controller;
    }

    private static PayPalBillingService NewService(IPRODbContext db) => new(
        new UnitOfWork(db), db, new NoNetwork(), new TestEmailRecorder(),
        Options.Create(new PayPalSettings()),
        new ConfigurationBuilder().Build(),
        NullLogger<PayPalBillingService>.Instance);

    // The admin app's own compiled view, rendered for the given admin with what the action handed it (no layout).
    private static async Task<string> RenderAdminAsync(string viewPath, ViewDataDictionary viewData, ClaimsPrincipal user)
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new Microsoft.AspNetCore.Builder.WebApplicationOptions
        {
            ApplicationName = typeof(ReportsController).Assembly.GetName().Name,
            ContentRootPath = Path.Combine(Lock583.RepoRoot(), "src", "IPRO.Admin"),
            EnvironmentName = "Production",
        });
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(ReportsController).Assembly);
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = user };
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "render"));
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var engine = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Mvc.Razor.IRazorViewEngine>();
        var found = engine.GetView(executingFilePath: null, viewPath: viewPath, isMainPage: false);
        Assert.True(found.Success, $"{viewPath} was not found among the admin app's compiled views");
        await using var writer = new StringWriter();
        await found.View!.RenderAsync(new Microsoft.AspNetCore.Mvc.Rendering.ViewContext(
            actionContext, found.View, viewData, new TempDataDictionary(http, new NoTempData()), writer, new HtmlHelperOptions()));
        return writer.ToString();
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
}
