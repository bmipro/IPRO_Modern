using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// Batch 16, group N: schema and indexes.
//   TODO 698  eight columns a client's (or a code's) rows are found by had no index in production, and the client
//             portal's sign-in read clients by LOWER(Email), which no index can serve
//   D02-17    the one-time trial backfill ran again whenever the TrialSettings row was missing
public class Batch16SchemaTests
{
    // ---------------------------------------------------------------- TODO 698 (the eight columns)

    // Deleting a client deleted its card, letter, poll, invoice-email and recurring-invoice rows by ClientId, and its
    // drip sends by enrolment, each by reading and locking the whole table in production; SuperAdmin's code pages
    // counted redemptions the same way. A database made from the model has all eight under EF's names, so the step
    // only looks there; taken back to production's shape (no foreign key, no index), the e-letter step at start-up
    // gives each one index, however often it runs, and no foreign key.
    [Fact]
    public async Task The_columns_a_clients_rows_are_found_by_get_their_index_at_start_up_once_however_often_it_runs()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var columns = StartupSchemaRepair.ClientIndexedColumns;
        Assert.Equal(8, columns.Length);
        Assert.Equal(8, columns.Distinct().Count());

        // The two the model did not have before: declared now, so the tests' database and production's agree.
        Assert.Contains(db.Model.FindEntityType(typeof(PollRecipient))!.GetIndexes(),
            i => i.Properties.Count == 1 && i.Properties[0].Name == nameof(PollRecipient.ClientId));
        Assert.Contains(db.Model.FindEntityType(typeof(ClientInvoiceEmail))!.GetIndexes(),
            i => i.Properties.Count == 1 && i.Properties[0].Name == nameof(ClientInvoiceEmail.ClientId));

        // The model: every one under the name the step uses.
        foreach (var (table, column) in columns)
            Assert.Contains(IndexName(table, column), await IndexesOnAsync(db, table, column), StringComparer.OrdinalIgnoreCase);

        // Production's shape.
        foreach (var (table, column) in columns)
        {
            await DropKeyAndIndexAsync(db, table, column);
            Assert.DoesNotContain(IndexName(table, column), await IndexesOnAsync(db, table, column), StringComparer.OrdinalIgnoreCase);
        }

        for (var start = 1; start <= 2; start++)
        {
            await StartupSchemaRepair.EnsureELetterSchemaAsync(db);

            foreach (var (table, column) in columns)
            {
                var name = IndexName(table, column);
                var found = (await IndexesOnAsync(db, table, column)).Count(i => string.Equals(i, name, StringComparison.OrdinalIgnoreCase));
                Assert.True(found == 1, $"start {start}: {name} is on {table}.{column} {found} time(s)");
                Assert.Equal(0, await ForeignKeysOnAsync(db, table, column));
            }
        }
    }

    // ---------------------------------------------------------------- TODO 698 (the portal sign-in)

    // The sign-in found the client by LOWER(Email): on iPro's shared address with no adviser named, that read every
    // adviser's clients, and no index can serve LOWER(). Production's column is longtext, which takes only a prefix
    // index: the client-portal step adds one on the first 191 characters, once however often it runs.
    [Fact]
    public async Task The_client_email_gets_a_prefix_index_on_production_longtext_column_once_however_often_it_runs()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE `Clients` MODIFY COLUMN `Email` longtext CHARACTER SET utf8mb4 NOT NULL");
        Assert.DoesNotContain("IX_Clients_Email", await IndexesOnAsync(db, "Clients", "Email"), StringComparer.OrdinalIgnoreCase);

        for (var start = 1; start <= 2; start++)
        {
            await StartupSchemaRepair.EnsureClientPortalSchemaAsync(db);

            var found = (await IndexesOnAsync(db, "Clients", "Email")).Count(i => string.Equals(i, "IX_Clients_Email", StringComparison.OrdinalIgnoreCase));
            Assert.True(found == 1, $"start {start}: IX_Clients_Email is on Clients.Email {found} time(s)");
            Assert.Equal(new long?[] { 191 }, await db.Database.SqlQueryRaw<long?>(
                "SELECT CAST(SUB_PART AS SIGNED) AS `Value` FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Clients' AND INDEX_NAME = 'IX_Clients_Email'").ToListAsync());
        }
    }

    // The sign-in now compares the column as it is stored, so the index can be used. The column's collation (the
    // database default for utf8mb4) ignores case, so an address stored with capitals still matches what the sign-in
    // looks for (it lower-cases the typed address); SignInLockout.SameName keeps the exact check after the read.
    [Fact]
    public async Task The_portal_sign_in_compares_the_stored_email_without_lower_and_capitals_still_match()
    {
        var controller = Lock583.Read(@"src\IPRO.Web\Controllers\ClientPortalAccountController.cs");
        Assert.Contains(".Where(c => c.Email == normalizedEmail && c.PortalPasswordHash != null)", controller);
        Assert.DoesNotContain("c.Email.ToLower()", controller);
        Assert.Contains(".Where(c => SignInLockout.SameName(c.Email, normalizedEmail))", controller);

        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, $"b16n-{Guid.NewGuid():N}"[..20], "adviser.b16n@example.com");
        await using var db = testDb.CreateContext();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE `Clients` MODIFY COLUMN `Email` longtext CHARACTER SET utf8mb4 NOT NULL");
        await StartupSchemaRepair.EnsureClientPortalSchemaAsync(db);
        db.Clients.Add(new Client { AgentUserId = agentId, FirstName = "Ann", LastName = "Case", Email = "Ann.Case@Example.COM" });
        await db.SaveChangesAsync();

        const string normalizedEmail = "ann.case@example.com";
        Assert.Equal(1, await db.Clients.CountAsync(c => c.Email == normalizedEmail && c.AgentUserId == agentId));
    }

    // ---------------------------------------------------------------- D02-17

    // The insert of the TrialSettings row gated a one-time backfill that gave every account with no trial end and no
    // active billing a week's trial. A missing row (a restore, a hand clean-up) ran it again on accounts that never
    // had a trial. The step now only makes the row.
    [Fact]
    public async Task A_missing_trial_settings_row_is_made_again_and_no_account_is_given_a_trial()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, $"b16t-{Guid.NewGuid():N}"[..20], "adviser.b16t@example.com");
        await using var db = testDb.CreateContext();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM `TrialSettings`");
        Assert.Null((await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId)).TrialEndsAt);
        Assert.False(await db.Billings.AnyAsync(b => b.AgentUserId == agentId));

        await StartupSchemaRepair.EnsureTrialFeatureSchemaAsync(db);

        Assert.Null((await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId)).TrialEndsAt);
        Assert.Equal(new[] { 1 }, await db.Database.SqlQueryRaw<int>("SELECT `Id` AS `Value` FROM `TrialSettings`").ToListAsync());
        Assert.DoesNotContain("INTERVAL 7 DAY", Lock583.Read(@"src\IPRO.DataAccess\StartupSchemaRepair.cs"));
    }

    // ---------------------------------------------------------------- helpers (as TenthBatch683SiteTests has them)

    private static string IndexName(string table, string column) => $"IX_{table}_{column}";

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
}
