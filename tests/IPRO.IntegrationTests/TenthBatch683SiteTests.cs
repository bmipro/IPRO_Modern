using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: the tenth batch, the public site, the platform and the data.
//   W10-02          a team member of a lapsed account was sent round and round between Billing and the Dashboard
//   W10-03          the server's version was asked of the server for every request
//   DAT-3           text typed into a search box as "q" went to the monitoring logs
//   U01-04          iPro's own Clients export lost ten columns when it was imported again
//   D03-05, D03-06, W06-08   nine columns that are read by had no index in a database made by the start-up steps
//   D01-03          (the SuperAdmin half) files whose check failed are named on the audit line and the screen
//   691             the payment webhooks have a size, and a body that is not JSON is answered 400
// Tested beside the cases they extend: W07-04 in PublicForms578Tests and OwnWebsite646Tests, W07-07 in
// AnnouncementBar528Tests, S01-09 in SweepFixes641Tests, U01-01 in ShortAddress553Tests, D01-03 (the eraser) in
// BlobReferenceGuardTests.
public class TenthBatch683SiteTests
{
    // ---------------------------------------------------------------- W10-02

    // 683 (W10-02): the gate sent every limited session to /Billing. A team member may not open Billing (the
    // owner-only rule sends them to the Dashboard) and the Dashboard is gated, so the two rules sent a lapsed
    // account's staff round until the browser gave up. They land on a page both rules leave open.
    [Fact]
    public void A_team_member_of_a_lapsed_account_lands_on_a_page_both_rules_leave_open()
    {
        var landing = BillingGatePaths.GatedLanding(teamMember: true);
        Assert.Equal(BillingGatePaths.TeamMemberLanding, landing);
        Assert.StartsWith("/portal/", landing);
        var seen = landing["/portal".Length..];   // the path as the gate sees it
        Assert.False(OwnerOnlyAreas.IsOwnerOnly(seen), "the landing page is owner-only: the team member is sent on again");
        Assert.StartsWith("/Account/Profile", seen);

        // The owner still goes to Billing, which is exactly the page a team member is turned away from.
        Assert.Equal("/Billing", BillingGatePaths.GatedLanding(teamMember: false));
        Assert.True(OwnerOnlyAreas.IsOwnerOnly(BillingGatePaths.GatedLanding(teamMember: false)));
        Assert.Contains("Only the account owner can renew it", BillingGatePaths.TeamMemberNotice);

        // X06-01: the gate is now run by Batch33ATests; these lines keep its wording in PortalAccessGate.cs.
        var program = Read(@"src\IPRO.Web\Infrastructure\PortalAccessGate.cs");
        Assert.Contains("context.Response.Redirect(IPRO.Web.Infrastructure.BillingGatePaths.GatedLanding(isTeamMemberSession));", program);
        Assert.DoesNotContain("context.Response.Redirect(\"/Billing\");", program);
        Assert.Contains("var canUseOwnAccount = path.StartsWith(\"/Account/Profile\", StringComparison.OrdinalIgnoreCase)", program);
        Assert.Contains("notices[\"Error\"] = IPRO.Web.Infrastructure.BillingGatePaths.TeamMemberNotice;", program);
        // The notice is drawn by the portal layout, so the landing page must be one that uses it.
        Assert.DoesNotContain("Layout = null", Read(@"src\IPRO.Web\Views\Account\Profile.cshtml"));
    }

    // ---------------------------------------------------------------- W10-03

    // 683 (W10-03): ServerVersion.AutoDetect stood inside the AddDbContext lambda of both apps, which runs for
    // every request scope, and it opens a connection of its own to ask. The version is one constant now.
    [Fact]
    public void Neither_app_asks_the_server_for_its_version_and_the_constant_is_the_one_the_tests_use()
    {
        foreach (var app in new[] { "IPRO.Web", "IPRO.Admin" })
        {
            var program = Read($@"src\{app}\Program.cs");
            Assert.DoesNotContain("AutoDetect(", program);
            Assert.Contains("o.UseMySql(connStr, IPRO.DataAccess.MySqlVersions.Assumed)", program);
        }
        Assert.Contains("optionsBuilder.UseMySql(connectionString, MySqlVersions.Assumed);", Read(@"src\IPRO.DataAccess\IPRODbContextFactory.cs"));

        // 8.0.36: above every threshold Pomelo compares with, and never higher than the oldest server in use.
        Assert.IsType<MySqlServerVersion>(MySqlVersions.Assumed);
        Assert.Equal(new Version(8, 0, 36), MySqlVersions.Assumed.Version);
    }

    // ---------------------------------------------------------------- DAT-3

    // 683 (DAT-3): "q" is the name the client picker, Email Activity and SuperAdmin's Referrals and Revenue
    // search under, in a GET address. It was not in the list, so a typed client name or email was logged.
    [Fact]
    public void Text_searched_for_as_q_is_kept_out_of_the_monitoring_logs_in_both_apps()
    {
        Assert.Contains("q", SensitiveTelemetry.SensitiveQueryParams);

        var portal = new RequestTelemetry { Url = new Uri("https://app.example.test/portal/EmailActivity?type=all&q=alice%40example.com&page=2") };
        new IPRO.Web.Infrastructure.SensitiveDataTelemetryInitializer().Initialize(portal);
        Assert.DoesNotContain("alice", portal.Url.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("q=REDACTED", portal.Url.ToString());
        Assert.Contains("type=all", portal.Url.ToString());
        Assert.Contains("page=2", portal.Url.ToString());

        var admin = new RequestTelemetry { Url = new Uri("https://admin.example.test/Referrals?q=Alice+Smith&stage=paid") };
        new IPRO.Admin.Infrastructure.SensitiveDataTelemetryInitializer().Initialize(admin);
        Assert.DoesNotContain("Alice", admin.Url.ToString());
        Assert.DoesNotContain("Smith", admin.Url.ToString());
        Assert.Contains("stage=paid", admin.Url.ToString());

        // The same address inside a log line or an outgoing call, first in the query or later in it.
        Assert.Equal("GET /portal/Campaigns/ClientOptions/5?q=REDACTED", SensitiveTelemetry.ScrubText("GET /portal/Campaigns/ClientOptions/5?q=Alice"));
        Assert.Equal("/Reports/Revenue?from=2026-11-01&q=REDACTED&page=3", SensitiveTelemetry.ScrubText("/Reports/Revenue?from=2026-11-01&q=jane@example.test&page=3"));
        // Only the name itself: one that merely ends in q is left alone.
        Assert.Equal("/x?faq=1&seq=2", SensitiveTelemetry.ScrubText("/x?faq=1&seq=2"));
    }

    // ---------------------------------------------------------------- U01-04

    // 683 (U01-04): the export writes its headers without spaces (DateOfBirth, CellPhone, UnitNumber...), the
    // import asked for "Date of Birth", "Cell Phone", "Unit Number" and compared exactly: ten columns of iPro's own
    // export came back empty, and the import said "Import complete".
    [Fact]
    public async Task The_clients_export_comes_back_whole_when_it_is_imported_again()
    {
        var original = new Client
        {
            AgentUserId = 3, FirstName = "Renee", LastName = "Cote", DateOfBirth = new DateTime(1980, 2, 29),
            CompanyName = "Cote & Daughters Ltd", Email = "renee@example.test", Email2 = "renee.home@example.test",
            Phone = "416-555-0101", HomePhone2 = "416-555-0102", BusinessPhone = "416-555-0103", BusinessPhone2 = "416-555-0104",
            CellPhone = "416-555-0105", CellPhone2 = "416-555-0106", Fax = "416-555-0107", Fax2 = "416-555-0108",
            Address = "12 Main Street, 4th floor", UnitNumber = "Suite 400", City = "Buffalo", Province = "New York",
            PostalCode = "14201", Country = "United States"
        };
        var importer = new ContactImporter(NullLogger<ContactImporter>.Instance);

        var file = importer.ExportToCsvAsync(new[] { original });
        var result = await importer.ImportCsvAsync(new MemoryStream(file), 7);

        Assert.Equal((1, 0, 0), (result.Imported, result.Skipped, result.Errors));
        var back = Assert.Single(result.Clients);
        Assert.Equal(7, back.AgentUserId);
        Assert.Equal(Fields(original), Fields(back));
    }

    // 683 (U01-04): and a column is found whatever its capitals, spaces, dashes or underscores, as another
    // program's export writes them.
    [Fact]
    public async Task A_column_is_found_whatever_its_capitals_spaces_dashes_or_underscores()
    {
        Assert.Equal("dateofbirth", ContactImporter.HeaderKey("Date of Birth"));
        Assert.Equal("dateofbirth", ContactImporter.HeaderKey("DateOfBirth"));
        Assert.Equal("dateofbirth", ContactImporter.HeaderKey("date_of_birth"));
        Assert.Equal("dateofbirth", ContactImporter.HeaderKey(" DATE-OF-BIRTH "));
        Assert.Equal(string.Empty, ContactImporter.HeaderKey(null));

        var text = "first_name,LAST NAME,date-of-birth,company_name,e-mail address,cell_phone,UNIT NUMBER,postal_code\r\n" +
                   "Pat,Lee,1975-12-01,Lee Co,pat@example.test,416-555-0199,Unit 2,K1A 0B1\r\n";
        var result = await new ContactImporter(NullLogger<ContactImporter>.Instance).ImportCsvAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), 7);

        Assert.Equal((1, 0, 0), (result.Imported, result.Skipped, result.Errors));
        var pat = Assert.Single(result.Clients);
        Assert.Equal(("Pat", "Lee", "Lee Co", "pat@example.test", "416-555-0199", "Unit 2", "K1A 0B1"),
            (pat.FirstName, pat.LastName, pat.CompanyName, pat.Email, pat.CellPhone, pat.UnitNumber, pat.PostalCode));
        Assert.Equal(new DateTime(1975, 12, 1), pat.DateOfBirth);
    }

    // Every column the export writes for a client, by name, so a failure says which one was lost.
    private static string[] Fields(Client c) => new[]
    {
        "FirstName=" + c.FirstName, "LastName=" + c.LastName, "DateOfBirth=" + c.DateOfBirth?.ToString("yyyy-MM-dd"),
        "CompanyName=" + c.CompanyName, "Email=" + c.Email, "Email2=" + c.Email2,
        "Phone=" + c.Phone, "HomePhone2=" + c.HomePhone2, "BusinessPhone=" + c.BusinessPhone, "BusinessPhone2=" + c.BusinessPhone2,
        "CellPhone=" + c.CellPhone, "CellPhone2=" + c.CellPhone2, "Fax=" + c.Fax, "Fax2=" + c.Fax2,
        "Address=" + c.Address, "UnitNumber=" + c.UnitNumber, "City=" + c.City, "Province=" + c.Province,
        "PostalCode=" + c.PostalCode, "Country=" + c.Country
    };

    // ---------------------------------------------------------------- D03-05, D03-06, W06-08 (the nine indexes)

    // The table and the column each new index is on; every one is named IX_<Table>_<Column>, as EF names it.
    private static readonly (string Table, string Column)[] NewIndexes =
    {
        ("ClientInvoiceLineItems", "ClientInvoiceId"),                   // D03-06
        ("RecurringInvoiceLineItems", "RecurringInvoiceScheduleId"),     // D03-06
        ("ClientInvoices", "ClientId"),                                  // D03-06
        ("PortalMessages", "ClientId"),                                  // D03-06
        ("PortalAppointmentRequests", "ClientId"),                       // D03-06
        ("SupportTicketMessages", "SupportTicketId"),                    // D03-06
        ("Clients", "PortalInviteToken"),                                // D03-05
        ("DidYouKnowEmailQueueItems", "ClientId"),                       // W06-08
        ("DidYouKnowEmailQueueItems", "ArticleId"),                      // W06-08
    };

    private static string IndexName(string table, string column) => $"IX_{table}_{column}";

    // 683 (D03-05, D03-06, W06-08): production's tables come from the CREATE TABLE texts of the start-up steps,
    // with a primary key and no foreign key, so these columns had no index there: an invoice's lines, a client's
    // portal messages, a ticket's thread and the activation token were each found by reading every adviser's rows.
    [Fact]
    public async Task The_nine_columns_rows_are_found_by_get_their_index_at_start_up_once_however_often_it_runs()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        // The model: the token has its column's length (a text column cannot take the index) and its index.
        var client = db.Model.FindEntityType(typeof(Client))!;
        Assert.Equal(80, client.FindProperty(nameof(Client.PortalInviteToken))!.GetMaxLength());
        Assert.Contains(client.GetIndexes(), i => i.Properties.Count == 1 && i.Properties[0].Name == nameof(Client.PortalInviteToken));

        // A database made from the model has all nine under these names, so the steps do nothing there...
        foreach (var (table, column) in NewIndexes)
            Assert.Contains(IndexName(table, column), await IndexesOnAsync(db, table, column), StringComparer.OrdinalIgnoreCase);

        // ...and production's, which has neither the foreign keys nor the indexes, gets them at start-up.
        foreach (var (table, column) in NewIndexes)
        {
            await DropKeyAndIndexAsync(db, table, column);
            Assert.DoesNotContain(IndexName(table, column), await IndexesOnAsync(db, table, column), StringComparer.OrdinalIgnoreCase);
        }
        // One table as a database that never had it gets it: made by the step's own CREATE TABLE text.
        await db.Database.ExecuteSqlRawAsync("DROP TABLE `SupportTicketMessages`");

        for (var start = 1; start <= 2; start++)
        {
            await StartupSchemaRepair.EnsureClientInvoiceSchemaAsync(db);
            await StartupSchemaRepair.EnsureClientPortalSchemaAsync(db);
            await StartupSchemaRepair.EnsureSupportTicketSchemaAsync(db);
            await StartupSchemaRepair.EnsureDidYouKnowEmailQueueSchemaAsync(db);

            foreach (var (table, column) in NewIndexes)
            {
                var name = IndexName(table, column);
                var found = (await IndexesOnAsync(db, table, column)).Count(i => string.Equals(i, name, StringComparison.OrdinalIgnoreCase));
                Assert.True(found == 1, $"start {start}: {name} is on {table}.{column} {found} time(s)");
            }
        }
    }

    // 683 (D03-05): a long-lived database may hold the token as a text column, which cannot take a plain index
    // (MySQL's error 1170). The step passes over it and the app starts; it used to be an error no step caught.
    [Fact]
    public async Task A_token_column_that_is_a_text_type_is_passed_over_and_the_start_goes_on()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await DropKeyAndIndexAsync(db, "Clients", "PortalInviteToken");
        await DropKeyAndIndexAsync(db, "PortalMessages", "ClientId");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE `Clients` MODIFY COLUMN `PortalInviteToken` longtext CHARACTER SET utf8mb4 NULL");

        await StartupSchemaRepair.EnsureClientPortalSchemaAsync(db);
        await StartupSchemaRepair.EnsureClientPortalSchemaAsync(db);

        Assert.Empty(await IndexesOnAsync(db, "Clients", "PortalInviteToken"));
        Assert.Contains("IX_PortalMessages_ClientId", await IndexesOnAsync(db, "PortalMessages", "ClientId"), StringComparer.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- D03-07 (the adviser indexes, eleventh batch)

    // 683 (D03-07): fifteen tables that are read BY ADVISER (a list page, a public page, the hourly billing job)
    // had no index that starts with the adviser in a database made by the start-up steps, and the index the model
    // has always declared on AgentDomains was created by nothing. A database made from the model (this one) has
    // all sixteen, under the names the step uses, so the step does nothing there; taken back to production's
    // shape, it gets each of them once, however often the app starts. Indexes only: no foreign key is added.
    [Fact]
    public async Task The_tables_read_by_adviser_get_their_adviser_index_at_start_up_once_however_often_it_runs()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        const string adviser = "AgentUserId";
        const string domains = "AgentDomains";
        const string domainsIndex = "IX_AgentDomains_AgentUserId_IsPrimary";
        var tables = StartupSchemaRepair.AdviserIndexedTables;
        Assert.Equal(15, tables.Length);
        Assert.Equal(15, tables.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var table in new[] { "Articles", "ClientCategories", "OperateLogs", "AgentDocuments", "TestimonialSubmissions", "Invoices" })
            Assert.Contains(table, tables);   // the six that matter first

        // The model: sixteen names, as EF gives them.
        foreach (var table in tables)
            Assert.Contains(IndexName(table, adviser), await IndexesOnAsync(db, table, adviser), StringComparer.OrdinalIgnoreCase);
        Assert.Contains(domainsIndex, await IndexesOnAsync(db, domains, adviser), StringComparer.OrdinalIgnoreCase);
        Assert.Contains(domainsIndex, await IndexesOnAsync(db, domains, "IsPrimary"), StringComparer.OrdinalIgnoreCase);

        // Production's shape: the CREATE TABLE texts give these columns no foreign key and no index.
        foreach (var table in tables)
        {
            await DropKeyAndIndexAsync(db, table, adviser);
            Assert.DoesNotContain(IndexName(table, adviser), await IndexesOnAsync(db, table, adviser), StringComparer.OrdinalIgnoreCase);
        }
        await DropKeyAndIndexAsync(db, domains, adviser);   // its foreign key; the index has another name
        await db.Database.ExecuteSqlRawAsync($"ALTER TABLE `{domains}` DROP INDEX `{domainsIndex}`");
        Assert.DoesNotContain(domainsIndex, await IndexesOnAsync(db, domains, adviser), StringComparer.OrdinalIgnoreCase);

        for (var start = 1; start <= 2; start++)
        {
            await StartupSchemaRepair.EnsureAdviserIndexesAsync(db);

            foreach (var table in tables)
            {
                var name = IndexName(table, adviser);
                var found = (await IndexesOnAsync(db, table, adviser)).Count(i => string.Equals(i, name, StringComparison.OrdinalIgnoreCase));
                Assert.True(found == 1, $"start {start}: {name} is on {table}.{adviser} {found} time(s)");
                Assert.Equal(0, await ForeignKeysOnAsync(db, table, adviser));
            }
            // The domains' index: adviser first, then the primary flag, one index of two columns.
            Assert.Single(await IndexesOnAsync(db, domains, adviser), i => string.Equals(i, domainsIndex, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(new[] { adviser, "IsPrimary" }, await db.Database.SqlQueryRaw<string>(
                "SELECT COLUMN_NAME AS `Value` FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = {0} AND INDEX_NAME = {1} ORDER BY SEQ_IN_INDEX",
                domains, domainsIndex).ToListAsync());
            Assert.Equal(0, await ForeignKeysOnAsync(db, domains, adviser));
        }

        // The app's own start runs it: the step that makes the invoice tables calls it.
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE `Articles` DROP INDEX `IX_Articles_AgentUserId`");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE `Invoices` DROP INDEX `IX_Invoices_AgentUserId`");
        await StartupSchemaRepair.EnsureClientInvoiceSchemaAsync(db);
        Assert.Single(await IndexesOnAsync(db, "Articles", adviser), i => string.Equals(i, "IX_Articles_AgentUserId", StringComparison.OrdinalIgnoreCase));
        Assert.Single(await IndexesOnAsync(db, "Invoices", adviser), i => string.Equals(i, "IX_Invoices_AgentUserId", StringComparison.OrdinalIgnoreCase));
        // An invoice outlives its adviser: its table must never get a key to the adviser's row.
        Assert.Equal(0, await ForeignKeysOnAsync(db, "Invoices", adviser));
    }

    private static async Task<int> ForeignKeysOnAsync(IPRODbContext db, string table, string column) =>
        (await db.Database.SqlQueryRaw<string>(
            "SELECT CONSTRAINT_NAME AS `Value` FROM information_schema.KEY_COLUMN_USAGE WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = {0} AND COLUMN_NAME = {1} AND REFERENCED_TABLE_NAME IS NOT NULL",
            table, column).ToListAsync()).Count;

    private static async Task<List<string>> IndexesOnAsync(IPRODbContext db, string table, string column) =>
        await db.Database.SqlQueryRaw<string>(
            "SELECT INDEX_NAME AS `Value` FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = {0} AND COLUMN_NAME = {1}",
            table, column).ToListAsync();

    // Takes a column back to what production's CREATE TABLE text gives it: no foreign key, no index of its own.
    private static async Task DropKeyAndIndexAsync(IPRODbContext db, string table, string column)
    {
        var foreignKeys = await db.Database.SqlQueryRaw<string>(
            "SELECT CONSTRAINT_NAME AS `Value` FROM information_schema.KEY_COLUMN_USAGE WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = {0} AND COLUMN_NAME = {1} AND REFERENCED_TABLE_NAME IS NOT NULL",
            table, column).ToListAsync();
        foreach (var key in foreignKeys)
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE `{table}` DROP FOREIGN KEY `{key}`");
        var name = IndexName(table, column);
        if ((await IndexesOnAsync(db, table, column)).Contains(name, StringComparer.OrdinalIgnoreCase))
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE `{table}` DROP INDEX `{name}`");
    }

    // ---------------------------------------------------------------- D01-03 (SuperAdmin's note)

    // 683 (D01-03): the eraser's half is run in BlobReferenceGuardTests. SuperAdmin's delete cannot be made to
    // fail a check from a test, so its half is pinned: the files left behind are logged at Warning (Information
    // is not kept in production) and counted on the audit line and on the screen.
    [Fact]
    public void SuperAdmin_names_the_files_whose_check_failed_in_the_log_the_audit_line_and_on_the_screen()
    {
        var controller = Read(@"src\IPRO.Admin\Controllers\AgentsController.cs");
        Assert.Contains("if (report.BlobsNotChecked.Count > 0)", controller);
        Assert.Contains("_logger.LogWarning(\"Agent {AgentId} deleted; {Count} file(s) could not be checked", controller);
        Assert.Contains("file(s) could not be checked and were left in storage; they are listed in the log.", controller);
        Assert.Contains("still references them.{notCheckedNote} {financialNote}", controller);   // the audit line
        Assert.Contains("{financialNote}{notCheckedNote}", controller);                           // the screen
    }

    // ---------------------------------------------------------------- 691 (the payment webhooks)

    // 691: Stripe's and PayPal's webhooks are open to anyone and read the whole body before they can check who
    // sent it; with no size of their own the server's general 30 MB applied.
    [Fact]
    public void Both_payment_webhooks_have_a_size_of_their_own()
    {
        Assert.Equal(1_000_000, WebhookBodies.MostBytes);
        foreach (var action in new[]
                 {
                     typeof(PaymentsWebhookController).GetMethod(nameof(PaymentsWebhookController.Stripe))!,
                     typeof(BillingController).GetMethod(nameof(BillingController.Webhook))!
                 })
        {
            var limit = Assert.Single(action.GetCustomAttributesData(), a => a.AttributeType == typeof(RequestSizeLimitAttribute));
            Assert.Equal((long)WebhookBodies.MostBytes, Assert.IsType<long>(limit.ConstructorArguments[0].Value));
        }
    }

    // 691: a body that is not JSON, or is JSON but not an object, was a server error (500 and a stack trace in
    // the log) for anything a stranger posted. It is the sender's mistake: 400, before anything else is asked.
    [Theory]
    [InlineData("not json")]
    [InlineData("{\"event_type\":")]
    [InlineData("[1]")]
    [InlineData("\"PAYMENT.SALE.COMPLETED\"")]
    [InlineData("   ")]
    public async Task The_PayPal_webhook_answers_400_to_a_body_that_is_not_a_JSON_object(string body)
    {
        // No billing service, no database: a body like this must be refused before either is needed.
        var controller = new BillingController(null!, null!, new ConfigurationBuilder().Build(), null!, null!, NullLogger<BillingController>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        controller.ControllerContext = new ControllerContext { HttpContext = context };

        Assert.IsType<BadRequestResult>(await controller.Webhook());
    }

    // 691: a Stripe notice always carries its signature header. Without one there is nothing to check the body
    // against, so it is refused before the body is read at all.
    [Fact]
    public async Task The_Stripe_webhook_refuses_a_notice_without_its_signature_before_reading_the_body()
    {
        var controller = new PaymentsWebhookController(null!, Options.Create(new StripeSettings { WebhookSecret = "whsec_test_691" }), NullLogger<PaymentsWebhookController>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        var body = new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":\"evt_691\",\"type\":\"checkout.session.completed\"}"));
        context.Request.Body = body;
        controller.ControllerContext = new ControllerContext { HttpContext = context };

        Assert.IsType<BadRequestResult>(await controller.Stripe());
        Assert.True(body.CanRead, "the body was read to its end and closed");
        Assert.Equal(0, body.Position);
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
