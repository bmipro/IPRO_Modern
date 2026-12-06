using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Admin.Models;
using IPRO.Billing;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 21, group A: SuperAdmin advisers, admin users and admin pages.
//   A01-09  a failed admin sign-in wrote the typed name (sometimes a password) into the audit log
//   A01-11  every adviser edit was logged as "profile updated", whatever changed
//   A01-16  Setup Domain could be cleared, or saved as a name the free-address certificate does not cover
//   A01-17  an adviser on a retired package could not be saved without picking another package
//   A01-19  an adviser could be given an email a team member signs in with
//   A01-20  a failed delete said "deactivated only" after PayPal was already cancelled
//   A01-27  a refused admin edit was written onto the tracked row
//   A02-18  the province code on Tax Rates was editable, so a typo left a province with no tax
//   A02-26  Domains, Email Setup and Website Leads printed UTC times with no label
public class Batch21AdminTests
{
    // ---- set-up --------------------------------------------------------------------------------------------

    private static async Task<int> SeedAdviserAsync(TestDatabase testDb, bool packageActive = true)
    {
        await using var seed = testDb.CreateContext();
        var rule = new BillingRule { PackageName = ($"B21A-{Guid.NewGuid():N}")[..20], MonthlyPrice = 60m, AnnualPrice = 600m, IsActive = packageActive };
        seed.Add(rule);
        await seed.SaveChangesAsync();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var adviser = new AgentUser
        {
            UserName = $"b21a-{tag}", Email = $"b21a-{tag}@example.com", FirstName = "Noor", LastName = "Haddad", CompanyName = "Haddad Planning",
            DomainName = $"b21a-{tag}.247advisers.com", City = "Toronto", Province = "Ontario", PostalCode = "M5V 1A1", Country = "Canada",
            Phone = "416-555-0100", BusinessType = "Insurance", PackageId = rule.Id, IsActive = true
        };
        seed.Add(adviser);
        await seed.SaveChangesAsync();
        return adviser.Id;
    }

    private static AgentsController Agents(IPRODbContext db, IAdminAuditLogService audit, IBillingService? billing = null, IServiceProvider? services = null)
    {
        var uow = new UnitOfWork(db);
        return Lock583.Prepare(new AgentsController(
                new AgentService(uow, new PasswordHasher<AgentUser>()), new WebsiteService(uow), uow, billing!,
                new PasswordHasher<AgentUser>(), NullLogger<AgentsController>.Instance, audit, db,
                services ?? new ServiceCollection().BuildServiceProvider()),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", "SuperAdmin")));
    }

    // The form as the page posts it for this adviser, then changed by the test.
    private static async Task<(IActionResult Result, AgentsController Controller)> EditAsync(
        TestDatabase testDb, int id, Action<AgentEditViewModel> change, IAdminAuditLogService? audit = null)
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
        var controller = Agents(db, audit ?? new RecordingAudit());
        return (await controller.Edit(id, model), controller);
    }

    private static List<string> Errors(AgentsController controller) =>
        controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();

    private static async Task<AgentUser> StoredAsync(TestDatabase testDb, int id)
    {
        await using var db = testDb.CreateContext();
        return await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == id);
    }

    // ---- A01-09: a failed admin sign-in ----------------------------------------------------------------------

    [Fact]
    public async Task A_failed_admin_sign_in_with_a_name_that_is_no_account_does_not_store_the_typed_name()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await Lock583.SeedAdminAsync(testDb, "boss21");

        // An admin pastes their password into Username.
        Assert.Equal("Invalid credentials.", await Lock583.AdminRefusalAsync(testDb, "Pasted-Secret-21x", "anything", new RecordingLogger()));
        // A real admin name with a wrong password is still named, as before.
        Assert.Equal("Invalid credentials.", await Lock583.AdminRefusalAsync(testDb, "boss21", "wrong-one", new RecordingLogger()));

        await using var db = testDb.CreateContext();
        var failed = await db.AdminAuditLogEntries.AsNoTracking().Where(e => e.Action == "LoginFailed").OrderBy(e => e.Id).ToListAsync();
        Assert.Equal(2, failed.Count);
        Assert.All(failed, e => Assert.DoesNotContain("Pasted-Secret-21x", e.Details, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("a name that is no admin account", failed[0].Details);
        Assert.Contains("'boss21'", failed[1].Details);
    }

    // ---- A01-11: the adviser edit's audit line ---------------------------------------------------------------

    [Fact]
    public async Task An_adviser_edit_that_changes_the_sign_in_email_logs_the_old_and_new_address()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb);
        var before = (await StoredAsync(testDb, id)).Email;
        var audit = new RecordingAudit();

        var (result, _) = await EditAsync(testDb, id, m => m.Email = "moved-b21@example.com", audit);

        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(result).ActionName);
        var entry = Assert.Single(audit.Entries, e => e.Action == "AgentEdit");
        Assert.Contains($"email '{before}' -> 'moved-b21@example.com'", entry.Details);
    }

    [Fact]
    public void The_account_field_changes_name_each_changed_field_and_nothing_else()
    {
        var agent = new AgentUser { Email = "a@example.com", UserName = "pat", DomainName = "pat.247advisers.com", PackageId = 3, PromotionCode = "", MustChangePassword = false };
        var same = new AgentEditViewModel { Email = "a@example.com", UserName = "pat", DomainName = "pat.247advisers.com", PackageId = 3, PromotionCode = "" };
        Assert.Empty(AgentsController.AccountFieldChanges(agent, same));

        var changed = new AgentEditViewModel { Email = "b@example.com", UserName = "pat2", DomainName = "pat2.247advisers.com", PackageId = 5, PromotionCode = "", MustChangePassword = true };
        var changes = AgentsController.AccountFieldChanges(agent, changed);
        Assert.Contains("email 'a@example.com' -> 'b@example.com'", changes);
        Assert.Contains("username 'pat' -> 'pat2'", changes);
        Assert.Contains("setup domain 'pat.247advisers.com' -> 'pat2.247advisers.com'", changes);
        Assert.Contains("package id 3 -> 5", changes);
        Assert.Contains("must change password: on", changes);
        Assert.Equal(5, changes.Count);
    }

    // ---- A01-16: Setup Domain --------------------------------------------------------------------------------

    [Fact]
    public async Task Clearing_the_setup_domain_is_refused_and_the_free_address_stays()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb);
        var before = (await StoredAsync(testDb, id)).DomainName;

        var (result, controller) = await EditAsync(testDb, id, m => m.DomainName = "  ");

        Assert.IsType<ViewResult>(result);
        Assert.Contains(Errors(controller), e => e.StartsWith("Setup domain is required", StringComparison.Ordinal));
        Assert.Equal(before, (await StoredAsync(testDb, id)).DomainName);
    }

    [Fact]
    public async Task A_setup_domain_with_two_names_before_the_zone_is_refused()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb);
        var before = (await StoredAsync(testDb, id)).DomainName;

        var (result, controller) = await EditAsync(testDb, id, m => m.DomainName = "a.b21.247advisers.com");

        Assert.IsType<ViewResult>(result);
        Assert.Contains(Errors(controller), e => e.StartsWith("Setup domain must be one name before .247advisers.com", StringComparison.Ordinal));
        Assert.Equal(before, (await StoredAsync(testDb, id)).DomainName);
    }

    [Fact]
    public async Task A_new_setup_domain_of_one_name_under_the_zone_still_saves()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb);
        var name = $"new-{Guid.NewGuid():N}"[..14] + ".247advisers.com";

        var (result, _) = await EditAsync(testDb, id, m => m.DomainName = name);

        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal(name, (await StoredAsync(testDb, id)).DomainName);
    }

    [Theory]
    [InlineData("agentname", true)]
    [InlineData("agent-name2", true)]
    [InlineData("xn--bcher-kva", true)]
    [InlineData("", false)]
    [InlineData("a.b", false)]
    [InlineData("-agent", false)]
    [InlineData("agent-", false)]
    [InlineData("agent_name", false)]
    [InlineData("Agent", false)]
    public void A_free_address_name_is_one_label_of_letters_digits_and_dashes(string label, bool ok)
    {
        Assert.Equal(ok, AgentsController.IsFreeAddressLabel(label));
        Assert.False(AgentsController.IsFreeAddressLabel(new string('a', 64)));
    }

    // ---- A01-17: an adviser on a retired package -------------------------------------------------------------

    [Fact]
    public async Task The_adviser_form_offers_the_advisers_own_package_when_it_is_no_longer_active()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb, packageActive: false);
        var packageId = (await StoredAsync(testDb, id)).PackageId;

        await using var db = testDb.CreateContext();
        var view = Assert.IsType<ViewResult>(await Agents(db, new RecordingAudit()).Edit(id));

        var packages = Assert.IsAssignableFrom<IEnumerable<BillingRule>>(view.ViewData["Packages"]).ToList();
        Assert.Contains(packages, p => p.Id == packageId);
        Assert.All(packages.Where(p => p.Id != packageId), p => Assert.True(p.IsActive));

        // The page says it is retired.
        Assert.Contains("@package.PackageName@(package.IsActive ? \"\" : \" (no longer offered)\")</option>", Lock583.Read(@"src\IPRO.Admin\Views\Agents\Edit.cshtml"));
    }

    // ---- A01-19: an adviser's email and the team members' sign-ins -------------------------------------------

    [Fact]
    public async Task An_adviser_cannot_be_given_an_email_a_team_member_signs_in_with()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb);
        var otherId = await SeedAdviserAsync(testDb);
        await Lock583.SeedTeamMemberAsync(testDb, otherId, "helper-b21@example.com");
        var before = (await StoredAsync(testDb, id)).Email;

        var (result, controller) = await EditAsync(testDb, id, m => m.Email = "helper-b21@example.com");

        Assert.IsType<ViewResult>(result);
        Assert.Contains("Email is already used by a team member's sign-in. Each sign-in needs its own email address.", Errors(controller));
        Assert.Equal(before, (await StoredAsync(testDb, id)).Email);
    }

    [Fact]
    public async Task An_adviser_who_already_shares_an_email_with_a_team_member_can_still_be_edited()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb);
        await Lock583.SeedTeamMemberAsync(testDb, id, (await StoredAsync(testDb, id)).Email);   // from before the rule

        var (result, _) = await EditAsync(testDb, id, m => m.LastName = "Renamed");

        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("Renamed", (await StoredAsync(testDb, id)).LastName);
    }

    // ---- A01-20: a failed delete after PayPal was cancelled --------------------------------------------------

    [Fact]
    public async Task A_failed_delete_says_the_PayPal_subscription_was_cancelled_on_screen_and_in_the_audit_log()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb);
        await using var db = testDb.CreateContext();
        var packageId = (await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == id)).PackageId;
        db.Add(new IPRO.Entities.Billing
        {
            AgentUserId = id, BillingRuleId = packageId, Amount = 60m, Period = BillingPeriod.Monthly,
            Status = BillingStatus.Active, StartDate = DateTime.UtcNow.AddMonths(-2), PayPalSubscriptionId = "I-B21A"
        });
        db.Add(new Article { AgentUserId = id, Title = "A", Content = "c", ImageUrl = "https://storage.example.test/article-media/b21a.jpg" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        // The erasure fails part-way, as a lock timeout would.
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER trg_b21a_fail BEFORE DELETE ON Articles FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'simulated mid-shred failure'");
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton<IBlobStorageService>(new NoBlobs());
            var audit = new RecordingAudit();
            var controller = Agents(db, audit, CancelOnly.For(db, id), services.BuildServiceProvider());

            Assert.IsType<RedirectToActionResult>(await controller.Delete(id));

            Assert.True(await db.AgentUsers.AsNoTracking().AnyAsync(a => a.Id == id));
            var error = Assert.IsType<string>(controller.TempData["Error"]);
            Assert.Contains("Deletion FAILED", error);
            Assert.Contains("Their PayPal subscription WAS cancelled before the erasure and stays cancelled", error);
            var entry = Assert.Single(audit.Entries, e => e.Action == "AgentDeleteFailed");
            Assert.Contains("their PayPal subscription WAS cancelled and stays cancelled after Activate", entry.Details);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS trg_b21a_fail");
        }
    }

    // ---- A01-27: a refused admin edit ------------------------------------------------------------------------

    [Fact]
    public async Task A_refused_demotion_of_the_last_Super_Admin_is_not_saved_by_a_later_save_in_the_same_request()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var adminId = await Lock583.SeedAdminAsync(testDb, "only-super21");

        await using (var db = testDb.CreateContext())
        {
            var controller = Lock583.AdminUsers(db, new RecordingLogger(), adminId, "only-super21");
            var view = Assert.IsType<ViewResult>(await controller.Edit(adminId, "Someone Else", AdminRoles.Support, true));
            var shown = Assert.IsType<AdminUser>(view.Model);
            Assert.Equal(AdminRoles.Support, shown.Role);          // the form shows what was posted
            Assert.Equal("Someone Else", shown.FullName);

            await db.SaveChangesAsync();                            // what an audit line on that path would do
        }

        await using var check = testDb.CreateContext();
        var row = await check.AdminUsers.AsNoTracking().SingleAsync(a => a.Id == adminId);
        Assert.Equal(AdminRoles.SuperAdmin, row.Role);
        Assert.Equal("Admin only-super21", row.FullName);
    }

    // ---- A02-18: Tax Rates -----------------------------------------------------------------------------------

    private static async Task<int> SeedOntarioAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();
        var row = new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "Ontario", TaxLabel = "13% HST", Rate = 0.13m, IsActive = true };
        db.ProvinceTaxRates.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static TaxRatesController TaxRates(IPRODbContext db) =>
        Lock583.Prepare(new TaxRatesController(new UnitOfWork(db), new RecordingAudit()),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", "SuperAdmin")));

    [Fact]
    public async Task A_posted_province_code_and_name_are_ignored_and_the_label_and_rate_are_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var rowId = await SeedOntarioAsync(testDb);

        await using (var db = testDb.CreateContext())
        {
            var model = new TaxRateEditViewModel
            {
                Rates = { new TaxRateRowViewModel { Id = rowId, ProvinceCode = "OM", ProvinceName = "Ontari", TaxLabel = "HST 13%", RatePercent = 13m, IsActive = true } }
            };
            Assert.IsType<RedirectToActionResult>(await TaxRates(db).Index(model));
        }

        await using var check = testDb.CreateContext();
        var row = await check.ProvinceTaxRates.AsNoTracking().SingleAsync(r => r.Id == rowId);
        Assert.Equal("ON", row.ProvinceCode);
        Assert.Equal("Ontario", row.ProvinceName);
        Assert.Equal("HST 13%", row.TaxLabel);
        Assert.Equal(0.13m, row.Rate);
    }

    [Fact]
    public async Task A_tax_label_longer_than_its_column_is_refused_with_a_message()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var rowId = await SeedOntarioAsync(testDb);

        await using (var db = testDb.CreateContext())
        {
            var model = new TaxRateEditViewModel
            {
                Rates = { new TaxRateRowViewModel { Id = rowId, ProvinceCode = "ON", ProvinceName = "Ontario", TaxLabel = new string('H', 81), RatePercent = 13m, IsActive = true } }
            };
            var result = await TaxRates(db).Index(model);
            Assert.Equal($"A tax label can be at most {TaxRatesController.TaxLabelMaxLength} characters.", Lock583.Error(result));
        }

        await using var check = testDb.CreateContext();
        Assert.Equal("13% HST", (await check.ProvinceTaxRates.AsNoTracking().SingleAsync(r => r.Id == rowId)).TaxLabel);
    }

    [Fact]
    public void The_tax_rates_page_shows_the_province_code_and_name_as_text()
    {
        var view = Lock583.Read(@"src\IPRO.Admin\Views\TaxRates\Index.cshtml");
        Assert.Contains("<input type=\"hidden\" asp-for=\"Rates[i].ProvinceCode\"/>", view);
        Assert.Contains("<input type=\"hidden\" asp-for=\"Rates[i].ProvinceName\"/>", view);
        Assert.DoesNotContain("<input asp-for=\"Rates[i].ProvinceCode\" class=", view);
        Assert.DoesNotContain("<input asp-for=\"Rates[i].ProvinceName\" class=", view);
        Assert.Contains("<input asp-for=\"Rates[i].TaxLabel\" class=\"form-control form-control-sm\" placeholder=\"13% HST\" maxlength=\"80\"/>", view);
    }

    // ---- A02-26: admin times on the SuperAdmin clock ---------------------------------------------------------

    [Fact]
    public void No_SuperAdmin_view_trusts_the_servers_own_clock()
    {
        var views = Path.Combine(Lock583.RepoRoot(), "src", "IPRO.Admin", "Views");
        var offenders = Directory.EnumerateFiles(views, "*.cshtml", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains(".ToLocalTime()"))
            .Select(f => Path.GetRelativePath(views, f))
            .ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public async Task The_domains_page_prints_the_last_check_on_the_labelled_SuperAdmin_clock()
    {
        var domain = new AgentDomain
        {
            Id = 21, AgentUserId = 7, AgentWebsiteId = 9, DomainName = "www.render-b21.example.test", WwwDomain = "www.render-b21.example.test",
            RootDomain = "render-b21.example.test", DnsTarget = "platform.example.test", IsPrimary = false, VerificationToken = "b21-token",
            OwnershipVerifiedAt = new DateTime(2026, 7, 1, 15, 0, 0, DateTimeKind.Utc),
            DnsStatus = AgentDomainStatus.Bound, AzureBindingStatus = AgentDomainStatus.Bound, SslStatus = AgentDomainStatus.Bound,
            LastCheckedAt = new DateTime(2026, 7, 4, 16, 0, 0, DateTimeKind.Utc)
        };
        IReadOnlyList<AgentDomainViewModel> items = new List<AgentDomainViewModel>
        {
            new() { Domain = domain, AgentName = "Noor Haddad", AgentEmail = "noor@example.com", TemporaryDomain = "noor.247advisers.com" }
        };

        var html = await BuilderImportScreens571Tests.RenderAsync("~/Views/Domains/Index.cshtml", items);

        Assert.Contains("Jul 4, 2026 12:00 PM ET", html);   // 16:00 UTC is noon in Toronto in July
    }

    // ---- fakes -----------------------------------------------------------------------------------------------

    private sealed class RecordingAudit : IAdminAuditLogService
    {
        public sealed record Entry(string Action, string Details);
        public List<Entry> Entries { get; } = new();
        public Task LogAsync(int adminUserId, string adminUsername, string action, string details)
        {
            Entries.Add(new Entry(action, details));
            return Task.CompletedTask;
        }
    }

    private sealed class NoBlobs : IBlobStorageService
    {
        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(true);
        public Task<string> UploadAsync(Stream f, string n, string c, string t, bool p) => Task.FromResult("");
        public Task<Stream?> DownloadAsync(string blobUrl) => Task.FromResult<Stream?>(null);
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://storage.example.test/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    // A billing service of which only the cancellation is used: it ends the subscription, with no refund owed.
    private class CancelOnly : System.Reflection.DispatchProxy
    {
        private IPRODbContext _db = null!;
        private int _agentId;

        public static IBillingService For(IPRODbContext db, int agentId)
        {
            var proxy = Create<IBillingService, CancelOnly>();
            var self = (CancelOnly)(object)proxy;
            self._db = db;
            self._agentId = agentId;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(IBillingService.CancelSubscriptionAsync))
                throw new NotSupportedException($"{method?.Name} is not part of this test");
            return CancelAsync();
        }

        private async Task<bool> CancelAsync()
        {
            await _db.Billings.Where(b => b.AgentUserId == _agentId)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.Status, BillingStatus.Cancelled).SetProperty(b => b.CancelledAt, DateTime.UtcNow));
            return true;
        }
    }
}
