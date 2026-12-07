using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Utility;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 24, group D: the data layer, erasure, the database dump and the scheduled jobs.
//   D01-11  the recycle bin holds an invoice's card payments and sent reminders, and a restore brings them back
//   D01-20  ClientDataEraser.EraseAsync is all or nothing and checks whose client it is
//   L01-18  ClientService's five unused methods refuse to run
//   DAT-9   the purge job's log line names no erased person
//   DAT-11  one INSERT of the dump ends at about 1 MB as well as at 200 rows
//   D01-13, S01-24  the dump reads every table at one moment
//   DRV-1   a broken connection is closed before it is opened again
//   D01-16  the platform's visitor hash is keyed (TODO 736 (10)); a sign-up still finds views stored before the key
//   D01-17  the Visitors report reads the period once
//   D02-13  the helper that gives an index build a longer limit (ready, not yet used by the start-up repair)
//   D02-14  starter pages and Resources are built all or nothing
//   D03-11  one Google Calendar connection per adviser (the guarded start-up step)
//   S01-25  the Google pull asks about the listed events a few hundred at a time
//   U01-08  domains being set up are checked before working ones
//   S01-19  the trial job's stages, run one after another
// Found already fixed: D02-09 (A03-01), D03-09 (A01-16), the purge half of D01-17 (W07-06, PageViewRetentionJob).
public class Batch24DataTests
{
    private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/131.0";

    // ---- D01-11 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_restored_client_gets_the_invoice_card_payments_and_sent_reminders_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        var clientId = await SeedClientAsync(db, agentId, "paid");
        var invoice = new ClientInvoice
        {
            AgentUserId = agentId, ClientId = clientId, DocumentNumber = "INV-B24-1", Status = ClientInvoiceStatus.Paid,
            SubTotal = 100m, Total = 100m, ViewToken = Guid.NewGuid().ToString("N"), PaidAt = DateTime.UtcNow, PaidMethod = ClientInvoicePaymentMethod.Online
        };
        db.Add(invoice);
        await db.SaveChangesAsync();
        db.Add(new ClientInvoicePayment
        {
            ClientInvoiceId = invoice.Id, AgentUserId = agentId, Provider = PaymentProviders.Stripe, ProviderEventId = "evt_b24_1",
            ProviderPaymentId = "pi_b24_1", Amount = 100m, Currency = "CAD", Fee = 3.20m
        });
        db.Add(new ClientInvoiceReminderSend { ClientInvoiceId = invoice.Id, AgentUserId = agentId, Stage = "Overdue7" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var item = await ClientRecycleBin.DeleteToBinAsync(db, clientId);
        Assert.NotNull(item);
        Assert.Equal(0, await db.ClientInvoicePayments.CountAsync());
        Assert.Equal(0, await db.ClientInvoiceReminderSends.CountAsync());
        Assert.Contains("ClientInvoicePayments", item!.PayloadJson);
        Assert.Contains("ClientInvoiceReminderSends", item.PayloadJson);
        db.ChangeTracker.Clear();

        var restoredId = await ClientRecycleBin.RestoreAsync(db, item.Id, agentId);
        Assert.NotNull(restoredId);
        db.ChangeTracker.Clear();
        var restored = await db.ClientInvoices.AsNoTracking().SingleAsync(i => i.ClientId == restoredId!.Value);
        var payment = await db.ClientInvoicePayments.AsNoTracking().SingleAsync();
        Assert.Equal(restored.Id, payment.ClientInvoiceId);
        Assert.Equal("evt_b24_1", payment.ProviderEventId);
        Assert.Equal(100m, payment.Amount);
        Assert.Equal(3.20m, payment.Fee);
        var reminder = await db.ClientInvoiceReminderSends.AsNoTracking().SingleAsync();
        Assert.Equal(restored.Id, reminder.ClientInvoiceId);
        Assert.Equal("Overdue7", reminder.Stage);
    }

    // The gap D01-11 found, kept shut: a table whose rows the database deletes WITH a row of a table the eraser
    // deletes (ON DELETE CASCADE) is itself in the eraser's map, or the recycle bin never copies it.
    [Fact]
    public async Task Every_table_that_cascades_from_a_table_the_client_eraser_deletes_is_in_its_map()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var deleted = new HashSet<string>(ClientDataEraser.DeleteTables.Select(t => t.Table), StringComparer.OrdinalIgnoreCase);

        var missing = new List<string>();
        await db.Database.OpenConnectionAsync();
        await using (var command = db.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText =
                "SELECT TABLE_NAME, REFERENCED_TABLE_NAME FROM information_schema.REFERENTIAL_CONSTRAINTS " +
                "WHERE CONSTRAINT_SCHEMA = DATABASE() AND DELETE_RULE = 'CASCADE'";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var child = reader.GetString(0);
                var parent = reader.GetString(1);
                if (deleted.Contains(parent) && !deleted.Contains(child)) missing.Add($"{child} (goes with {parent})");
            }
        }

        Assert.True(missing.Count == 0,
            "These tables lose rows by cascade when a client is deleted, but ClientDataEraser's DeleteMap does not name them, " +
            "so the recycle bin does not copy them and a restore cannot bring them back:\n  " + string.Join("\n  ", missing));
    }

    // ---- D01-20 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_eraser_leaves_another_advisers_client_alone_and_erases_its_own()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var owner = await SeedAgentAsync(db);
        var other = await SeedAgentAsync(db);
        var clientId = await SeedClientAsync(db, owner, "mine");
        db.Add(new ClientComment { ClientId = clientId, Comment = "Called on Tuesday." });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var refused = await ClientDataEraser.EraseAsync(db, clientId, agentUserId: other);
        Assert.Empty(refused.Deleted);
        Assert.Empty(refused.Unlinked);
        Assert.True(await db.Clients.AnyAsync(c => c.Id == clientId));
        Assert.Equal(1, await db.ClientComments.CountAsync(c => c.ClientId == clientId));

        var done = await ClientDataEraser.EraseAsync(db, clientId, agentUserId: owner);
        Assert.Contains(done.Deleted, line => line.Table == "Clients" && line.Rows == 1);
        Assert.False(await db.Clients.AnyAsync(c => c.Id == clientId));
        Assert.Equal(0, await db.ClientComments.CountAsync(c => c.ClientId == clientId));
    }

    [Fact]
    public async Task An_erasure_that_fails_part_way_erases_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int agentId, clientId;
        await using (var seed = testDb.CreateContext())
        {
            agentId = await SeedAgentAsync(seed);
            clientId = await SeedClientAsync(seed, agentId, "half");
            seed.Add(new ClientComment { ClientId = clientId, Comment = "Kept if the erasure fails." });
            await seed.SaveChangesAsync();
        }

        // The last statement of the erasure (the client's own row) is refused; the comments were deleted before it.
        var commands = new CommandLog { RefuseWhen = sql => sql.Contains("DELETE FROM `Clients`", StringComparison.Ordinal) };
        await using (var failing = await ContextWithAsync(testDb, commands))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => ClientDataEraser.EraseAsync(failing, clientId));
        }
        Assert.Contains(commands.NonQueries, sql => sql.Contains("DELETE FROM `ClientComments`", StringComparison.Ordinal));

        await using var check = testDb.CreateContext();
        Assert.True(await check.Clients.AnyAsync(c => c.Id == clientId));
        Assert.Equal(1, await check.ClientComments.CountAsync(c => c.ClientId == clientId));
    }

    // ---- L01-18 -----------------------------------------------------------------------------------------------

    [Fact]
    public void The_unused_client_service_methods_refuse_to_run()
    {
        var service = new ClientService(null!, null!);
        Assert.Throws<NotSupportedException>(() => { _ = service.CreateAsync(new Client()); });
        Assert.Throws<NotSupportedException>(() => { _ = service.UpdateAsync(new Client()); });
        var delete = Assert.Throws<NotSupportedException>(() => { _ = service.DeleteAsync(1); });
        Assert.Contains("ClientRecycleBin.DeleteToBinAsync", delete.Message);
        Assert.Throws<NotSupportedException>(() => { _ = service.SearchAsync(1, "a"); });
        Assert.Throws<NotSupportedException>(() => { _ = service.ImportClientsAsync(1, new List<Client>()); });

        var source = Read(@"src\IPRO.Business\Services\ClientService.cs");
        Assert.DoesNotContain("EraseAsync(", source);
        Assert.DoesNotContain("AddRangeAsync", source);
    }

    // ---- DAT-9 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_purge_job_logs_the_erasure_by_id_and_never_the_persons_name()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        var item = new ClientRecycleBinItem
        {
            AgentUserId = agentId, OriginalClientId = 4242, DisplayName = "Zelda Quimby", Email = "zelda.quimby@example.com",
            DeletedAt = DateTime.UtcNow.AddDays(-31), PurgeAfter = DateTime.UtcNow.AddDays(-1)
        };
        db.Add(item);
        await db.SaveChangesAsync();
        var itemId = item.Id;
        db.ChangeTracker.Clear();

        var log = new ListLogger<ClientRecycleBinPurgeJob>();
        await new ClientRecycleBinPurgeJob(db, new NoBlobs(), log).RunAsync();

        Assert.False(await db.ClientRecycleBinItems.AnyAsync(i => i.Id == itemId));
        Assert.Contains(log.Lines, l => l.StartsWith($"Recycle bin purge: item {itemId} (agent {agentId}) removed after {ClientRecycleBin.RetentionDays} days", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, l => l.Contains("Zelda", StringComparison.OrdinalIgnoreCase) || l.Contains("Quimby", StringComparison.OrdinalIgnoreCase));
    }

    // ---- DAT-11 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task One_insert_of_the_dump_ends_before_it_passes_the_size_limit()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        // Six rows of about 300 KB: three fit under the limit, the fourth would pass it.
        var body = new string('x', 300_000);
        for (var i = 0; i < 6; i++) db.Add(new Article { AgentUserId = agentId, Title = $"Long article {i}", Summary = "Long", Content = body });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var writer = new StringWriter();
        var summary = await DatabaseDump.WriteAsync(db, writer);
        var dump = writer.ToString();

        Assert.True(summary.Rows >= 6);
        var statements = System.Text.RegularExpressions.Regex.Split(dump, "INSERT INTO `articles`", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Skip(1).Select(s => s.Split("\n-- ")[0]).ToList();   // MySQL on Windows stores the name lower-case
        Assert.Equal(2, statements.Count);
        Assert.All(statements, s => Assert.True(Encoding.UTF8.GetByteCount(s) <= DatabaseDump.BatchBytes + 1024, "a statement passed the limit"));
        Assert.Equal(6, statements.Sum(s => s.Split(body).Length - 1));
    }

    // ---- D01-13, S01-24 ---------------------------------------------------------------------------------------

    [Fact]
    public async Task The_dump_holds_the_database_as_it_stood_when_the_dump_began()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await SeedAgentAsync(db);
        db.ChangeTracker.Clear();

        // A plan saved by another request after the dump has begun and before any table is read.
        const string marker = "B24-SAVED-DURING-THE-DUMP";
        var writer = new HookWriter(async () =>
        {
            await using var other = testDb.CreateContext();
            other.Add(new BillingRule { PackageName = marker, MonthlyPrice = 10m });
            await other.SaveChangesAsync();
        });
        await DatabaseDump.WriteAsync(db, writer);

        Assert.True(writer.HookRan);
        Assert.DoesNotContain(marker, writer.ToString());
        Assert.True(await db.BillingRules.AnyAsync(r => r.PackageName == marker));   // it was saved; the dump is of the moment before

        // The snapshot was let go: the next dump on the same connection sees the row.
        var second = new StringWriter();
        await DatabaseDump.WriteAsync(db, second);
        Assert.Contains(marker, second.ToString());
    }

    // ---- DRV-1 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_broken_connection_is_closed_before_it_is_opened_again()
    {
        var broken = new FakeConnection(ConnectionState.Broken);
        await ConnectionReopen.OpenAsync(broken);
        Assert.Equal(ConnectionState.Open, broken.State);
        Assert.Equal(new[] { "close", "open" }, broken.Calls);

        var brokenSync = new FakeConnection(ConnectionState.Broken);
        ConnectionReopen.Open(brokenSync);
        Assert.Equal(new[] { "close", "open" }, brokenSync.Calls);

        var closed = new FakeConnection(ConnectionState.Closed);
        await ConnectionReopen.OpenAsync(closed);
        Assert.Equal(new[] { "open" }, closed.Calls);

        var open = new FakeConnection(ConnectionState.Open);
        await ConnectionReopen.OpenAsync(open);
        Assert.Empty(open.Calls);
    }

    [Theory]
    [InlineData(@"src\IPRO.DataAccess\DatabaseDump.cs")]
    [InlineData(@"src\IPRO.DataAccess\SeedGuard.cs")]
    [InlineData(@"src\IPRO.DataAccess\FinancialLedgerSchemaGuard.cs")]
    [InlineData(@"src\IPRO.DataAccess\BlobReferences.cs")]
    [InlineData(@"src\IPRO.DataAccess\StartupGuard.cs")]
    [InlineData(@"src\IPRO.DataAccess\AgentDataEraser.cs")]
    [InlineData(@"src\IPRO.DataAccess\ClientRecycleBin.cs")]
    public void The_maintenance_paths_open_the_connection_through_the_one_helper(string file)
    {
        var source = Read(file);
        Assert.Contains("ConnectionReopen.Open", source);
        Assert.DoesNotContain("onnection.OpenAsync(", source);
        Assert.DoesNotContain("connection.Open();", source);
    }

    // ---- D01-16 -----------------------------------------------------------------------------------------------

    [Fact]
    public void The_platform_visitor_hash_is_keyed_with_the_same_prefix_as_an_adviser_sites()
    {
        var now = new DateTime(2026, 12, 6, 15, 0, 0, DateTimeKind.Utc);
        const string ip = "203.0.113.24";
        var plain = PlatformVisits.VisitorHash(ip, Browser, now);
        var keyed = PlatformVisits.VisitorHash(ip, Browser, now, "secret-one");

        var expected = Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes("ipro-visitor-hash|secret-one"),
            Encoding.UTF8.GetBytes($"platform|2026-12|{ip}|{Browser}")));
        Assert.Equal(expected, keyed);
        Assert.Equal(64, keyed.Length);
        Assert.NotEqual(plain, keyed);
        Assert.NotEqual(keyed, PlatformVisits.VisitorHash(ip, Browser, now, "secret-two"));
        Assert.NotEqual(keyed, PlatformVisits.VisitorHash("203.0.113.25", Browser, now, "secret-one"));
        Assert.Equal(keyed, PlatformVisits.VisitorHash(ip, Browser, now.AddDays(3), "secret-one"));       // the same month
        Assert.NotEqual(keyed, PlatformVisits.VisitorHash(ip, Browser, now.AddMonths(1), "secret-one"));
        // No key (a local run, a test): the plain hash, as before.
        Assert.Equal(plain, PlatformVisits.VisitorHash(ip, Browser, now, null));
        Assert.Equal(plain, PlatformVisits.VisitorHash(ip, Browser, now, string.Empty));

        // The view that is stored carries the keyed hash when a key is given.
        Assert.Equal(keyed, PlatformVisits.Build("www.example.test", "/", null, null, null, "", Browser, false, ip, now, "secret-one")!.VisitorHash);
        Assert.Equal(plain, PlatformVisits.Build("www.example.test", "/", null, null, null, "", Browser, false, ip, now)!.VisitorHash);

        // One secret, one prefix for both kinds of visit.
        Assert.Equal("ipro-visitor-hash|", PlatformVisits.VisitorHashKeyPrefix);
        Assert.Contains("\"ipro-visitor-hash|\" + key", Read(@"src\IPRO.Web\Controllers\PublicWebsiteController.cs"));
    }

    [Fact]
    public async Task A_sign_up_is_still_placed_by_a_view_stored_before_the_key()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var now = DateTime.UtcNow;
        const string before = "203.0.113.31";
        const string after = "203.0.113.32";
        const string key = "secret-b24";
        db.AddRange(
            // Stored before the key was in use: the plain hash of its own month, from a campaign.
            new PlatformPageView
            {
                Host = "www.example.test", Path = "/", Source = "newsletter", Medium = "email", Campaign = "autumn",
                VisitorHash = PlatformVisits.VisitorHash(before, Browser, now.AddDays(-3)), CreatedAt = now.AddDays(-3)
            },
            // Stored with the key.
            new PlatformPageView
            {
                Host = "www.example.test", Path = "/accountants", ReferrerHost = "www.example.org",
                VisitorHash = PlatformVisits.VisitorHash(after, Browser, now, key), CreatedAt = now.AddMinutes(-10)
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var old = await PlatformVisits.SignupVisitorHashAsync(db, before, Browser, now, key);
        Assert.Equal(PlatformVisits.VisitorHash(before, Browser, now.AddDays(-3)), old);
        var current = await PlatformVisits.SignupVisitorHashAsync(db, after, Browser, now, key);
        Assert.Equal(PlatformVisits.VisitorHash(after, Browser, now, key), current);
        // Nobody's views: this month's keyed hash, which matches nothing.
        var nobody = await PlatformVisits.SignupVisitorHashAsync(db, "203.0.113.33", Browser, now, key);
        Assert.Equal(PlatformVisits.VisitorHash("203.0.113.33", Browser, now, key), nobody);

        var agentId = await SeedAgentAsync(db);
        await PlatformVisits.RecordSignupOriginAsync(db, agentId, old, now);
        var origin = await db.PlatformSignupOrigins.AsNoTracking().SingleAsync(o => o.AgentUserId == agentId);
        Assert.Equal("autumn", origin.Campaign);
    }

    // The two tests above call PlatformVisits with a key of their own. These two go through the request side, which
    // is what production runs: the recorder must read the key from the configuration and hand it on, or every stored
    // hash is the plain one while the tests above stay green.
    [Fact]
    public async Task A_recorded_platform_visit_is_stored_under_the_keyed_hash()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        const string ip = "203.0.113.41";
        const string key = "secret-b24-recorder";

        await IPRO.Web.Infrastructure.PlatformVisitRecorder.RecordAsync(VisitorRequest(ip, key), db, "/accountants");

        var view = await db.PlatformPageViews.AsNoTracking().SingleAsync();
        Assert.Equal("/accountants", view.Path);
        Assert.Equal("www.example.test", view.Host);
        // The month of the stored moment is the month the recorder hashed with.
        Assert.Equal(PlatformVisits.VisitorHash(ip, Browser, view.CreatedAt, key), view.VisitorHash);
        Assert.NotEqual(PlatformVisits.VisitorHash(ip, Browser, view.CreatedAt), view.VisitorHash);
    }

    [Fact]
    public async Task A_sign_up_through_the_recorder_finds_a_view_stored_under_the_keyed_hash()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        const string ip = "203.0.113.42";
        const string key = "secret-b24-recorder";
        var now = DateTime.UtcNow;
        db.PlatformPageViews.Add(new PlatformPageView
        {
            Host = "www.example.test", Path = "/", Source = "partner", Medium = "referral", Campaign = "winter",
            VisitorHash = PlatformVisits.VisitorHash(ip, Browser, now, key), CreatedAt = now.AddMinutes(-5)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await IPRO.Web.Infrastructure.PlatformVisitRecorder.RecordSignupAsync(VisitorRequest(ip, key), db, agentId);

        var origin = await db.PlatformSignupOrigins.AsNoTracking().SingleAsync(o => o.AgentUserId == agentId);
        Assert.Equal("winter", origin.Campaign);
        Assert.Equal("partner", origin.Source);
    }

    // A browser's request for a public page, with the services a real request has as far as the recorder looks:
    // the configuration, holding the visitor-hash key.
    private static Microsoft.AspNetCore.Http.HttpContext VisitorRequest(string ip, string key)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Analytics:VisitorHashKey"] = key
        }).Build();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = new OnlyConfiguration(configuration) };
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
        http.Request.Host = new Microsoft.AspNetCore.Http.HostString("www.example.test");
        http.Request.Headers.UserAgent = Browser;
        return http;
    }

    private sealed class OnlyConfiguration : IServiceProvider
    {
        private readonly IConfiguration _configuration;
        public OnlyConfiguration(IConfiguration configuration) => _configuration = configuration;
        public object? GetService(Type serviceType) => serviceType == typeof(IConfiguration) ? _configuration : null;
    }

    // ---- D01-17-----------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_visitors_report_reads_the_period_once_and_its_figures_are_unchanged()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var now = new DateTime(2026, 12, 6, 18, 0, 0, DateTimeKind.Utc);
        await using (var seed = testDb.CreateContext())
        {
            PlatformPageView View(string visitor, string path, int daysAgo, string source = "", string referrer = "") => new()
            {
                Host = "www.example.test", Path = path, Source = source, ReferrerHost = referrer, VisitorHash = visitor, CreatedAt = now.AddDays(-daysAgo)
            };
            seed.AddRange(
                View("visitor-a", "/", 1), View("visitor-a", "/", 1), View("visitor-a", "/accountants", 2, source: "linkedin"),
                View("visitor-b", "/", 1, referrer: "www.example.org"), View("visitor-b", "/", 3),
                View("visitor-c", "/", 45));   // before the period: in the previous one
            await seed.SaveChangesAsync();
        }

        var commands = new CommandLog();
        await using var db = await ContextWithAsync(testDb, commands);
        var report = await PlatformVisits.ReportAsync(db, 30, now, "UTC");

        Assert.Equal(5, report.TotalViews);
        Assert.Equal(2, report.UniqueVisitors);
        Assert.Equal(1, report.PreviousViews);
        Assert.Equal(new[] { (3, 2), (1, 1), (1, 1) }, report.Daily.OrderByDescending(d => d.Date).Select(d => (d.Views, d.Visitors)).ToArray());
        var home = report.ByPage.Single(p => p.Label == "/");
        Assert.Equal((4, 2), (home.Views, home.Visitors));
        Assert.Equal((1, 1), (report.ByPage.Single(p => p.Label == "/accountants").Views, report.ByPage.Single(p => p.Label == "/accountants").Visitors));
        Assert.Equal("/", report.ByPage[0].Label);
        Assert.Equal(1, report.ByReferrer.Single(r => r.Label == "www.example.org").Views);
        Assert.Equal(4, report.ByReferrer.Single(r => r.Label == PlatformVisits.DirectLabel).Views);
        Assert.Equal(1, report.ByCampaign.Single(c => c.Label == "linkedin").Views);

        // The rows themselves are read by ONE statement; the others only count.
        var rowReads = commands.Readers.Where(sql => sql.Contains("`PlatformPageViews`", StringComparison.Ordinal) && !sql.Contains("COUNT(", StringComparison.Ordinal)).ToList();
        Assert.Single(rowReads);
    }

    // ---- D02-13 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_index_build_gets_a_longer_limit_and_the_short_one_comes_back_after_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        db.Database.SetCommandTimeout(StartupGuard.RepairTimeoutSeconds);

        int? during = null;
        await StartupGuard.WithIndexBuildTimeoutAsync(db, () =>
        {
            during = db.Database.GetCommandTimeout();
            return Task.CompletedTask;
        });
        Assert.Equal(StartupGuard.IndexBuildTimeoutSeconds, during);
        Assert.True(StartupGuard.IndexBuildTimeoutSeconds > StartupGuard.RepairTimeoutSeconds);
        Assert.Equal(StartupGuard.RepairTimeoutSeconds, db.Database.GetCommandTimeout());

        // A build that fails still puts the short limit back.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StartupGuard.WithIndexBuildTimeoutAsync(db, () => throw new InvalidOperationException("the ALTER failed")));
        Assert.Equal(StartupGuard.RepairTimeoutSeconds, db.Database.GetCommandTimeout());
    }

    // ---- D02-14 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Starter_pages_that_cannot_be_saved_leave_no_copied_form_behind()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int agentId, websiteId;
        await using (var seed = testDb.CreateContext())
        {
            await SeedStarterContentAsync(seed);
            (agentId, websiteId) = await SeedAgentWithWebsiteAsync(seed, "Mortgage");
        }

        // The save that holds the new pages is refused; the meeting form was copied and saved before it.
        var refuse = new RefusingSave(context => context.ChangeTracker.Entries<WebsitePage>().Any(e => e.State == EntityState.Added));
        await using (var failing = await ContextWithAsync(testDb, refuse))
        {
            var website = await failing.AgentWebsites.SingleAsync(w => w.Id == websiteId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => WebsiteStarterPagesHelper.EnsureStarterPagesAsync(failing, website, agentId));
        }
        Assert.Equal(1, refuse.Refused);

        await using var db = testDb.CreateContext();
        Assert.Equal(0, await db.WebsitePages.CountAsync(p => p.AgentWebsiteId == websiteId));
        Assert.Equal(0, await db.WebsiteForms.CountAsync(f => f.AgentUserId == agentId));

        // The next visit builds the site, with one form.
        var site = await db.AgentWebsites.SingleAsync(w => w.Id == websiteId);
        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, site, agentId);
        Assert.True(await db.WebsitePages.CountAsync(p => p.AgentWebsiteId == websiteId) > 0);
        Assert.Equal(1, await db.WebsiteForms.CountAsync(f => f.AgentUserId == agentId));
        // And a visit after that adds nothing.
        await WebsiteStarterPagesHelper.EnsureStarterPagesAsync(db, site, agentId);
        Assert.Equal(1, await db.WebsiteForms.CountAsync(f => f.AgentUserId == agentId));
    }

    [Fact]
    public async Task Resources_pages_that_cannot_be_saved_leave_no_articles_behind()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int agentId, websiteId;
        await using (var seed = testDb.CreateContext())
        {
            await SeedStarterContentAsync(seed);
            (agentId, websiteId) = await SeedAgentWithWebsiteAsync(seed, "Mortgage");
        }

        var refuse = new RefusingSave(context => context.ChangeTracker.Entries<WebsitePage>().Any(e => e.State == EntityState.Added));
        await using (var failing = await ContextWithAsync(testDb, refuse))
        {
            var website = await failing.AgentWebsites.SingleAsync(w => w.Id == websiteId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => WebsiteStarterResourcesHelper.EnsureResourcesAsync(failing, website, agentId));
        }
        Assert.Equal(1, refuse.Refused);

        await using var db = testDb.CreateContext();
        Assert.Equal(0, await db.Articles.CountAsync(a => a.AgentUserId == agentId));
        Assert.Null(await db.AgentWebsites.Where(w => w.Id == websiteId).Select(w => w.ResourcesProvisionedAt).SingleAsync());

        var site = await db.AgentWebsites.SingleAsync(w => w.Id == websiteId);
        await WebsiteStarterResourcesHelper.EnsureResourcesAsync(db, site, agentId);
        var articles = await db.Articles.CountAsync(a => a.AgentUserId == agentId);
        Assert.True(articles > 0);
        Assert.True(await db.WebsitePages.AnyAsync(p => p.AgentWebsiteId == websiteId && p.Slug == "resources"));
        db.ChangeTracker.Clear();
        Assert.NotNull(await db.AgentWebsites.Where(w => w.Id == websiteId).Select(w => w.ResourcesProvisionedAt).SingleAsync());
    }

    // ---- D03-11 (the Google half) -----------------------------------------------------------------------------

    [Fact]
    public async Task The_start_up_step_allows_one_google_connection_per_adviser_only_when_no_adviser_has_two()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        GoogleCalendarConnection Connection(string account) => new()
        {
            AgentUserId = agentId, GoogleAccountEmail = account, EncryptedAccessToken = "a", EncryptedRefreshToken = "r",
            AccessTokenExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        db.AddRange(Connection("first@example.com"), Connection("second@example.com"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Two connections for one adviser: the index waits (nothing is deleted, start-up goes on).
        await GoogleConnectionSchema.EnsureOnePerAdviserAsync(db);
        Assert.False(await GoogleIndexExistsAsync(db));
        Assert.Equal(2, await db.GoogleCalendarConnections.CountAsync(c => c.AgentUserId == agentId));

        // Resolved by hand: the next start-up adds it, and the one after finds it there.
        await db.GoogleCalendarConnections.Where(c => c.GoogleAccountEmail == "second@example.com").ExecuteDeleteAsync();
        await GoogleConnectionSchema.EnsureOnePerAdviserAsync(db);
        Assert.True(await GoogleIndexExistsAsync(db));
        await GoogleConnectionSchema.EnsureOnePerAdviserAsync(db);
        Assert.True(await GoogleIndexExistsAsync(db));

        // A second connection for the same adviser is now refused by the database.
        db.Add(Connection("third@example.com"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    private static async Task<bool> GoogleIndexExistsAsync(IPRODbContext db) =>
        (await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS `Value` FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = DATABASE() " +
            "AND TABLE_NAME = 'GoogleCalendarConnections' AND INDEX_NAME = 'UX_GoogleCalendarConnections_AgentUserId'").ToListAsync()).Single() > 0;

    // ---- S01-25 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_google_pull_matches_the_listed_events_without_a_question_for_each()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var provider = new EphemeralDataProtectionProvider();
        int agentId, followUpId;
        await using (var seed = testDb.CreateContext())
        {
            agentId = await SeedAgentAsync(seed);
            var clientId = await SeedClientAsync(seed, agentId, "cal");
            var followUp = new ClientFollowUp { ClientId = clientId, Title = "Client review", DueAt = DateTime.UtcNow.Date.AddDays(3).AddHours(10), GoogleEventId = "g-follow-1" };
            var tokens = provider.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1");
            seed.AddRange(followUp,
                new GoogleCalendarConnection
                {
                    AgentUserId = agentId, GoogleAccountEmail = "adviser@example.com",
                    EncryptedAccessToken = tokens.Protect("access-token"), EncryptedRefreshToken = tokens.Protect("refresh-token"),
                    AccessTokenExpiresAt = DateTime.UtcNow.AddHours(1)
                },
                new ExternalCalendarEvent { AgentUserId = agentId, GoogleEventId = "ext-old", Title = "Removed in Google", StartAt = DateTime.UtcNow.AddDays(1) },
                new ExternalCalendarEvent { AgentUserId = agentId, GoogleEventId = "ext-keep", Title = "Old title", StartAt = DateTime.UtcNow.AddDays(2) });
            await seed.SaveChangesAsync();
            followUpId = followUp.Id;
        }

        var start = DateTime.UtcNow.AddDays(4);
        var events = new List<GoogleCalendarEventData>
        {
            new("g-follow-1", "Review, renamed in Google", start, null, IsCancelled: false, IsAllDay: false, TimeZone: "America/Toronto"),
            new("ext-old", "Removed in Google", start, null, IsCancelled: true),
            new("ext-keep", "New title", start, null, IsCancelled: false, IsAllDay: false, TimeZone: "America/Toronto"),
            // Listed twice in one read: still one copy.
            new("ext-twice", "Listed twice", start, null, IsCancelled: false, IsAllDay: false, TimeZone: "America/Toronto"),
            new("ext-twice", "Listed twice", start, null, IsCancelled: false, IsAllDay: false, TimeZone: "America/Toronto"),
        };
        for (var i = 0; i < 40; i++)
            events.Add(new($"ext-new-{i}", $"Own event {i}", start.AddHours(i), null, IsCancelled: false, IsAllDay: false, TimeZone: "America/Toronto"));

        var commands = new CommandLog();
        await using (var db = await ContextWithAsync(testDb, commands))
        {
            var job = new GoogleCalendarSyncJob(db, new ListedGoogle(events), provider, new GrantAll(), NullLogger<GoogleCalendarSyncJob>.Instance);
            await job.RunAsync();
        }

        await using var check = testDb.CreateContext();
        Assert.Equal(0, await check.GoogleCalendarConnections.Where(c => c.AgentUserId == agentId).Select(c => c.FailedRuns).SingleAsync());
        Assert.Equal("Review, renamed in Google", await check.ClientFollowUps.Where(f => f.Id == followUpId).Select(f => f.Title).SingleAsync());
        var copies = await check.ExternalCalendarEvents.AsNoTracking().Where(e => e.AgentUserId == agentId).ToListAsync();
        Assert.DoesNotContain(copies, e => e.GoogleEventId == "ext-old");
        Assert.DoesNotContain(copies, e => e.GoogleEventId == "g-follow-1");
        Assert.Equal("New title", copies.Single(e => e.GoogleEventId == "ext-keep").Title);
        Assert.Single(copies, e => e.GoogleEventId == "ext-twice");
        Assert.Equal(40, copies.Count(e => e.GoogleEventId.StartsWith("ext-new-", StringComparison.Ordinal)));
        Assert.Equal(42, copies.Count);

        // 45 listed events: the follow-ups and the copies are each asked about once (plus the push's own read), not 45 times.
        // (Reads only: EF sends its inserts and updates through a reader too, and those begin with another word.)
        var lookups = commands.Readers.Count(sql => sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
            (sql.Contains("`ClientFollowUps`", StringComparison.Ordinal) || sql.Contains("`ExternalCalendarEvents`", StringComparison.Ordinal)));
        Assert.InRange(lookups, 2, 8);
    }

    // ---- U01-08 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Domains_being_set_up_are_checked_even_when_more_working_domains_are_due_than_a_run_takes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await SeedAgentWithBareWebsiteAsync(db);
        var now = DateTime.UtcNow;
        for (var i = 0; i < 60; i++) db.Add(Domain(agentId, websiteId, $"live{i}", bound: true, lastChecked: now.AddHours(-2).AddMinutes(-i)));
        for (var i = 0; i < 5; i++) db.Add(Domain(agentId, websiteId, $"new{i}", bound: false, lastChecked: now.AddMinutes(-5)));
        await db.SaveChangesAsync();
        var setUpIds = await db.AgentDomains.Where(d => d.DnsStatus != AgentDomainStatus.Bound).Select(d => d.Id).ToListAsync();
        db.ChangeTracker.Clear();

        var check = new RecordingCheck();
        await new DomainAutomationJob(db, check, new NullEmail(), new ConfigurationBuilder().Build(), NullLogger<DomainAutomationJob>.Instance).RunAsync();

        Assert.Equal(5, setUpIds.Count);
        Assert.All(setUpIds, id => Assert.Contains(id, check.Checked));
        Assert.Equal(DomainAutomationJob.RunLimit, check.Checked.Count);   // the working ones fill the rest of the run
        Assert.Equal(check.Checked.Count, check.Checked.Distinct().Count());
    }

    [Fact]
    public async Task Working_domains_keep_a_few_places_when_a_run_is_full_of_domains_being_set_up()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await SeedAgentWithBareWebsiteAsync(db);
        var now = DateTime.UtcNow;
        for (var i = 0; i < 55; i++) db.Add(Domain(agentId, websiteId, $"new{i}", bound: false, lastChecked: now.AddMinutes(-5).AddSeconds(-i)));
        for (var i = 0; i < 20; i++) db.Add(Domain(agentId, websiteId, $"live{i}", bound: true, lastChecked: now.AddMinutes(-40).AddSeconds(-i)));
        await db.SaveChangesAsync();
        var boundIds = (await db.AgentDomains.Where(d => d.DnsStatus == AgentDomainStatus.Bound).Select(d => d.Id).ToListAsync()).ToHashSet();
        db.ChangeTracker.Clear();

        var check = new RecordingCheck();
        await new DomainAutomationJob(db, check, new NullEmail(), new ConfigurationBuilder().Build(), NullLogger<DomainAutomationJob>.Instance).RunAsync();

        Assert.Equal(DomainAutomationJob.RunLimit, check.Checked.Count(id => !boundIds.Contains(id)));
        Assert.Equal(DomainAutomationJob.BoundRecheckMinimum, check.Checked.Count(id => boundIds.Contains(id)));
    }

    // ---- S01-19 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_trial_job_sends_one_notice_at_each_stage_and_none_after_the_last()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var rule = new BillingRule { PackageName = $"B24-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m, AnnualPrice = 600m, TrialReminderDayOffsets = "7,3,1" };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agentId = await SeedAgentAsync(db, packageId: rule.Id, trialEndsAt: DateTime.UtcNow.AddDays(5));
        db.ChangeTracker.Clear();
        var email = new RecordingEmail();
        TrialReminderJob Job() => new(db, email, new ConfigurationBuilder().Build(), NullLogger<TrialReminderJob>.Instance);
        Task EndsAsync(DateTime when) => db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.TrialEndsAt, (DateTime?)when));
        Task<int> CountAsync() => db.AgentUsers.Where(a => a.Id == agentId).Select(a => a.TrialRemindersSentCount).SingleAsync();

        // Five days left: the 7-day reminder is owed, once.
        await Job().RunAsync();
        await Job().RunAsync();
        Assert.Equal(new[] { "Your IPRO trial ends in 5 days" }, email.Subjects);
        Assert.Equal(1, await CountAsync());

        // Two days left: the 3-day reminder.
        await EndsAsync(DateTime.UtcNow.AddDays(2));
        await Job().RunAsync();
        await Job().RunAsync();
        Assert.Equal("Your IPRO trial ends in 2 days", email.Subjects.Last());
        Assert.Equal(2, await CountAsync());

        // The trial ended an hour ago (the 1-day reminder was missed): one notice, the current one.
        await EndsAsync(DateTime.UtcNow.AddHours(-1));
        await Job().RunAsync();
        await Job().RunAsync();
        Assert.Equal("Your IPRO trial has ended", email.Subjects.Last());
        Assert.Equal(3, email.Subjects.Count);

        // The day of grace is over: the last notice, and the count says so.
        await EndsAsync(DateTime.UtcNow.AddDays(-2));
        await Job().RunAsync();
        Assert.Equal("Your IPRO portal access is now limited", email.Subjects.Last());
        Assert.Equal(TrialReminderJob.AllNoticesSent, await CountAsync());

        // Nothing later: not on the next run, and not when the package gets one more reminder day.
        await Job().RunAsync();
        await db.BillingRules.Where(r => r.Id == rule.Id).ExecuteUpdateAsync(u => u.SetProperty(r => r.TrialReminderDayOffsets, "14,7,3,1"));
        await Job().RunAsync();
        Assert.Equal(4, email.Subjects.Count);
        Assert.All(email.To, to => Assert.EndsWith("@example.com", to));
    }

    // ================================================================================================ harness

    private static async Task<int> SeedAgentAsync(IPRODbContext db, string businessType = "Mortgage", int? packageId = null, DateTime? trialEndsAt = null)
    {
        if (packageId == null)
        {
            var rule = new BillingRule { PackageName = $"B24-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m, AnnualPrice = 600m };
            db.Add(rule);
            await db.SaveChangesAsync();
            packageId = rule.Id;
        }
        var agent = new AgentUser
        {
            UserName = $"b24-{Guid.NewGuid():N}"[..20], Email = $"b24-{Guid.NewGuid():N}"[..16] + "@example.com",
            FirstName = "Avery", LastName = "Sample", CompanyName = "Sample Advisory", DomainName = $"b24-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario", PackageId = packageId.Value, BusinessType = businessType,
            IsActive = true, TimeZone = string.Empty, TrialEndsAt = trialEndsAt, TrialRemindersSentCount = 0
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<int> SeedClientAsync(IPRODbContext db, int agentId, string tag)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Jordan", LastName = "Example", Email = $"{tag}-{Guid.NewGuid():N}"[..16] + "@example.com" };
        db.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
    }

    private static async Task SeedStarterContentAsync(IPRODbContext db)
    {
        await WebsiteTemplateSeeder.SeedAsync(db);
        await WebsiteStarterContentSeeder.SeedAsync(db);
        await WebsiteStarterContentSeeder.SeedNavV2AdditionsAsync(db);
        await WebsiteStarterContentSeeder.SeedGenericEditionAsync(db);
        await WebsiteStarterFormSeeder.SeedAsync(db);
        await WebsiteStarterArticleSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
    }

    private static async Task<(int AgentId, int WebsiteId)> SeedAgentWithWebsiteAsync(IPRODbContext db, string businessType)
    {
        var agentId = await SeedAgentAsync(db, businessType);
        var template = await db.WebsiteTemplates.FirstAsync(t => t.TemplateKey == WebsiteTemplateSeeder.DefaultTemplateKey);
        var website = new AgentWebsite { AgentUserId = agentId, TemplateId = template.Id, SiteTitle = "Sample Advisory" };
        db.AgentWebsites.Add(website);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (agentId, website.Id);
    }

    // A website on a template of the test's own (no seeders needed).
    private static async Task<(int AgentId, int WebsiteId)> SeedAgentWithBareWebsiteAsync(IPRODbContext db)
    {
        var agentId = await SeedAgentAsync(db);
        var template = new WebsiteTemplate { TemplateKey = $"b24-{Guid.NewGuid():N}"[..16], Name = "Test", BusinessType = "All" };
        db.Add(template);
        await db.SaveChangesAsync();
        var website = new AgentWebsite { AgentUserId = agentId, TemplateId = template.Id, SiteTitle = "Sample Advisory" };
        db.AgentWebsites.Add(website);
        await db.SaveChangesAsync();
        return (agentId, website.Id);
    }

    // A custom domain: working (everything bound, its emails already sent) or still being set up.
    private static AgentDomain Domain(int agentId, int websiteId, string name, bool bound, DateTime lastChecked)
    {
        var status = bound ? AgentDomainStatus.Bound : AgentDomainStatus.PendingDns;
        return new AgentDomain
        {
            AgentUserId = agentId, AgentWebsiteId = websiteId,
            DomainName = $"www.{name}-b24.example.com", WwwDomain = $"www.{name}-b24.example.com", RootDomain = $"{name}-b24.example.com",
            DnsTarget = "sites.example.net", DnsStatus = status,
            AzureBindingStatus = bound ? AgentDomainStatus.Bound : AgentDomainStatus.BindingPending,
            SslStatus = bound ? AgentDomainStatus.Bound : AgentDomainStatus.BindingPending,
            IsPrimary = false, LastCheckedAt = lastChecked,
            BoundAt = bound ? lastChecked.AddDays(-30) : null,
            LiveEmailSentAt = DateTime.UtcNow, StuckEmailSentAt = DateTime.UtcNow,
            CreatedAt = bound ? lastChecked.AddDays(-30) : DateTime.UtcNow.AddMinutes(-30)
        };
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }

    // A context on the test's database with the interceptor in it (TestDatabase.CreateContext takes none).
    private static async Task<IPRODbContext> ContextWithAsync(TestDatabase testDb, IInterceptor interceptor)
    {
        string connectionString;
        await using (var plain = testDb.CreateContext())
            connectionString = plain.Database.GetConnectionString()!;
        return new IPRODbContext(new DbContextOptionsBuilder<IPRODbContext>()
            .UseMySql(connectionString, new MySqlServerVersion(new Version(8, 0, 36)))
            .AddInterceptors(interceptor)
            .Options);
    }

    // Records the SQL EF sends (reads and writes apart), and can refuse a write.
    private sealed class CommandLog : DbCommandInterceptor
    {
        public List<string> Readers { get; } = new();
        public List<string> NonQueries { get; } = new();
        public Func<string, bool>? RefuseWhen { get; init; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Readers.Add(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Readers.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Write(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Write(command.CommandText);
            return ValueTask.FromResult(result);
        }

        private void Write(string sql)
        {
            if (RefuseWhen != null && RefuseWhen(sql)) throw new InvalidOperationException("Statement refused for the test.");
            NonQueries.Add(sql);
        }
    }

    // Refuses any save that `refuse` says holds the failing rows.
    private sealed class RefusingSave : SaveChangesInterceptor
    {
        private readonly Func<DbContext, bool> _refuse;

        public RefusingSave(Func<DbContext, bool> refuse) => _refuse = refuse;

        public int Refused { get; private set; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Check(eventData.Context);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(eventData.Context);
            return ValueTask.FromResult(result);
        }

        private void Check(DbContext? context)
        {
            if (context == null || !_refuse(context)) return;
            Refused++;
            throw new InvalidOperationException("Save refused for the test.");
        }
    }

    // Runs `hook` once, when the dump writes its first statement (after it has begun, before any table is read).
    private sealed class HookWriter : StringWriter
    {
        private Func<Task>? _hook;

        public HookWriter(Func<Task> hook) => _hook = hook;

        public bool HookRan { get; private set; }

        public override async Task WriteLineAsync(string? value)
        {
            if (_hook != null && value != null && value.StartsWith("SET NAMES", StringComparison.Ordinal))
            {
                var hook = _hook;
                _hook = null;
                await hook();
                HookRan = true;
            }
            await base.WriteLineAsync(value);
        }
    }

    // A connection that, like the real driver, refuses Open unless it is Closed.
    private sealed class FakeConnection : DbConnection
    {
        private ConnectionState _state;

        public FakeConnection(ConnectionState state) => _state = state;

        public List<string> Calls { get; } = new();

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "8.0";
        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Close()
        {
            Calls.Add("close");
            _state = ConnectionState.Closed;
        }

        public override void Open()
        {
            if (_state != ConnectionState.Closed) throw new InvalidOperationException($"Cannot Open when State is {_state}.");
            Calls.Add("open");
            _state = ConnectionState.Open;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    private sealed class NoBlobs : IBlobStorageService
    {
        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) => Task.FromResult(string.Empty);
        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(true);
        public Task<Stream?> DownloadAsync(string blobUrl) => Task.FromResult<Stream?>(null);
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => string.Empty;
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    private sealed class ListedGoogle : IGoogleCalendarService
    {
        private readonly List<GoogleCalendarEventData> _events;

        public ListedGoogle(List<GoogleCalendarEventData> events) => _events = events;

        public string BuildAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri) => throw new NotSupportedException();
        public Task<(string AccessToken, DateTime ExpiresAt)> RefreshAccessTokenAsync(string refreshToken) => throw new NotSupportedException();
        public Task<GoogleEventListResult> ListEventsAsync(string accessToken, string calendarId, string? syncToken) =>
            Task.FromResult(new GoogleEventListResult(_events, "sync-b24", false));
        public Task<string> CreateEventAsync(string accessToken, string calendarId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) =>
            Task.FromResult($"g-new-{Guid.NewGuid():N}");
        public Task UpdateEventAsync(string accessToken, string calendarId, string googleEventId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => Task.CompletedTask;
        public Task DeleteEventAsync(string accessToken, string calendarId, string googleEventId) => Task.CompletedTask;
        public Task RevokeTokenAsync(string token) => Task.CompletedTask;
    }

    private sealed class GrantAll : IPackageEntitlementService
    {
        public Task<PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new PackageFeatureAccess { FeatureCode = featureCode, IsIncluded = true });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(true);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.Distinct().ToDictionary(a => a, _ => true));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    // Looks at nothing: records which domains the job asked about, and when.
    private sealed class RecordingCheck : IDomainCheckService
    {
        public List<int> Checked { get; } = new();

        public Task<bool> CheckAsync(AgentDomain domain, CancellationToken cancellationToken = default)
        {
            Checked.Add(domain.Id);
            domain.LastCheckedAt = DateTime.UtcNow;
            return Task.FromResult(true);
        }
    }

    private sealed class NullEmail : IEmailService
    {
        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) => Task.FromResult(true);
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) => Task.FromResult(EmailSendResult.Sent());
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }

    private sealed class RecordingEmail : IEmailService
    {
        public List<string> To { get; } = new();
        public List<string> Subjects { get; } = new();

        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            To.Add(toEmail);
            Subjects.Add(subject);
            return Task.FromResult(EmailSendResult.Sent($"b24-{To.Count}"));
        }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => throw new NotSupportedException();
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => throw new NotSupportedException();
    }
}
