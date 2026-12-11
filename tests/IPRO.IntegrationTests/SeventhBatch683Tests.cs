using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: a seventh batch of confirmed Medium findings.
//   W01-02  forgot password had no limit per account, and each request killed the link before it
//   W11-03  the email provider's events were matched by message id in five tables with no index on it
//   W04-05  source-text tests stood in for behaviour on the money screens (here: the Billing page drawn,
//           and the billing gate's export rule asked; with it W04-06, the banner that contradicted itself)
// W03-01 (upload, delete, upload emailed the adviser every time) is tested in PortalBatch598Tests, W12-04
// (Resources came back after it was deleted or re-addressed) in ResourcesMenu497Tests, and W04-07 (Mark Paid
// and Void took a document in any state) in EmailAndInvoiceFixes683Tests, beside the cases they extend.
public class SeventhBatch683Tests
{
    // ---------------------------------------------------------------- W01-02

    [Fact]
    public async Task Forgot_password_keeps_a_working_link_and_sends_an_account_one_email_a_minute_and_five_an_hour()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0102", "w0102@example.test");
        var otherId = await Lock583.SeedAgentAsync(testDb, "w0102b", "w0102b@example.test");

        // 683 batch 13 (D03-04): the call gives back the adviser and the token; the row keeps only the token's hash.
        async Task<IPRO.Business.Interfaces.PasswordResetIssued?> AskAsync(string email = "w0102@example.test")
        {
            await using var db = testDb.CreateContext();
            return await new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()).InitiatePasswordResetAsync(email);
        }
        async Task AgeAsync(TimeSpan lastSend, TimeSpan? window = null)
        {
            await using var db = testDb.CreateContext();
            // The times are worked out here, not in the statement: "UTC_TIMESTAMP() - 61" is arithmetic on a number
            // and is not a time at all whenever the minute has just turned.
            DateTime? sentAt = DateTime.UtcNow - lastSend;
            await db.AdviserSendAllowances.Where(a => a.AgentUserId == agentId)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.LastSentAt, sentAt));
            if (window is { } w)
            {
                var startedAt = DateTime.UtcNow - w;
                await db.AdviserSendAllowances.Where(a => a.AgentUserId == agentId)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.WindowStartedAt, startedAt));
            }
        }
        async Task<AgentUser> StoredAsync()
        {
            await using var db = testDb.CreateContext();
            return await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId);
        }

        async Task<bool> OpensAsync(string linkToken)
        {
            await using var db = testDb.CreateContext();
            return await new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()).GetByValidPasswordResetTokenAsync(linkToken) != null;
        }

        var first = await AskAsync();
        Assert.NotNull(first);
        var token = first!.Token;
        Assert.False(string.IsNullOrEmpty(token));
        var storedFirst = (await StoredAsync()).PasswordResetToken;
        Assert.Equal(AccountLinkTokens.Hash(token), storedFirst);

        // Asked again at once (a stranger's script, or an impatient second click): no second email, and the
        // link already in the inbox still works.
        Assert.Null(await AskAsync());
        Assert.Null(await AskAsync("W0102@Example.Test "));
        Assert.Equal(storedFirst, (await StoredAsync()).PasswordResetToken);
        Assert.True(await OpensAsync(token));

        // 683 batch 13 (D03-04): a minute later it is sent again. Only a hash is stored, so the same link cannot
        // be emailed twice: the second email carries a NEW link, good for an hour, and the first one stops.
        await AgeAsync(TimeSpan.FromSeconds(61));
        await using (var db = testDb.CreateContext())
            await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.PasswordResetTokenExpiresAt, DateTime.UtcNow.AddMinutes(5)));
        var second = await AskAsync();
        Assert.NotEqual(token, second!.Token);
        Assert.True(second.Agent.PasswordResetTokenExpiresAt > DateTime.UtcNow.AddMinutes(55));
        Assert.True(await OpensAsync(second.Token));
        Assert.False(await OpensAsync(token));

        // Five in the hour, then no more however far apart they are asked.
        var newest = second.Token;
        for (var i = 3; i <= AgentService.PasswordResetsAnHour; i++)
        {
            await AgeAsync(TimeSpan.FromSeconds(61));
            var next = await AskAsync();
            Assert.NotNull(next);
            newest = next!.Token;
        }
        await AgeAsync(TimeSpan.FromMinutes(10));
        Assert.Null(await AskAsync());
        // The request that was refused changed nothing: the newest email still opens.
        Assert.Equal(AccountLinkTokens.Hash(newest), (await StoredAsync()).PasswordResetToken);
        Assert.True(await OpensAsync(newest));

        // Another account is not affected by this one's count.
        Assert.NotNull(await AskAsync("w0102b@example.test"));
        await using (var db = testDb.CreateContext())
            Assert.Equal(1, await db.AdviserSendAllowances.AsNoTracking().Where(a => a.AgentUserId == otherId).Select(a => a.SentInWindow).SingleAsync());

        // The hour over, it is sent again; and a link that HAS expired is replaced by a new one.
        await AgeAsync(TimeSpan.FromMinutes(61), TimeSpan.FromMinutes(61));
        await using (var db = testDb.CreateContext())
            await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.PasswordResetTokenExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        var fresh = await AskAsync();
        Assert.NotNull(fresh);
        Assert.NotEqual(newest, fresh!.Token);
        Assert.True(await OpensAsync(fresh.Token));
        Assert.False(await OpensAsync(newest));
        await using (var db = testDb.CreateContext())
            Assert.Equal(1, await db.AdviserSendAllowances.AsNoTracking().Where(a => a.AgentUserId == agentId).Select(a => a.SentInWindow).SingleAsync());

        // An address that is no account, and an account that is switched off: nothing, as before.
        Assert.Null(await AskAsync("nobody@example.test"));

        // The account's rows go with the account.
        Assert.Contains("AdviserSendAllowances", AgentDataEraser.CoveredTables);
    }

    [Fact]
    public async Task Requests_at_the_same_moment_send_one_email_and_a_missing_table_does_not_stop_the_email()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0102c", "w0102c@example.test");
        var now = DateTime.UtcNow;

        var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            await using var db = testDb.CreateContext();
            return await AdviserSendAllowances.TryTakeAsync(db, agentId, AdviserSendAllowances.PasswordReset,
                AgentService.PasswordResetAtMostEvery, AgentService.PasswordResetsAnHour, TimeSpan.FromHours(1), now);
        }));
        Assert.Single(answers, taken => taken);

        // A different purpose has its own count.
        await using (var db = testDb.CreateContext())
        {
            Assert.True(await ClientPortalActivity.MayNotifyAsync(db, agentId, now));
            Assert.False(await ClientPortalActivity.MayNotifyAsync(db, agentId, now.AddMinutes(59)));
            Assert.True(await ClientPortalActivity.MayNotifyAsync(db, agentId, now.AddMinutes(60)));
        }

        // The start-up step makes the table, twice over without complaint; without it the email still goes.
        await using (var db = testDb.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE `AdviserSendAllowances`");
            Assert.True(await AdviserSendAllowances.TryTakeAsync(db, agentId, AdviserSendAllowances.PasswordReset,
                AgentService.PasswordResetAtMostEvery, AgentService.PasswordResetsAnHour, TimeSpan.FromHours(1), now));
            await StartupSchemaRepair.EnsureAdviserSendAllowanceSchemaAsync(db);
            await StartupSchemaRepair.EnsureAdviserSendAllowanceSchemaAsync(db);
            Assert.True(await AdviserSendAllowances.TryTakeAsync(db, agentId, AdviserSendAllowances.PasswordReset,
                AgentService.PasswordResetAtMostEvery, AgentService.PasswordResetsAnHour, TimeSpan.FromHours(1), now));
            Assert.False(await AdviserSendAllowances.TryTakeAsync(db, agentId, AdviserSendAllowances.PasswordReset,
                AgentService.PasswordResetAtMostEvery, AgentService.PasswordResetsAnHour, TimeSpan.FromHours(1), now));
        }
        foreach (var program in new[] { @"src\IPRO.Web\Program.cs", @"src\IPRO.Admin\Program.cs" })
        {
            Assert.Contains("StartupSchemaRepair.EnsureAdviserSendAllowanceSchemaAsync(db)", Read(program));
            Assert.Contains("StartupSchemaRepair.EnsureResourcesProvisionedOnceAsync(db)", Read(program));
        }
    }

    // ---------------------------------------------------------------- W11-03

    [Fact]
    public async Task The_five_tables_a_provider_event_is_looked_up_in_have_an_index_on_the_message_id()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        async Task<List<string>> IndexesAsync(string table) =>
            await db.Database.SqlQueryRaw<string>(
                "SELECT INDEX_NAME AS `Value` FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = {0} AND COLUMN_NAME = 'SendGridMessageId'", table).ToListAsync();

        Assert.Equal(new[] { "DripCampaignStepSends", "ECardRecipients", "ELetterRecipients", "PollRecipients", "DidYouKnowEmailQueueItems" }, EmailDeliverySchema.MessageIdTables);
        // A database made from the model has them...
        foreach (var table in EmailDeliverySchema.MessageIdTables)
            Assert.Equal(new[] { $"IX_{table}_SendGridMessageId" }, await IndexesAsync(table));

        // ...and production's, which has the tables without them, gets them at start-up: once, however often it runs.
        foreach (var table in EmailDeliverySchema.MessageIdTables)
            await db.Database.ExecuteSqlRawAsync($"DROP INDEX `IX_{table}_SendGridMessageId` ON `{table}`");
        // One column as a database made long ago might have it: a text column cannot take a plain index.
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE `PollRecipients` MODIFY COLUMN `SendGridMessageId` longtext CHARACTER SET utf8mb4 NOT NULL");
        Assert.Empty(await IndexesAsync("ECardRecipients"));

        await EmailDeliverySchema.EnsureMessageIdIndexesAsync(db);
        await EmailDeliverySchema.EnsureMessageIdIndexesAsync(db);
        Assert.Contains("await EnsureMessageIdIndexesAsync(db);", Read(@"src\IPRO.DataAccess\EmailDeliverySchema.cs"));
        foreach (var table in EmailDeliverySchema.MessageIdTables.Where(t => t != "PollRecipients"))
            Assert.Equal(new[] { $"IX_{table}_SendGridMessageId" }, await IndexesAsync(table));
        Assert.Empty(await IndexesAsync("PollRecipients"));   // passed over, and the step went on

        // The look-up uses it: the plan names the index, where it used to read the whole table.
        await db.Database.OpenConnectionAsync();
        await using var explain = db.Database.GetDbConnection().CreateCommand();
        explain.CommandText = "EXPLAIN SELECT `Id` FROM `ECardRecipients` WHERE `SendGridMessageId` = 'a-message-id'";
        await using var row = await explain.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal("IX_ECardRecipients_SendGridMessageId", Convert.ToString(row["key"]));
    }

    // ---------------------------------------------------------------- W04-05 (and W04-06)

    [Fact]
    public async Task The_billing_page_drawn_says_one_thing_to_a_cancelled_adviser_and_offers_a_limited_one_their_data()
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
        };
        Task<string> DrawAsync(Dictionary<string, object?> data) =>
            PortalScreens637Tests.RenderAsync<object?>("/Views/Billing/Index.cshtml", "/portal/Billing", null, data);

        // Cancelled, still inside the period they paid for: the "you keep Gold until" banner and nothing
        // that contradicts it. Under it the page used to say "Your current package is no longer available".
        var cancelled = Data();
        cancelled["PaidThroughBilling"] = new IPRO.Entities.Billing { Id = 9, BillingRuleId = gold.Id, Status = BillingStatus.Cancelled, PaidThroughAt = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc) };
        var page = await DrawAsync(cancelled);
        Assert.Contains("you keep IPro Gold", page);
        Assert.Contains("December 20, 2026", page);
        Assert.DoesNotContain("no longer available", page);
        Assert.DoesNotContain("No active subscription", page);

        // A subscription whose package is gone still says so.
        var orphan = Data();
        orphan["Subscription"] = new IPRO.Entities.Billing { Id = 10, BillingRuleId = 77, Status = BillingStatus.Active, StartDate = new DateTime(2026, 11, 1) };
        Assert.Contains("Your current package is no longer available.", await DrawAsync(orphan));

        // Nothing at all: the one sentence for that.
        var none = await DrawAsync(Data());
        Assert.Contains("No active subscription.", none);
        Assert.DoesNotContain("no longer available", none);

        // A limited account is offered its three exports, and the gate lets exactly those through.
        var limited = Data();
        limited["IsAccessGated"] = true;
        var gated = await DrawAsync(limited);
        foreach (var path in new[] { "/Clients/ExportCsv", "/ClientInvoices/Export", "/WebsiteLeads/Export" })
        {
            Assert.Contains($"href=\"/portal{path}\"", gated);
            Assert.True(BillingGatePaths.IsOwnDataExport(path));
            Assert.True(BillingGatePaths.IsOwnDataExport(path.ToLowerInvariant()));
        }
        foreach (var path in new[] { "/ClientInvoices/ExportQuickBooks", "/Clients/ExportCsv/1", "/Clients", "/ClientInvoices", "/WebsiteLeads/Export2", "", null })
            Assert.False(BillingGatePaths.IsOwnDataExport(path));
        var program = Read(@"src\IPRO.Web\Infrastructure\PortalAccessGate.cs");   // X06-01
        Assert.Contains("var canExportOwnData = IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataExport(path);", program);
        Assert.Contains("&& !canExportOwnData)", program);
    }

    // ---------------------------------------------------------------- 687 (found on staging while W04-07 was looked at)

    // The invoice page has no layout, so what its own buttons answered was never shown on it: "marked as paid",
    // "could not be sent", and this batch's "is already marked paid" all waited for the next portal page.
    [Fact]
    public async Task The_invoice_page_shows_what_its_own_buttons_answered_and_the_clients_copy_never_does()
    {
        var agent = new AgentUser { Id = 7, FirstName = "Pat", LastName = "Lee", CompanyName = "Lee Advisory", Email = "pat@example.test", TimeZone = "America/Toronto" };
        var invoice = new ClientInvoice
        {
            Id = 12, AgentUserId = 7, ClientId = 31, DocumentType = ClientInvoiceDocumentType.Invoice, Status = ClientInvoiceStatus.Paid, DocumentNumber = "INV-1001",
            ViewToken = "f7827afd331d4791b500df2b1bb78cb0", IssueDate = new DateTime(2026, 11, 29), DueDate = new DateTime(2026, 12, 14), SubTotal = 100m, Total = 100m, Currency = "CAD",
            PaidAt = new DateTime(2026, 11, 29, 23, 57, 0, DateTimeKind.Utc), PaidMethod = ClientInvoicePaymentMethod.Cheque, AgentUser = agent,
            Client = new Client { Id = 31, AgentUserId = 7, FirstName = "Ava", LastName = "Chen", Email = "ava@example.test" },
            LineItems = new List<ClientInvoiceLineItem> { new() { Description = "Planning session", Quantity = 1, UnitPrice = 100m, Amount = 100m, SortOrder = 0 } }
        };
        Dictionary<string, object?> Data() => new() { ["Agent"] = agent, ["PublicUrl"] = "https://app.example.test/invoice/f7827afd331d4791b500df2b1bb78cb0" };
        Dictionary<string, object> Waiting() => new()
        {
            ["Error"] = "Invoice INV-1001 is already marked paid. Nothing was changed.",
            ["Success"] = "Invoice sent to <ava@example.test>.",
            ["Warning"] = "Check the address."
        };

        var page = await PortalScreens637Tests.RenderAsync("/Views/ClientInvoices/Details.cshtml", "/portal/ClientInvoices/Details/12", invoice, Data(), tempData: Waiting());
        Assert.Contains("<div class=\"page-notice page-notice-error\" role=\"alert\">Invoice INV-1001 is already marked paid. Nothing was changed.</div>", page);
        Assert.Contains("<div class=\"page-notice page-notice-ok\" role=\"status\">Invoice sent to &lt;ava@example.test&gt;.</div>", page);
        Assert.Contains("<div class=\"page-notice page-notice-warn\" role=\"alert\">Check the address.</div>", page);
        // Above the buttons, under the toolbar.
        Assert.True(page.IndexOf("page-notice-error", StringComparison.Ordinal) < page.IndexOf("class=\"action-panel\"", StringComparison.Ordinal));

        // Nothing waiting: nothing drawn.
        Assert.DoesNotContain("page-notice", await PortalScreens637Tests.RenderAsync("/Views/ClientInvoices/Details.cshtml", "/portal/ClientInvoices/Details/12", invoice, Data()));

        // The client's public page shares the file and must never show the adviser's messages.
        var publicData = Data();
        publicData["IsPublicView"] = true;
        var shown = await PortalScreens637Tests.RenderAsync("/Views/ClientDocument/Show.cshtml", "/invoice/f7827afd331d4791b500df2b1bb78cb0", invoice, publicData, tempData: Waiting());
        Assert.DoesNotContain("page-notice", shown);
        Assert.DoesNotContain("already marked paid", shown);

        // Not on paper either.
        var css = Read(@"src\IPRO.Web\wwwroot\css\invoice.css");
        var print = css[css.IndexOf("@media print", StringComparison.Ordinal)..].Replace("\r\n", "\n");
        Assert.Contains("  .toolbar,\n  .page-notice,\n  .action-panel {\n    display: none;", print);
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
