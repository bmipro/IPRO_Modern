using System;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// The blob family's safe subset (A5-H11/H12/H14). The property every case here defends: the new
// checks can only ever KEEP MORE FILES than the unconditional deletes they replaced — a file is
// deletable only when nothing in the database references it, directly or inside stored HTML.
public class BlobReferenceGuardTests
{
    private const string Url = "https://iprostorageprod.blob.core.windows.net/article-media/photo-1.jpg";

    [Fact]
    public async Task A_url_referenced_by_a_direct_column_is_referenced()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agent = await SeedAgentAsync(db, "direct");
        db.Add(new Article { AgentUserId = agent.Id, Title = "T", Content = "body", ImageUrl = Url });
        await db.SaveChangesAsync();

        Assert.True(await BlobReferences.IsReferencedAsync(db, Url));
    }

    [Fact]
    public async Task A_url_embedded_only_in_newsletter_html_is_still_referenced()
    {
        // THE A5-H14 case: the image's own row is gone, but a composed newsletter copied the URL
        // into its HTML. The old checks looked at two tables and missed this entirely.
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agent = await SeedAgentAsync(db, "html");
        db.Add(new NewsLetter
        {
            AgentUserId = agent.Id,
            Subject = "August update",
            HtmlBody = $"<p>Hello</p><img src=\"{Url}\" alt=\"\">"
        });
        await db.SaveChangesAsync();

        Assert.True(await BlobReferences.IsReferencedAsync(db, Url));
    }

    [Fact]
    public async Task An_unreferenced_url_is_not_referenced()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        Assert.False(await BlobReferences.IsReferencedAsync(db, Url));
        Assert.False(await BlobReferences.IsReferencedAsync(db, null));
        Assert.False(await BlobReferences.IsReferencedAsync(db, "  "));
    }

    [Fact]
    public async Task Like_wildcards_in_a_url_do_not_cause_false_positives()
    {
        // A URL containing % or _ must match itself literally, not act as a wildcard — otherwise
        // "photo_1" would count "photoX1.jpg" in someone's HTML as a reference (harmless direction)
        // and, worse, a crafted URL could match everything.
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agent = await SeedAgentAsync(db, "like");
        db.Add(new NewsLetter { AgentUserId = agent.Id, Subject = "N", HtmlBody = "<img src=\"https://x/photoX1.jpg\">" });
        await db.SaveChangesAsync();

        Assert.False(await BlobReferences.IsReferencedAsync(db, "https://x/photo_1.jpg"));
        Assert.False(await BlobReferences.IsReferencedAsync(db, "https://x/%1.jpg"));
    }

    [Fact]
    public async Task Erasing_one_agent_keeps_a_file_another_agent_still_uses()
    {
        // THE A5-H12 case: two agents point at the same file (starter provisioning copies shared
        // artwork into every agent's own Article row). Erasing one must not destroy the other's
        // image. Before this fix the "is it shared?" check consulted only the three library tables.
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var erased = await SeedAgentAsync(db, "erased");
        var survivor = await SeedAgentAsync(db, "survivor");
        db.Add(new Article { AgentUserId = erased.Id, Title = "A", Content = "c", ImageUrl = Url });
        db.Add(new Article { AgentUserId = survivor.Id, Title = "B", Content = "c", ImageUrl = Url });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var report = await AgentDataEraser.EraseAsync(db, erased.Id);

        // The file moved from the delete list to the kept list, because the survivor's row —
        // found only after the erased agent's own rows were gone — still references it.
        Assert.DoesNotContain(Url, report.Blobs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Url, report.SharedBlobsKept, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Erasing_an_agent_still_deletes_files_nobody_else_references()
    {
        // The guard must not swing the other way: a file only the erased agent ever used still
        // goes, or erasure stops actually erasing.
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var erased = await SeedAgentAsync(db, "solo");
        var soloUrl = "https://iprostorageprod.blob.core.windows.net/article-media/only-mine.jpg";
        db.Add(new Article { AgentUserId = erased.Id, Title = "A", Content = "c", ImageUrl = soloUrl });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var report = await AgentDataEraser.EraseAsync(db, erased.Id);

        Assert.Contains(soloUrl, report.Blobs, StringComparer.OrdinalIgnoreCase);
    }

    // 683 (D01-03): the "is this file still used?" checks run AFTER the rows are gone for good. One of them
    // failing (a time-out) used to leave the eraser as a failure: the caller wrote "nothing was deleted, use
    // Activate to restore" over an adviser who no longer existed, and the list of files was lost. A check that
    // fails keeps its file and names it; the erasure itself is reported as what it is, done.
    [Fact]
    public async Task A_check_that_fails_after_the_rows_are_gone_keeps_that_file_and_names_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var erased = await SeedAgentAsync(db, "unchecked");
        var survivor = await SeedAgentAsync(db, "other");
        const string timesOut = "https://iprostorageprod.blob.core.windows.net/article-media/check-times-out.jpg";
        const string onlyMine = "https://iprostorageprod.blob.core.windows.net/article-media/checked-only-mine.jpg";
        db.Add(new Article { AgentUserId = erased.Id, Title = "A", Content = "c", ImageUrl = timesOut });
        db.Add(new Article { AgentUserId = erased.Id, Title = "B", Content = "c", ImageUrl = onlyMine });
        db.Add(new Article { AgentUserId = erased.Id, Title = "C", Content = "c", ImageUrl = Url });
        db.Add(new Article { AgentUserId = survivor.Id, Title = "D", Content = "c", ImageUrl = Url });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var asked = new System.Collections.Generic.List<string>();
        var report = await AgentDataEraser.EraseAsync(db, erased.Id, referenceCheck: async (context, url, ct) =>
        {
            asked.Add(url);
            if (url == timesOut) throw new TimeoutException("The Command Timeout expired before the operation completed.");
            return await BlobReferences.IsReferencedAsync(context, url, ct);
        });

        // The erasure happened, and says so: no exception, the adviser's rows are gone, the other adviser's are not.
        Assert.True(report.TotalRows > 0);
        await using var after = testDb.CreateContext();
        Assert.False(await after.AgentUsers.AnyAsync(a => a.Id == erased.Id));
        Assert.False(await after.Articles.AnyAsync(a => a.AgentUserId == erased.Id));
        Assert.Equal(1, await after.Articles.CountAsync(a => a.AgentUserId == survivor.Id));

        // The file whose check failed is kept, and named: not to be deleted, and not claimed to be shared.
        Assert.Equal(new[] { timesOut }, report.BlobsNotChecked);
        Assert.DoesNotContain(timesOut, report.Blobs, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(timesOut, report.SharedBlobsKept, StringComparer.OrdinalIgnoreCase);
        // The checks after the failed one still ran, with their ordinary answers.
        Assert.Contains(timesOut, asked);
        Assert.Contains(onlyMine, report.Blobs, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Url, report.SharedBlobsKept, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(Url, report.Blobs, StringComparer.OrdinalIgnoreCase);
    }

    // 683 (D01-03): with no check given the eraser asks BlobReferences, and nothing is "not checked".
    [Fact]
    public async Task An_ordinary_erasure_reports_no_file_as_not_checked()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var erased = await SeedAgentAsync(db, "plain");
        db.Add(new Article { AgentUserId = erased.Id, Title = "A", Content = "c", ImageUrl = Url });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var report = await AgentDataEraser.EraseAsync(db, erased.Id);

        Assert.Empty(report.BlobsNotChecked);
        Assert.Contains(Url, report.Blobs, StringComparer.OrdinalIgnoreCase);
    }

    // 683 (audit 2026-11-26, D01-10): with no check of its own the eraser asks about its files fifty at a time.
    // The answers are the ones asked file by file gave: of 120 pictures, the 30 another adviser also uses are
    // kept, the 90 nobody else uses are handed over, and none is left unchecked. One address is stored with a
    // space in front (the answers come back under the trimmed address).
    [Fact]
    public async Task An_erasure_of_many_files_asked_about_in_batches_keeps_exactly_the_shared_ones()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var erased = await SeedAgentAsync(db, "many");
        var survivor = await SeedAgentAsync(db, "sharer");
        var all = Enumerable.Range(1, 120).Select(i => $"https://iprostorageprod.blob.core.windows.net/article-media/many-{i}.jpg").ToList();
        var shared = all.Where((_, index) => index % 4 == 0).ToList();   // 30, spread over all three batches
        Assert.Equal(30, shared.Count);
        var padded = " " + shared[0];
        foreach (var url in all)
            db.Add(new Article { AgentUserId = erased.Id, Title = "Mine", Content = "c", ImageUrl = url == shared[0] ? padded : url });
        foreach (var url in shared)
            db.Add(new Article { AgentUserId = survivor.Id, Title = "Theirs", Content = "c", ImageUrl = url });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var report = await AgentDataEraser.EraseAsync(db, erased.Id);

        var expectedKept = shared.Skip(1).Append(padded).OrderBy(u => u, StringComparer.Ordinal).ToList();
        var expectedGone = all.Except(shared).OrderBy(u => u, StringComparer.Ordinal).ToList();
        Assert.Equal(90, expectedGone.Count);
        Assert.Equal(expectedKept, report.SharedBlobsKept.OrderBy(u => u, StringComparer.Ordinal));
        Assert.Equal(expectedGone, report.Blobs.OrderBy(u => u, StringComparer.Ordinal));
        Assert.Empty(report.BlobsNotChecked);
        await using var after = testDb.CreateContext();
        Assert.False(await after.Articles.AnyAsync(a => a.AgentUserId == erased.Id));
        Assert.Equal(30, await after.Articles.CountAsync(a => a.AgentUserId == survivor.Id));
    }

    // 683 (D01-10): the cost. Asked one file at a time (what a check given by the caller still does, and what the
    // eraser did for every erasure) each file is about twenty queries, nine of them reading every adviser's
    // stored text; asked in batches, fifty files are those twenty.
    [Fact]
    public async Task An_erasure_asks_about_its_files_in_batches_not_one_file_at_a_time()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        const int files = 60;
        int inBatchesId, oneAtATimeId;
        await using (var db = testDb.CreateContext())
        {
            var first = await SeedAgentAsync(db, "batches");
            var second = await SeedAgentAsync(db, "onebyone");
            for (var i = 1; i <= files; i++)
            {
                db.Add(new Article { AgentUserId = first.Id, Title = "A", Content = "c", ImageUrl = $"https://iprostorageprod.blob.core.windows.net/article-media/batches-{i}.jpg" });
                db.Add(new Article { AgentUserId = second.Id, Title = "B", Content = "c", ImageUrl = $"https://iprostorageprod.blob.core.windows.net/article-media/onebyone-{i}.jpg" });
            }
            await db.SaveChangesAsync();
            (inBatchesId, oneAtATimeId) = (first.Id, second.Id);
        }

        await using var measured = testDb.CreateContext();
        AgentErasureReport? batched = null, single = null;
        var asked = 0;
        var inBatches = await SessionStatements683.CountAsync(measured, async () => batched = await AgentDataEraser.EraseAsync(measured, inBatchesId));
        var oneAtATime = await SessionStatements683.CountAsync(measured, async () => single = await AgentDataEraser.EraseAsync(measured, oneAtATimeId,
            referenceCheck: (context, url, ct) =>
            {
                asked++;
                return BlobReferences.IsReferencedAsync(context, url, ct);
            }));

        Assert.Equal(files, batched!.Blobs.Count);
        Assert.Equal(files, single!.Blobs.Count);
        Assert.Equal(files, asked);
        Assert.Empty(batched.BlobsNotChecked);
        // Sixty files one at a time are about 1,200 queries; in two batches about 40. The rest of the two
        // erasures is the same work, so the difference is the checks'.
        Assert.True(inBatches + files * 10 < oneAtATime,
            $"erasing an adviser with {files} files took {inBatches} statements asked in batches and {oneAtATime} asked one file at a time");
    }

    // 683 (D01-10, with D01-03's rule): a batch whose question fails keeps ALL its files and names them, and the
    // erasure, which is already done by then, is still reported as done. The question is made to fail the moment
    // the rows are committed, as a database that starts timing out would.
    [Fact]
    public async Task A_batch_whose_question_fails_keeps_all_its_files_and_names_them()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int erasedId, survivorId;
        var mine = Enumerable.Range(1, 60).Select(i => $"https://iprostorageprod.blob.core.windows.net/article-media/unasked-{i}.jpg").ToList();
        await using (var db = testDb.CreateContext())
        {
            var erased = await SeedAgentAsync(db, "unasked");
            var survivor = await SeedAgentAsync(db, "bystander");
            foreach (var url in mine) db.Add(new Article { AgentUserId = erased.Id, Title = "A", Content = "c", ImageUrl = url });
            db.Add(new Article { AgentUserId = survivor.Id, Title = "B", Content = "c", ImageUrl = Url });
            await db.SaveChangesAsync();
            (erasedId, survivorId) = (erased.Id, survivor.Id);
        }

        var breaksTheCheck = new AfterCommit683(() => BrokenFileCheck683.BreakAsync(testDb));
        await using var plain = testDb.CreateContext();
        await using var erasing = breaksTheCheck.Context(plain);

        var report = await AgentDataEraser.EraseAsync(erasing, erasedId);

        Assert.True(breaksTheCheck.Ran, "the check was never made to fail: the test proved nothing");
        // Done, and said to be done: no exception, the adviser's rows gone, the other adviser's not.
        Assert.True(report.TotalRows > 0);
        await using var after = testDb.CreateContext();
        Assert.False(await after.AgentUsers.AnyAsync(a => a.Id == erasedId));
        Assert.False(await after.Articles.AnyAsync(a => a.AgentUserId == erasedId));
        Assert.Equal(1, await after.Articles.CountAsync(a => a.AgentUserId == survivorId));
        // Every file is kept and named: none to be deleted, none claimed to be shared.
        Assert.Equal(mine.OrderBy(u => u, StringComparer.Ordinal), report.BlobsNotChecked.OrderBy(u => u, StringComparer.Ordinal));
        Assert.Empty(report.Blobs);
        Assert.Empty(report.SharedBlobsKept);
    }

    private static async Task<AgentUser> SeedAgentAsync(IPRODbContext db, string tag)
    {
        var rule = new BillingRule { PackageName = $"Pkg-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"{tag}-{Guid.NewGuid():N}"[..20],
            Email = $"{tag}@example.com",
            FirstName = tag,
            LastName = "Blob",
            DomainName = $"{tag}-{Guid.NewGuid():N}"[..24],
            PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent;
    }
}
