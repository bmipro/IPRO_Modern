using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.DataAccess;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 28.
//   D03-15       four tables nothing uses (Schedulers, Coupons, CalendarEvents, Testimonials): their classes, DbSets,
//                repositories and erasure-map lines are gone, and a start-up step drops each table only while it is empty
//   decision 57  the sleeping Stripe Connect card and the message after connecting promise nothing that is not built
// Every name and value is invented.
public class Batch28Tests
{
    private static readonly string[] Unused = { "Schedulers", "Coupons", "CalendarEvents", "Testimonials" };

    // ---------------------------------------------------------------- D03-15: the start-up step

    [Fact]
    public void The_step_names_exactly_the_four_tables()
    {
        Assert.Equal(Unused, StartupSchemaRepair.UnusedTables);
    }

    [Fact]
    public async Task An_empty_unused_table_is_dropped_one_with_a_row_is_kept_and_a_second_run_changes_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        // A test database is built from the model, which no longer has the four: make them as an old database has them.
        foreach (var table in Unused)
        {
            Assert.False(await ExistsAsync(db, table), table + " is still made from the model");
            await db.Database.ExecuteSqlRawAsync("CREATE TABLE `" + table + "` (`Id` int NOT NULL AUTO_INCREMENT PRIMARY KEY, `AgentUserId` int NOT NULL)");
        }
        await db.Database.ExecuteSqlRawAsync("INSERT INTO `Coupons` (`AgentUserId`) VALUES (7)");
        // A table that is NOT on the list, empty too: it must survive.
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE `Batch28Bystander` (`Id` int NOT NULL PRIMARY KEY)");

        await StartupSchemaRepair.DropUnusedEmptyTablesAsync(db);

        Assert.False(await ExistsAsync(db, "Schedulers"));
        Assert.False(await ExistsAsync(db, "CalendarEvents"));
        Assert.False(await ExistsAsync(db, "Testimonials"));
        Assert.True(await ExistsAsync(db, "Coupons"), "a table that holds a row was dropped");
        Assert.Equal(1, await CountAsync(db, "Coupons"));
        Assert.True(await ExistsAsync(db, "Batch28Bystander"));
        Assert.True(await ExistsAsync(db, "TestimonialSubmissions"), "the live testimonials table was touched");

        // Again (the other app starting, or the next start): nothing to do, nothing thrown, the kept row still there.
        await StartupSchemaRepair.DropUnusedEmptyTablesAsync(db);
        Assert.Equal(1, await CountAsync(db, "Coupons"));

        // Once somebody has dealt with the rows, the next start drops that table too.
        await db.Database.ExecuteSqlRawAsync("DELETE FROM `Coupons`");
        await StartupSchemaRepair.DropUnusedEmptyTablesAsync(db);
        Assert.False(await ExistsAsync(db, "Coupons"));
    }

    [Fact]
    public void The_step_never_deletes_a_row_and_drops_only_after_looking()
    {
        var source = Lock583.Read(@"src\IPRO.DataAccess\StartupSchemaRepair.cs");
        var start = source.IndexOf("public static async Task DropUnusedEmptyTablesAsync(IPRODbContext db)", StringComparison.Ordinal);
        Assert.True(start > 0);
        var step = source[start..];
        var look = step.IndexOf("if (await TableHasARowAsync(db, table))", StringComparison.Ordinal);
        var drop = step.IndexOf("DROP TABLE IF EXISTS `", StringComparison.Ordinal);
        Assert.True(look > 0 && drop > look, "the DROP must come after the look for a row");
        Assert.DoesNotContain("DELETE", step);
        Assert.DoesNotContain("TRUNCATE", step);
        // The only DROP TABLE in the start-up steps.
        Assert.Equal(1, Regex.Matches(source, "DROP TABLE").Count);
    }

    // ---------------------------------------------------------------- D03-15: the code that went with the tables

    [Fact]
    public void The_four_classes_their_sets_and_their_erasure_lines_are_gone()
    {
        var root = Lock583.RepoRoot();
        foreach (var file in new[] { "Scheduler.cs", "Coupon.cs", "CalendarEvent.cs", "Testimonial.cs" })
            Assert.False(File.Exists(Path.Combine(root, "src", "IPRO.Entities", file)), file + " still exists");

        var named = new Regex(@"(DbSet|IRepository|Repository)<(Scheduler|Coupon|CalendarEvent|Testimonial)>");
        foreach (var file in new[] { @"src\IPRO.DataAccess\IPRODbContext.cs", @"src\IPRO.DataAccess\Repositories\IUnitOfWork.cs", @"src\IPRO.DataAccess\Repositories\UnitOfWork.cs" })
            Assert.False(named.IsMatch(Lock583.Read(file)), file + " still names one of the four");

        foreach (var table in Unused)
            Assert.DoesNotContain(table, AgentDataEraser.CoveredTables, StringComparer.OrdinalIgnoreCase);
        // The live feature's table stays covered.
        Assert.Contains("TestimonialSubmissions", AgentDataEraser.CoveredTables);
    }

    [Fact]
    public void The_drip_job_reads_no_scheduler_row()
    {
        // S01-15 (batch 23) took the branch out; the table it read is gone now, so this is pinned in the source.
        var job = Lock583.Read(@"src\IPRO.Scheduler\DripCampaignJob.cs");
        Assert.DoesNotContain("Schedulers", job);
        Assert.DoesNotContain("SchedulerType", job);
    }

    // ---------------------------------------------------------------- decision 57: the sleeping Stripe Connect card

    [Fact]
    public void The_stripe_connect_card_and_message_promise_nothing_unbuilt()
    {
        var view = Lock583.Read(@"src\IPRO.Web\Views\Payments\Index.cshtml");
        var controller = Lock583.Read(@"src\IPRO.Web\Controllers\PaymentsController.cs");
        foreach (var promise in new[] { "Automatic settlement with Stripe", "marks the invoice paid on its own", "settle your invoices on their own" })
        {
            Assert.DoesNotContain(promise, view);
            Assert.DoesNotContain(promise, controller);
        }
        Assert.Contains("<h5 class=\"fw-bold mb-2\">Stripe account connection</h5>", view);
        Assert.Contains("It changes nothing on your invoices yet: you still mark an invoice paid yourself.</p>", view);
        Assert.DoesNotContain("automatic settlement", view, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Invoices go back to", view);
    }

    [Fact]
    public void The_message_after_connecting_stripe_says_only_that_it_is_connected()
    {
        var controller = Lock583.Read(@"src\IPRO.Web\Controllers\PaymentsController.cs");
        Assert.Contains("\" as \" + account.DisplayName)}.\";", controller);
        Assert.DoesNotContain("on their own", controller);
        var view = Lock583.Read(@"src\IPRO.Web\Views\Payments\Index.cshtml");
        // Still hidden while the platform has no Stripe keys and the adviser has no connection.
        Assert.Contains("@if (Model.StripeConfigured || stripe != null)", view);
    }

    private static async Task<bool> ExistsAsync(IPRODbContext db, string table) =>
        await ScalarAsync(db, "SELECT COUNT(1) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '" + table + "'") > 0;

    private static Task<int> CountAsync(IPRODbContext db, string table) => ScalarAsync(db, "SELECT COUNT(*) FROM `" + table + "`");

    private static async Task<int> ScalarAsync(IPRODbContext db, string sql)
    {
        var owns = db.Database.GetDbConnection().State != System.Data.ConnectionState.Open;
        if (owns) await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }
        finally
        {
            if (owns) await db.Database.CloseConnectionAsync();
        }
    }
}
