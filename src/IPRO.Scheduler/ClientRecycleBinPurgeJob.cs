using System.Text.Json;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Utility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// 472 (2026-09-10): removes recycle-bin snapshots past their 30 days, then their files. The order is
// deliberate: a failed file delete leaves an orphaned blob (the recoverable outcome); the reverse
// would leave a snapshot whose documents are already gone.
public class ClientRecycleBinPurgeJob
{
    private readonly IPRODbContext _db;
    private readonly IBlobStorageService _blob;
    private readonly ILogger<ClientRecycleBinPurgeJob> _logger;

    public ClientRecycleBinPurgeJob(IPRODbContext db, IBlobStorageService blob, ILogger<ClientRecycleBinPurgeJob> logger)
    {
        _db = db; _blob = blob; _logger = logger;
    }

    public async Task RunAsync()
    {
        var now = DateTime.UtcNow;
        var expired = await _db.ClientRecycleBinItems.Where(i => i.PurgeAfter <= now).ToListAsync();
        foreach (var item in expired)
        {
            try
            {
                List<string> urls;
                try { urls = JsonSerializer.Deserialize<List<string>>(item.BlobUrlsJson) ?? new List<string>(); }
                catch (JsonException) { urls = new List<string>(); }

                // 678 (audit F-2): the 30 days are over, so the history rows forget the person before the snapshot goes.
                var forgotten = await ClientDataEraser.ForgetAsync(_db, ClientRecycleBin.UnlinkedIds(item.PayloadJson));
                if (forgotten > 0)
                {
                    _logger.LogInformation("Recycle bin purge: item {Id}: {Rows} history row(s) no longer name the deleted contact.", item.Id, forgotten);
                }

                _db.ClientRecycleBinItems.Remove(item);
                await _db.SaveChangesAsync();

                // 683 (audit 2026-11-26, W02-09): a file something still points at is kept. The snapshot's rows
                // are gone by now, so anything that names the file is live: a client restored from another copy
                // of this bin item (two overlapping Deletes made two before this fix), or a document attached
                // elsewhere. Asked per file, in the nightly job, where the time it takes costs no one a page.
                //
                // 683 (D01-10): one question for the item's files, not one per file (twenty queries each). If the
                // question itself fails, every file of the item is kept and named in the log: the bin row is gone
                // by now, so that line is the only record of them.
                var listed = urls.Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
                IReadOnlyList<string> unused;
                var notChecked = 0;
                try
                {
                    unused = await BlobReferences.UnreferencedAsync(_db, listed);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Recycle bin purge: item {Id}: the files could not be checked and were LEFT in storage: {Files}", item.Id, string.Join(" ", listed));
                    unused = Array.Empty<string>();
                    notChecked = listed.Count;
                }
                var removed = 0;
                var kept = listed.Count - unused.Count - notChecked;
                foreach (var url in unused)
                {
                    try
                    {
                        if (await _blob.DeleteAsync(url)) removed++;
                    }
                    catch (Exception ex) { _logger.LogWarning(ex, "Recycle bin purge: could not delete file {Url} for item {Id}", url, item.Id); }
                }
                // 683 (audit 2026-11-26, DAT-9): the line that records an erasure no longer writes the erased
                // person's name into the log, which is kept long after the 30 days. The item and the adviser, by id.
                _logger.LogInformation("Recycle bin purge: item {Id} (agent {AgentId}) removed after {Days} days, {Files}/{Total} file(s) deleted, {Kept} kept (still in use), {NotChecked} left unchecked",
                    item.Id, item.AgentUserId, ClientRecycleBin.RetentionDays, removed, listed.Count, kept, notChecked);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Recycle bin purge failed for item {Id}", item.Id);
            }
        }
        // 683 (audit 2026-11-26, EML-7, EML-8): held Did You Know articles nobody confirmed within the link's life, and
        // sign-up links never pressed that have expired, are removed here once a night (no job of their own).
        try
        {
            var (heldArticles, confirmations) = await SignupConfirmations.SweepAsync(_db, now);
            if (heldArticles + confirmations > 0)
            {
                _logger.LogInformation("Sign-up clean-up: {Articles} held article(s) and {Links} expired confirmation link(s) removed.", heldArticles, confirmations);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sign-up clean-up failed; the next night tries again.");
        }
    }
}
