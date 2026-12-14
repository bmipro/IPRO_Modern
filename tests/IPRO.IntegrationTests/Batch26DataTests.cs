using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Scheduler;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using AdminAgentsController = IPRO.Admin.Controllers.AgentsController;
using EBilling = IPRO.Entities.Billing;
using H = IPRO.IntegrationTests.SiteHandoverReturn572Tests;
using MemoryBlob = IPRO.IntegrationTests.BuilderImport571Tests.MemoryBlob;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 26, group A: the database and data access.
//   D02-12        SuperAdmin's adviser page read every activity entry and every invoice of the adviser, tracked, to
//                 show 20, 25 and 10; it now reads the rows it shows
//   D03-12        the model still cascades a delete into the ledger: a guard that no code removes those rows by EF
//                 (Remove, RemoveRange or ExecuteDelete on the four sets)
//   D03-13        the model snapshot is stale: a guard that no new EF migration is added
//   TODO 738 (3)  the nightly builder-copy job's SELECT read the long columns of every dropped row
//   TODO 738 (7)  package and subscription rows read whole for a Support account (decision 52)
//   TODO 738 (9)  StartupSchemaRepair.EnsureDecimalColumnScaleAsync, called by nothing, is gone (and BannerSlide.cs)
//   TODO 738 (16) the NavV2 starter step took the Generic set's Testimonials page as its own mark
// (TODO 738 (5), the failed look that took a binding back, is in ShortAddress553Tests.)
// Every id, name and amount is invented.
public class Batch26DataTests
{
    private const string Template = "{\"pages\":[{\"slug\":\"home\",\"title\":\"A whole site, kept as text\"}]}";
    private const string Images = "[{\"Ref\":\"assets/a.png\",\"Url\":\"https://blob.example.test/website-media/a.png\",\"MediaAssetId\":0,\"Created\":false,\"Sha256\":\"sha-a\",\"Bytes\":16}]";
    private const string PlanId = "P-B26MONTHLY0001";

    // ---------------------------------------------------------------- D02-12: the adviser page in SuperAdmin

    [Fact]
    public async Task The_adviser_page_shows_the_newest_entries_and_invoices_and_keeps_none_of_them_tracked()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedHistoryAsync(testDb, BillingStatus.Cancelled, invoicesPaid: true);

        await using (var db = testDb.CreateContext())
        {
            var owner = Admin(db, SuperAdmin());
            Assert.IsType<ViewResult>(await owner.Details(seed.AgentId));

            // The newest 20 of all 60 entries, newest first: billing 30, ordinary 30, billing 29, ...
            var logs = Assert.IsAssignableFrom<IEnumerable<OperateLog>>(owner.ViewData["Logs"]).Select(l => l.Description).ToArray();
            Assert.Equal(Enumerable.Range(0, 10).SelectMany(i => new[] { $"billing {30 - i:00}", $"ordinary {30 - i:00}" }).ToArray(), logs);
            // The newest 25 of the 30 billing entries.
            var billingLogs = Assert.IsAssignableFrom<IEnumerable<OperateLog>>(owner.ViewData["BillingLogs"]).Select(l => l.Description).ToArray();
            Assert.Equal(Enumerable.Range(0, 25).Select(i => $"billing {30 - i:00}").ToArray(), billingLogs);
            // The newest 10 of the 12 invoices.
            var invoices = Assert.IsAssignableFrom<IEnumerable<Invoice>>(owner.ViewData["Invoices"]).Select(i => i.InvoiceNumber).ToArray();
            Assert.Equal(Enumerable.Range(0, 10).Select(i => $"B26-INV-{12 - i:00}").ToArray(), invoices);

            // None of them is held by the request's context: they were read to be shown, not to be changed.
            Assert.Empty(db.ChangeTracker.Entries<OperateLog>());
            Assert.Empty(db.ChangeTracker.Entries<Invoice>());
        }

        // A Support account: the newest 20 entries that are not billing ones, and none tracked either.
        await using (var db = testDb.CreateContext())
        {
            var support = Admin(db, Support());
            Assert.IsType<ViewResult>(await support.Details(seed.AgentId));
            var logs = Assert.IsAssignableFrom<IEnumerable<OperateLog>>(support.ViewData["Logs"]).Select(l => l.Description).ToArray();
            Assert.Equal(Enumerable.Range(0, 20).Select(i => $"ordinary {30 - i:00}").ToArray(), logs);
            Assert.Empty(Assert.IsAssignableFrom<IEnumerable<OperateLog>>(support.ViewData["BillingLogs"]));
            Assert.Empty(Assert.IsAssignableFrom<IEnumerable<Invoice>>(support.ViewData["Invoices"]));
            Assert.Empty(db.ChangeTracker.Entries<OperateLog>());
            Assert.Empty(db.ChangeTracker.Entries<Invoice>());
        }
    }

    // The page's Status column reads the invoice's subscription ("Failed" or "Unpaid" for one that is not paid). The
    // subscription used to reach the invoice only because both were tracked by one context; it is now read with it.
    [Fact]
    public async Task An_unpaid_invoice_on_the_adviser_page_still_carries_its_subscription()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedHistoryAsync(testDb, BillingStatus.Failed, invoicesPaid: false);

        await using var db = testDb.CreateContext();
        var owner = Admin(db, SuperAdmin());
        Assert.IsType<ViewResult>(await owner.Details(seed.AgentId));

        var invoices = Assert.IsAssignableFrom<IEnumerable<Invoice>>(owner.ViewData["Invoices"]).ToList();
        Assert.Equal(10, invoices.Count);
        Assert.All(invoices, i => Assert.Equal(BillingStatus.Failed, i.Billing?.Status));
        Assert.Contains("inv.Billing?.Status == IPRO.Entities.BillingStatus.Failed", Lock583.Read(@"src\IPRO.Admin\Views\Agents\Details.cshtml"));
    }

    // Review A-1: production has no foreign key from Invoices to Billings (FinancialLedgerSchemaGuard drops it), so an
    // invoice can name a subscription row that is not there. It was always listed; a join to the subscription would
    // leave it out without a word. The test database keeps the foreign key, so the invoice is pointed at a missing
    // subscription with the key checks off for that one statement.
    [Fact]
    public async Task An_invoice_whose_subscription_row_is_missing_is_still_listed_on_the_adviser_page()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedHistoryAsync(testDb, BillingStatus.Cancelled, invoicesPaid: true);
        await using (var db = testDb.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                "SET FOREIGN_KEY_CHECKS = 0; UPDATE `Invoices` SET `BillingId` = 2000000000 WHERE `InvoiceNumber` = 'B26-INV-12'; SET FOREIGN_KEY_CHECKS = 1;");
            Assert.Equal(1, await db.Invoices.CountAsync(i => i.BillingId == 2000000000));
        }

        await using var read = testDb.CreateContext();
        var owner = Admin(read, SuperAdmin());
        Assert.IsType<ViewResult>(await owner.Details(seed.AgentId));

        var invoices = Assert.IsAssignableFrom<IEnumerable<Invoice>>(owner.ViewData["Invoices"]).ToList();
        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"B26-INV-{12 - i:00}").ToArray(), invoices.Select(i => i.InvoiceNumber).ToArray());
        Assert.Null(invoices[0].Billing);                        // the newest one: listed, with no subscription
        Assert.All(invoices.Skip(1), i => Assert.Equal(BillingStatus.Cancelled, i.Billing?.Status));
    }

    // ---------------------------------------------------------------- TODO 738 (7): decision 52, nothing read whole

    [Fact]
    public async Task For_a_Support_account_the_adviser_page_reads_package_names_and_no_price_or_plan_id()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedHistoryAsync(testDb, BillingStatus.Cancelled, invoicesPaid: true);

        await using (var db = testDb.CreateContext())
        {
            var support = Admin(db, Support());
            Assert.IsType<ViewResult>(await support.Details(seed.AgentId));
            var lookup = Assert.IsAssignableFrom<IDictionary<int, BillingRule>>(support.ViewData["PackageLookup"]);
            var package = lookup[seed.RuleId];
            Assert.Equal(seed.PackageName, package.PackageName);   // what the Profile card shows
            Assert.Equal((0m, 0m, string.Empty, string.Empty), (package.MonthlyPrice, package.AnnualPrice, package.PayPalMonthlyPlanId, package.PayPalAnnualPlanId));
        }

        // A Super Admin's page still gets the whole package (its money panels show the price).
        await using (var db = testDb.CreateContext())
        {
            var owner = Admin(db, SuperAdmin());
            Assert.IsType<ViewResult>(await owner.Details(seed.AgentId));
            var package = Assert.IsAssignableFrom<IDictionary<int, BillingRule>>(owner.ViewData["PackageLookup"])[seed.RuleId];
            Assert.Equal((seed.PackageName, 40m, PlanId), (package.PackageName, package.MonthlyPrice, package.PayPalMonthlyPlanId));
        }
    }

    [Fact]
    public async Task The_adviser_list_reads_package_names_only()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedHistoryAsync(testDb, BillingStatus.Cancelled, invoicesPaid: true);

        await using var db = testDb.CreateContext();
        var support = Admin(db, Support());
        Assert.IsType<ViewResult>(await support.Index(null, null));

        var names = Assert.IsType<Dictionary<int, string>>(support.ViewData["PackageNames"]);
        Assert.Equal(seed.PackageName, names[seed.RuleId]);
        // No package row (prices, PayPal plan ids) was loaded for the list.
        Assert.Empty(db.ChangeTracker.Entries<BillingRule>());
    }

    [Fact]
    public async Task The_billed_package_is_found_from_the_package_id_alone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int silverId, goldId, active, paidThrough, ended, none;
        await using (var db = testDb.CreateContext())
        {
            var silver = new BillingRule { PackageName = "B26 Silver", MonthlyPrice = 40m };
            var gold = new BillingRule { PackageName = "B26 Gold", MonthlyPrice = 80m };
            db.AddRange(silver, gold);
            await db.SaveChangesAsync();
            (silverId, goldId) = (silver.Id, gold.Id);
            var advisers = Enumerable.Range(0, 4).Select(_ => NewAgent(silver.Id)).ToList();
            db.AddRange(advisers);
            await db.SaveChangesAsync();
            (active, paidThrough, ended, none) = (advisers[0].Id, advisers[1].Id, advisers[2].Id, advisers[3].Id);

            var now = DateTime.UtcNow;
            var cancelledAndPaid = NewBilling(paidThrough, gold.Id, BillingStatus.Cancelled, "I-B26BILL0003", now.AddMonths(-2));
            cancelledAndPaid.PaidThroughAt = now.AddDays(9);
            var cancelledAndOver = NewBilling(ended, gold.Id, BillingStatus.Cancelled, "I-B26BILL0004", now.AddMonths(-4));
            cancelledAndOver.PaidThroughAt = now.AddDays(-9);
            db.AddRange(
                // The active subscription decides, whatever a cancelled one beside it says.
                NewBilling(active, gold.Id, BillingStatus.Active, "I-B26BILL0001", now.AddMonths(-1)),
                NewBilling(active, silver.Id, BillingStatus.Cancelled, "I-B26BILL0002", now.AddMonths(-6)),
                cancelledAndPaid, cancelledAndOver);
            await db.SaveChangesAsync();
        }

        await using var read = testDb.CreateContext();
        var controller = Admin(read, Support());
        Assert.Equal<(int, string)?>((goldId, "B26 Gold"), await controller.BilledPackageAsync(active));
        Assert.Equal<(int, string)?>((goldId, "B26 Gold"), await controller.BilledPackageAsync(paidThrough));
        Assert.Null(await controller.BilledPackageAsync(ended));
        Assert.Null(await controller.BilledPackageAsync(none));
        Assert.True(silverId > 0);

        // Both of its subscription queries ask for the package id and nothing else of the row.
        var source = Lock583.Read(@"src\IPRO.Admin\Controllers\AgentsController.cs");
        var from = source.IndexOf("BilledPackageAsync(int agentId)", StringComparison.Ordinal);
        var to = source.IndexOf("if (billing == null) return null;", from, StringComparison.Ordinal);
        Assert.True(from > 0 && to > from, "BilledPackageAsync moved; this pin needs updating");
        var method = source[from..to];
        Assert.Equal(2, Regex.Matches(method, Regex.Escape(".Select(b => new { b.BillingRuleId })\n") + @"\s*\.FirstOrDefaultAsync\(\);").Count);
        Assert.Equal(2, Regex.Matches(method, @"FirstOrDefaultAsync\(").Count);
    }

    // ---------------------------------------------------------------- TODO 738 (3): the nightly builder-copy job

    [Fact]
    public async Task The_nightly_job_walks_past_rows_already_emptied_and_counts_only_the_copies_it_empties()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = (await H.SeedFittingSiteAsync(db, new MemoryBlob())).Site;
        var now = DateTime.UtcNow;
        var old = now.AddDays(-120);

        // More already-emptied old rows than one batch holds, then (with higher ids) two rows that still hold
        // something: a whole copy, and a picture list alone.
        db.AddRange(Enumerable.Range(0, BuilderImportCopyPurgeJob.BatchRows + 5).Select(_ => Dropped(site, old, BuilderImportService.NoTemplate, BuilderImportService.NoImages)));
        await db.SaveChangesAsync();
        var whole = Dropped(site, old, Template, Images);
        db.Add(whole);
        await db.SaveChangesAsync();
        var picturesOnly = Dropped(site, old, BuilderImportService.NoTemplate, Images);
        db.Add(picturesOnly);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.True(whole.Id > BuilderImportCopyPurgeJob.BatchRows);

        var job = new BuilderImportCopyPurgeJob(db, new MemoryBlob(), NullLogger<BuilderImportCopyPurgeJob>.Instance);
        Assert.Equal(2, await job.RunAsync(now, TimeSpan.FromMinutes(2)));
        Assert.Equal(0, await db.WebsiteBuilderImports.CountAsync(i => i.TemplateJson != "" || i.AssetMapJson != "[]"));
        Assert.Equal(BuilderImportCopyPurgeJob.BatchRows + 7, await db.WebsiteBuilderImports.CountAsync());

        // The next night walks the same rows and empties, and counts, none.
        Assert.Equal(0, await job.RunAsync(now, TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public void The_nightly_jobs_SELECT_does_not_read_the_stored_copy_and_its_UPDATE_asks_for_it()
    {
        var job = Lock583.Read(@"src\IPRO.Scheduler\BuilderImportCopyPurgeJob.cs");
        var from = job.IndexOf("var ids = await _db.WebsiteBuilderImports.AsNoTracking()", StringComparison.Ordinal);
        var to = from < 0 ? -1 : job.IndexOf(".ToListAsync();", from, StringComparison.Ordinal);
        var end = to < 0 ? -1 : job.IndexOf(".ExecuteUpdateAsync(", to, StringComparison.Ordinal);
        Assert.True(from > 0 && to > from && end > to, "the job's SELECT and UPDATE moved; this pin needs updating");

        var select = job[from..to];
        Assert.DoesNotContain("TemplateJson", select);
        Assert.DoesNotContain("AssetMapJson", select);
        Assert.Contains("i.Status == WebsiteBuilderImportStatus.Discarded", select);

        var update = job[to..end];
        Assert.Contains("ids.Contains(i.Id) && i.Status == WebsiteBuilderImportStatus.Discarded", update);
        Assert.Contains("(i.TemplateJson != BuilderImportService.NoTemplate || i.AssetMapJson != BuilderImportService.NoImages)", update);
    }

    // ---------------------------------------------------------------- TODO 738 (16): the NavV2 starter step

    [Fact]
    public async Task The_NavV2_step_still_runs_when_only_the_Generic_set_was_seeded_before_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        const string generic = StarterBusinessTypes.Generic;

        // A new database whose first start ran the base set and the Generic set, and not NavV2 (its lock timed out).
        await WebsiteStarterContentSeeder.SeedAsync(db);
        await WebsiteStarterContentSeeder.SeedGenericEditionAsync(db);
        db.ChangeTracker.Clear();
        Assert.Equal(new[] { generic }, await db.WebsiteStarterPages.AsNoTracking().Where(p => p.Slug == "testimonials").Select(p => p.BusinessType).ToArrayAsync());
        Assert.Equal(new[] { WebsiteStarterContentSeeder.BaseStep, WebsiteStarterContentSeeder.GenericStep }, await RecordedStepsAsync(db));
        var pagesBefore = await db.WebsiteStarterPages.CountAsync();

        // The next start.
        await WebsiteStarterContentSeeder.SeedNavV2AdditionsAsync(db);
        db.ChangeTracker.Clear();

        Assert.Equal(new[] { WebsiteStarterContentSeeder.BaseStep, WebsiteStarterContentSeeder.GenericStep, WebsiteStarterContentSeeder.NavV2Step }, await RecordedStepsAsync(db));
        Assert.Equal(pagesBefore + 12, await db.WebsiteStarterPages.CountAsync());
        foreach (var slug in new[] { "testimonials", "free-newsletter", "request-meeting" })
        {
            var types = await db.WebsiteStarterPages.AsNoTracking().Where(p => p.Slug == slug).Select(p => p.BusinessType).ToListAsync();
            Assert.Equal(new[] { "Accountants", "All", generic, "Insurance / Financial", "Mortgage" }.OrderBy(t => t, StringComparer.Ordinal),
                types.OrderBy(t => t, StringComparer.Ordinal));
        }
        var services = await db.WebsiteStarterPages.AsNoTracking().Where(p => p.Slug == "services").ToListAsync();
        Assert.Equal(4, services.Count);
        Assert.All(services, p => Assert.False(p.IsActive));
        // The Generic set is as it was: six pages, all on.
        var genericPages = await db.WebsiteStarterPages.AsNoTracking().Where(p => p.BusinessType == generic).ToListAsync();
        Assert.Equal(6, genericPages.Count);
        Assert.All(genericPages, p => Assert.True(p.IsActive));

        // And a start after that adds nothing.
        await WebsiteStarterContentSeeder.SeedNavV2AdditionsAsync(db);
        Assert.Equal(pagesBefore + 12, await db.WebsiteStarterPages.CountAsync());
    }

    // ---------------------------------------------------------------- D03-12: nothing removes ledger rows by EF

    // The model (and the first migration) still say that deleting an adviser deletes their subscriptions and
    // subscription changes, and deleting a subscription deletes its invoices. Production has no such foreign key
    // (FinancialLedgerSchemaGuard drops them), but EF would do the same from memory: Remove on a tracked adviser or
    // subscription marks the tracked rows under it as deleted too. Today no code removes one of these through EF: an
    // adviser goes by AgentDataEraser's raw SQL, which keeps the ledger. This fails the day someone writes one.
    [Fact]
    public void No_code_removes_an_adviser_a_subscription_an_invoice_or_a_subscription_change_through_EF()
    {
        var removes = new Regex(@"\b(AgentUsers|Billings|Invoices|SubscriptionChanges)\s*\.\s*(Remove|RemoveRange)\s*\("
                                + @"|\bSet<\s*(IPRO\.Entities\.)?(AgentUser|Billing|Invoice|SubscriptionChange)\s*>\s*\(\s*\)\s*\.\s*(Remove|RemoveRange)\s*\(");
        // Review A-5: a set-based delete on one of the four sets too, wherever in the statement it comes (a chain
        // may run over several lines, so the whole statement up to its semicolon is looked at).
        var bulkDeletes = new Regex(@"\b(AgentUsers|Billings|Invoices|SubscriptionChanges)\b[^;]*\.\s*ExecuteDelete(Async)?\s*\(");
        var root = Lock583.RepoRoot();
        var offenders = new List<string>();
        var read = 0;
        foreach (var file in SourceFiles(Path.Combine(root, "src")))
        {
            read++;
            var lines = File.ReadAllLines(file);
            for (var n = 0; n < lines.Length; n++)
            {
                if (removes.IsMatch(lines[n])) offenders.Add($"{Path.GetRelativePath(root, file)}:{n + 1}: {lines[n].Trim()}");
            }
            var text = string.Join("\n", lines);
            foreach (Match match in bulkDeletes.Matches(text))
            {
                offenders.Add($"{Path.GetRelativePath(root, file)}:{text[..match.Index].Count(c => c == '\n') + 1}: ExecuteDelete on {match.Groups[1].Value}");
            }
        }
        Assert.True(read > 300, $"only {read} source files were read; the scan has lost its folder");
        Assert.True(offenders.Count == 0,
            "The model cascades a delete of an adviser or a subscription into the ledger (D03-12). Do not remove these rows through EF; "
            + "an adviser is erased by AgentDataEraser's raw SQL, which keeps invoices and subscriptions:\n" + string.Join("\n", offenders));
    }

    // ---------------------------------------------------------------- D03-13: no new EF migration

    // The snapshot describes 28 entity types of the 128 the model has, and only 15 of the 43 migrations have the
    // designer file EF reads. A new "dotnet ef migrations add" would write a migration that creates about a hundred
    // tables that exist; MigrateAsync runs unwrapped at start-up in both apps, so neither would start.
    [Fact]
    public void No_EF_migration_has_been_added_since_the_schema_moved_to_the_start_up_steps()
    {
        var folder = Path.Combine(Lock583.RepoRoot(), "src", "IPRO.DataAccess", "Migrations");
        var files = Directory.GetFiles(folder, "*.cs").Select(f => Path.GetFileName(f)!).ToList();
        var designers = files.Where(f => f.EndsWith(".Designer.cs", StringComparison.Ordinal)).ToList();
        var migrations = files.Where(f => !f.EndsWith(".Designer.cs", StringComparison.Ordinal) && f != "IPRODbContextModelSnapshot.cs")
            .OrderBy(f => f, StringComparer.Ordinal).ToList();

        Assert.True(designers.Count == 15 && migrations.Count == 43 && migrations[^1] == "20260726220000_AddWebsiteSidebarPositionOverride.cs",
            "The Migrations folder changed (" + designers.Count + " designer files, " + migrations.Count + " migrations, newest " + migrations.LastOrDefault() + "). "
            + "Schema changes go in StartupSchemaRepair as start-up steps. A new EF migration is written against a stale snapshot: "
            + "it would try to create tables that exist, and MigrateAsync would stop both apps at their next start (D03-13).");
        Assert.Contains("IPRODbContextModelSnapshot.cs", files);
    }

    // ---------------------------------------------------------------- TODO 738 (9), D03-15 (first part): dead code

    [Fact]
    public void The_schema_step_nothing_called_and_the_entity_with_no_table_are_gone()
    {
        var root = Lock583.RepoRoot();
        Assert.False(File.Exists(Path.Combine(root, "src", "IPRO.Entities", "BannerSlide.cs")), "BannerSlide.cs still exists");

        var named = new Regex(@"EnsureDecimalColumnScale|\bBannerSlide\b");
        var offenders = SourceFiles(Path.Combine(root, "src"))
            .Where(file => named.IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(root, file))
            .ToList();
        Assert.True(offenders.Count == 0, "these still name EnsureDecimalColumnScaleAsync or the BannerSlide class:\n" + string.Join("\n", offenders));
    }

    // ---------------------------------------------------------------- helpers

    private sealed record HistorySeed(int AgentId, int RuleId, string PackageName);

    private static AgentUser NewAgent(int ruleId) => new()
    {
        UserName = $"b26-{Guid.NewGuid():N}"[..20],
        Email = $"b26-{Guid.NewGuid():N}"[..12] + "@example.test",
        FirstName = "Test",
        LastName = "Adviser",
        DomainName = $"b26-{Guid.NewGuid():N}"[..24],
        PackageId = ruleId,
        IsActive = true,
        CreatedAt = DateTime.UtcNow.AddDays(-400)
    };

    private static EBilling NewBilling(int agentId, int ruleId, BillingStatus status, string subscriptionId, DateTime createdAt) => new()
    {
        AgentUserId = agentId,
        BillingRuleId = ruleId,
        PayPalSubscriptionId = subscriptionId,
        Amount = 40m,
        Status = status,
        Period = BillingPeriod.Monthly,
        StartDate = createdAt,
        CreatedAt = createdAt
    };

    // An adviser with one subscription that is not active, 12 invoices under it, 30 ordinary activity entries and 30
    // billing entries. Entry n of each kind is newer than entry n-1 of either; invoice n is newer than invoice n-1.
    private static async Task<HistorySeed> SeedHistoryAsync(TestDatabase testDb, BillingStatus subscriptionStatus, bool invoicesPaid)
    {
        await using var db = testDb.CreateContext();
        var rule = new BillingRule { PackageName = $"Pk-{Guid.NewGuid():N}"[..20], MonthlyPrice = 40m, AnnualPrice = 400m, PayPalMonthlyPlanId = PlanId, PayPalAnnualPlanId = "P-B26ANNUAL00001" };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = NewAgent(rule.Id);
        db.Add(agent);
        await db.SaveChangesAsync();
        var start = DateTime.UtcNow.AddDays(-380);
        var billing = NewBilling(agent.Id, rule.Id, subscriptionStatus, "I-B26HIST0001", start);
        db.Add(billing);
        await db.SaveChangesAsync();
        for (var n = 1; n <= 12; n++)
        {
            db.Add(new Invoice
            {
                AgentUserId = agent.Id, BillingId = billing.Id, InvoiceNumber = $"B26-INV-{n:00}", SubTotal = 40.00m, TaxAmount = 5.20m,
                TaxRate = 0.13m, TaxRegion = "Ontario HST", Total = 45.20m, Currency = "CAD",
                PayPalTransactionId = invoicesPaid ? $"8SA26001AA0000{n:00}A" : string.Empty,
                IssuedAt = start.AddDays(30 * n), IsPaid = invoicesPaid
            });
        }
        var first = DateTime.UtcNow.AddDays(-5);
        for (var n = 1; n <= 30; n++)
        {
            db.Add(new OperateLog { AgentUserId = agent.Id, Module = "Profile", Action = "Edit", Description = $"ordinary {n:00}", CreatedAt = first.AddMinutes(2 * n) });
            db.Add(new OperateLog { AgentUserId = agent.Id, Module = "Billing", Action = "InvoicePaid", Description = $"billing {n:00}", CreatedAt = first.AddMinutes(2 * n + 1) });
        }
        await db.SaveChangesAsync();
        return new HistorySeed(agent.Id, rule.Id, rule.PackageName);
    }

    // A package dropped long ago, with what is left of its stored copy.
    private static WebsiteBuilderImport Dropped(AgentWebsite site, DateTime closedAt, string templateJson, string assetMapJson) => new()
    {
        AgentUserId = site.AgentUserId, AgentWebsiteId = site.Id, Status = WebsiteBuilderImportStatus.Discarded,
        Source = WebsiteBuilderImportSources.Staff, FileName = "package.zip",
        PackageSha256 = new string('a', 64), TemplateName = "Redesign", Theme = "modern", PageCount = 3, BlockCount = 7,
        TemplateJson = templateJson, AssetMapJson = assetMapJson, UploadedBy = "owner",
        CreatedAt = DateTime.UtcNow.AddDays(-210), ClosedAt = closedAt
    };

    private static async Task<string[]> RecordedStepsAsync(IPRODbContext db) =>
        (await db.SeededItems.AsNoTracking().Where(s => s.Kind == SeedLedger.FixUps).Select(s => s.SeedKey).ToListAsync())
        .Where(k => k.StartsWith("starter-pages.", StringComparison.Ordinal))
        .OrderBy(k => k, StringComparer.Ordinal)
        .ToArray();

    private static ClaimsPrincipal SuperAdmin() =>
        Lock583.User(new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", AdminRoles.SuperAdmin));

    private static ClaimsPrincipal Support() =>
        Lock583.User(new Claim(ClaimTypes.NameIdentifier, "2"), new Claim(ClaimTypes.Name, "helper"), new Claim("Role", AdminRoles.Support));

    // SuperAdmin's Agents controller as Batch25MoneyTests builds it: Details reads the platform's time zone from the
    // request's services; nothing else is needed there.
    private static AdminAgentsController Admin(IPRODbContext db, ClaimsPrincipal user)
    {
        var uow = new UnitOfWork(db);
        var requestServices = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .BuildServiceProvider();
        var http = new DefaultHttpContext { User = user, RequestServices = requestServices };
        return new AdminAgentsController(
            new AgentService(uow, new PasswordHasher<AgentUser>()), new WebsiteService(uow), uow, null!,
            new PasswordHasher<AgentUser>(), NullLogger<AdminAgentsController>.Instance, new AdminAuditLogService(uow), db,
            new ServiceCollection().BuildServiceProvider())
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    // Every C# source file under the folder, build output left out.
    private static IEnumerable<string> SourceFiles(string folder)
    {
        var skip = new[] { Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar,
            Path.DirectorySeparatorChar + "publish" + Path.DirectorySeparatorChar };
        return Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
            .Where(f => !skip.Any(s => f.Contains(s, StringComparison.OrdinalIgnoreCase)));
    }
}
