using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: the eleventh batch, billing, data and the platform. What stands alone
// is here; the rest is tested beside the cases it extends:
//   B01-02   MediumSweepTests (a capped code's claimed slot survives the making of its PayPal plan)
//   B01-08   BillingWave2Tests (the hourly reconcile writes one column, and only on a row that is still Active)
//   B01-10   LostActivation630Tests (the billing banner reads the unpaid invoices in one query)
//   D03-07   TenthBatch683SiteTests (the adviser indexes)
//   D01-01   ClientRecycleBinTests (the bin's files), BuilderBeta585Tests (a real look's pictures), and here (the
//            rules for which of a look's pictures are listed)
//   D01-10   BlobReferenceGuardTests (the eraser), FourthBatch683Tests (the nightly purge)
//   W10-04   EntitlementsMatchPackages641Tests (the menu's one question)
//   D02-05   here
// The three helpers under the class are shared by those tests.
public class EleventhBatch683DataTests
{
    // ---------------------------------------------------------------- D02-05

    // 683 (D02-05): Repository.Update marked every column of a row modified, also of a row the context had read
    // itself, so the save wrote the whole row as it was read: over whatever another request, a webhook or a job
    // had written since. A row the context holds is now saved by change tracking: only what changed is written.
    [Fact]
    public async Task Update_on_a_row_the_context_read_writes_only_what_changed_and_leaves_another_writers_column_alone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedCodeAsync(testDb, "D0205A", description: "as seeded", redeemed: 0);

        await using var first = testDb.CreateContext();
        await using var second = testDb.CreateContext();
        var repository = new Repository<PromotionCode>(first);
        var held = await repository.GetByIdAsync(id);
        Assert.NotNull(held);

        // Nothing changed: Update marks nothing, and the save sends nothing.
        repository.Update(held!);
        Assert.Equal(EntityState.Unchanged, first.Entry(held!).State);
        Assert.Equal(0, await first.SaveChangesAsync());

        // Another request claims a place on the code, as checkout does: one statement of its own.
        Assert.Equal(1, await second.PromotionCodes.Where(p => p.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.RedemptionCount, p => p.RedemptionCount + 1)));

        // The first request, which read the row before that, changes another column and saves.
        held!.Description = "edited";
        repository.Update(held);
        Assert.Equal(EntityState.Modified, first.Entry(held).State);
        Assert.Equal(new[] { nameof(PromotionCode.Description) },
            first.Entry(held).Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name).ToArray());
        Assert.Equal(1, await first.SaveChangesAsync());

        await using var after = testDb.CreateContext();
        var row = await after.PromotionCodes.AsNoTracking().SingleAsync(p => p.Id == id);
        Assert.Equal("edited", row.Description);
        Assert.Equal(1, row.RedemptionCount);   // it read 0 before the fix: the claim was written over
        Assert.Equal(5, row.MaxRedemptions);
        Assert.True(row.IsActive);
    }

    // 683 (D02-05): what is unchanged. An entity from outside the context (built from a posted form, read without
    // tracking, or let go by ChangeTracker.Clear, as the billing jobs do between rows) is still attached and
    // written whole: without that, a job that cleared its tracker would save nothing at all.
    [Fact]
    public async Task Update_on_an_entity_from_outside_the_context_still_writes_the_whole_row()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedCodeAsync(testDb, "D0205B", description: "as seeded", redeemed: 3);

        // Built from a form: never read by this context.
        await using (var db = testDb.CreateContext())
        {
            var posted = new PromotionCode
            {
                Id = id, Code = "D0205B", Description = "posted", IsActive = false, MaxRedemptions = 9, RedemptionCount = 7,
                RecurringDiscountType = PromoDiscountType.FlatAmountOff, RecurringDiscountValue = 12m
            };
            var repository = new Repository<PromotionCode>(db);
            Assert.Equal(EntityState.Detached, db.Entry(posted).State);
            repository.Update(posted);
            Assert.Equal(EntityState.Modified, db.Entry(posted).State);
            Assert.Equal(1, await db.SaveChangesAsync());
        }
        await using (var check = testDb.CreateContext())
        {
            var row = await check.PromotionCodes.AsNoTracking().SingleAsync(p => p.Id == id);
            Assert.Equal(("posted", false, (int?)9, 7, PromoDiscountType.FlatAmountOff, 12m),
                (row.Description, row.IsActive, row.MaxRedemptions, row.RedemptionCount, row.RecurringDiscountType, row.RecurringDiscountValue));
        }

        // Read by the context, then let go by ChangeTracker.Clear: saved when Update is called, as before.
        await using (var db = testDb.CreateContext())
        {
            var repository = new Repository<PromotionCode>(db);
            var read = await repository.GetByIdAsync(id);
            db.ChangeTracker.Clear();
            Assert.Equal(EntityState.Detached, db.Entry(read!).State);
            read!.Description = "after a clear";
            repository.Update(read);
            Assert.Equal(1, await db.SaveChangesAsync());
        }
        // Read without tracking: the same.
        await using (var db = testDb.CreateContext())
        {
            var untracked = await db.PromotionCodes.AsNoTracking().SingleAsync(p => p.Id == id);
            Assert.Equal("after a clear", untracked.Description);
            untracked.RedemptionCount = 8;
            new Repository<PromotionCode>(db).Update(untracked);
            Assert.Equal(1, await db.SaveChangesAsync());
        }
        await using (var check = testDb.CreateContext())
        {
            var row = await check.PromotionCodes.AsNoTracking().SingleAsync(p => p.Id == id);
            Assert.Equal(("after a clear", 8, (int?)9), (row.Description, row.RedemptionCount, row.MaxRedemptions));
        }
    }

    private static async Task<int> SeedCodeAsync(TestDatabase testDb, string code, string description, int redeemed)
    {
        await using var db = testDb.CreateContext();
        var promo = new PromotionCode
        {
            Code = code, Description = description, IsActive = true, MaxRedemptions = 5, RedemptionCount = redeemed,
            RecurringDiscountType = PromoDiscountType.PercentOff, RecurringDiscountValue = 50m
        };
        db.Add(promo);
        await db.SaveChangesAsync();
        return promo.Id;
    }

    // ---------------------------------------------------------------- D01-01 (which of a look's pictures)

    // 683 (D01-01): a Template Builder look that is open holds pictures named only in its own file map: the ones
    // it made for itself, with no row of the media library. The erasure deletes the look's row, so it lists those
    // files first. Only those: a look that was dropped has had its files removed already, a picture with a
    // media-library row is listed through that row, a picture the look only linked was never its own, and a file
    // outside the website's own container is not touched. A file map that cannot be read stops nothing.
    [Fact]
    public async Task Of_a_looks_pictures_the_eraser_lists_the_ones_an_open_look_made_for_itself()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "look");
        var otherId = await SeedAdviserAsync(db, "otherlook");
        const string media = "https://iprostorageprod.blob.core.windows.net/website-media/";
        var ownPicture = media + "look-own.png";
        var secondOwn = media + "look-own-2.png";
        var inLibrary = media + "look-in-library.png";
        var onlyLinked = media + "look-linked.png";
        var elsewhere = "https://iprostorageprod.blob.core.windows.net/starter-content/look-elsewhere.png";
        var ofADroppedLook = media + "dropped-look.png";
        var ofAWaitingPackage = media + "waiting-package.png";
        var ofAnotherAdviser = media + "another-advisers-look.png";

        db.Add(Import(agentId, WebsiteBuilderImportStatus.Preview,
            new BuilderImportService.StoredImage("assets/own.png", ownPicture, 0, true, "sha-own", 10),
            new BuilderImportService.StoredImage("assets/own-2.png", secondOwn, 0, true, "sha-own-2", 10),
            new BuilderImportService.StoredImage("assets/library.png", inLibrary, 41, true, "sha-library", 10),
            new BuilderImportService.StoredImage("assets/linked.png", onlyLinked, 0, false, "sha-linked", 10),
            new BuilderImportService.StoredImage("assets/elsewhere.png", elsewhere, 0, true, "sha-elsewhere", 10)));
        db.Add(Import(agentId, WebsiteBuilderImportStatus.Discarded,
            new BuilderImportService.StoredImage("assets/dropped.png", ofADroppedLook, 0, true, "sha-dropped", 10)));
        db.Add(Import(agentId, WebsiteBuilderImportStatus.Pending,
            new BuilderImportService.StoredImage("assets/waiting.png", ofAWaitingPackage, 0, true, "sha-waiting", 10)));
        db.Add(Import(otherId, WebsiteBuilderImportStatus.Preview,
            new BuilderImportService.StoredImage("assets/other.png", ofAnotherAdviser, 0, true, "sha-other", 10)));
        // File maps that are not a list of pictures: passed over.
        var unreadable = Import(agentId, WebsiteBuilderImportStatus.Preview);
        unreadable.AssetMapJson = "{not a list";
        var notAList = Import(agentId, WebsiteBuilderImportStatus.Preview);
        notAList.AssetMapJson = "{\"Url\":\"" + media + "an-object-not-a-list.png\",\"Created\":true,\"MediaAssetId\":0}";
        var oddItems = Import(agentId, WebsiteBuilderImportStatus.Preview);
        oddItems.AssetMapJson = "[7,\"text\",null,{\"Created\":true,\"MediaAssetId\":0},{\"Url\":17,\"Created\":true,\"MediaAssetId\":0}]";
        db.AddRange(unreadable, notAList, oddItems);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var plan = await AgentDataEraser.PreviewAsync(db, agentId);
        Assert.Equal(new[] { secondOwn, ownPicture }.OrderBy(u => u, StringComparer.Ordinal), plan.Blobs.OrderBy(u => u, StringComparer.Ordinal));

        var report = await AgentDataEraser.EraseAsync(db, agentId);
        Assert.Equal(new[] { secondOwn, ownPicture }.OrderBy(u => u, StringComparer.Ordinal), report.Blobs.OrderBy(u => u, StringComparer.Ordinal));
        Assert.Empty(report.SharedBlobsKept);
        Assert.Empty(report.BlobsNotChecked);
        Assert.False(await db.WebsiteBuilderImports.AsNoTracking().AnyAsync(i => i.AgentUserId == agentId));
        Assert.Equal(1, await db.WebsiteBuilderImports.AsNoTracking().CountAsync(i => i.AgentUserId == otherId));
    }

    private static WebsiteBuilderImport Import(int agentId, string status, params BuilderImportService.StoredImage[] images) => new()
    {
        AgentUserId = agentId, AgentWebsiteId = 0, Status = status, FileName = WebsiteBuilderImportSources.LookFileName,
        Source = WebsiteBuilderImportSources.Customer, TemplateName = "Look", TemplateJson = "{}",
        // Written as BuilderImportService writes it.
        AssetMapJson = JsonSerializer.Serialize(images.ToList())
    };

    private static async Task<int> SeedAdviserAsync(IPRODbContext db, string tag)
    {
        var rule = new BillingRule { PackageName = $"E11-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"{tag}-{Guid.NewGuid():N}"[..20], Email = $"{tag}@example.test", FirstName = tag, LastName = "Eleven",
            DomainName = $"{tag}-{Guid.NewGuid():N}"[..24], PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    // ---------------------------------------------------------------- the helpers, tested

    // The counter the "no more queries with more data" tests rest on: it counts what one connection sends, raw
    // commands as well as EF's, and not its own readings.
    [Fact]
    public async Task The_statement_counter_counts_what_one_connection_sends()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        Assert.Equal(0L, await SessionStatements683.CountAsync(db, () => Task.CompletedTask));
        Assert.Equal(3L, await SessionStatements683.CountAsync(db, async () =>
        {
            await db.Database.ExecuteSqlRawAsync("SELECT 1");
            Assert.False(await db.AgentUsers.AsNoTracking().AnyAsync());
            await using var raw = db.Database.GetDbConnection().CreateCommand();
            raw.CommandText = "SELECT 2";
            await raw.ExecuteScalarAsync();
        }));
    }

    // A question about files that the database refuses: BlobReferences lets the error out (it is neither "no such
    // table" nor "no such column"), which is what the eraser and the nightly purge must survive.
    [Fact]
    public async Task A_file_check_made_to_fail_fails_with_an_error_of_the_database()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        Assert.False(await BlobReferences.IsReferencedAsync(db, "https://iprostorageprod.blob.core.windows.net/article-media/asked.jpg"));

        await BrokenFileCheck683.BreakAsync(testDb);

        await Assert.ThrowsAsync<MySqlConnector.MySqlException>(() =>
            BlobReferences.UnreferencedAsync(db, new[] { "https://iprostorageprod.blob.core.windows.net/article-media/asked.jpg" }));
    }
}

// The statements one connection has sent to MySQL (the session's own Questions counter), for tests that say "this
// takes no more queries when there is more data". It sees raw commands as well as EF's. The connection is opened
// here and stays open for the life of the context: a connection taken from the pool again would start a new count.
internal static class SessionStatements683
{
    public static async Task<long> ReadAsync(IPRODbContext db)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await db.Database.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SHOW SESSION STATUS LIKE 'Questions'";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "MySQL gave no Questions counter for the session");
        return Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
    }

    // How many statements the work sent on this context's connection.
    public static async Task<long> CountAsync(IPRODbContext db, Func<Task> work)
    {
        var before = await ReadAsync(db);
        await work();
        return await ReadAsync(db) - before - 1;   // the second reading is a statement too
    }
}

// Makes every "is this file still used?" question fail with an error of the database, as a time-out would: one of
// the tables BlobReferences reads (the starter library's blocks, which no adviser's erasure or bin item touches
// after its first read) becomes a view of a table that is gone. MySQL answers a read of it with error 1356.
internal static class BrokenFileCheck683
{
    public static async Task BreakAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();
        await db.Database.ExecuteSqlRawAsync("SET FOREIGN_KEY_CHECKS = 0; DROP TABLE IF EXISTS `WebsiteStarterBlocks`; SET FOREIGN_KEY_CHECKS = 1;");
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE `gone_683` (`ImageUrl` varchar(200) NULL)");
        await db.Database.ExecuteSqlRawAsync("CREATE VIEW `WebsiteStarterBlocks` AS SELECT `ImageUrl` FROM `gone_683`");
        await db.Database.ExecuteSqlRawAsync("DROP TABLE `gone_683`");
    }
}

// Runs something once, the moment a transaction of the context has committed: what another request does between an
// erasure's commit and the checks that follow it. A context that has it is made with ContextAsync.
internal sealed class AfterCommit683 : DbTransactionInterceptor
{
    private readonly Func<Task> _then;
    private int _ran;

    public AfterCommit683(Func<Task> then) => _then = then;

    public bool Ran => Volatile.Read(ref _ran) == 1;

    public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _ran, 1) == 0) await _then();
    }

    // A context on the same database as the given one, with this interceptor.
    public IPRODbContext Context(IPRODbContext like) => new(
        new DbContextOptionsBuilder<IPRODbContext>()
            .UseMySql(like.Database.GetConnectionString()!, new MySqlServerVersion(new Version(8, 0, 36)))
            .AddInterceptors(this)
            .Options);
}
