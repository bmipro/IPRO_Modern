using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MySqlConnector;

namespace IPRO.DataAccess;

// The blob family's SAFE subset (A5-H11/H12/H14). The original design — a reference-index table
// plus an orphan sweep that deletes — was rejected after an adversarial pass: the sweep would have
// destroyed images still live in ALREADY-DELIVERED mail, because an index over database rows
// cannot see a newsletter photo sitting in someone's inbox. What ships instead can only ever keep
// MORE files than today:
//
//   - IsReferencedAsync / CountReferencesAsync: a LIVE query over every column known to hold a
//     blob URL (directly, or embedded in stored HTML/JSON). No index to maintain, no write hooks
//     to forget — the database itself is asked at the moment of the decision.
//   - The image-delete sites that used to delete UNCONDITIONALLY now ask first, and keep the file
//     when anything still references it. A kept file is at worst a few hundred kilobytes of
//     storage (measured: the whole account holds 17 MB); a destroyed shared file is another
//     agent's broken page or a blank image in delivered mail, with no undo.
//   - The orphan sweep exists ONLY as a report (Admin), because "referenced by no row" still does
//     not prove "referenced by no delivered email". A human reads the report; nothing deletes.
//
// Deliberately NOT here: per-record documents (AgentDocuments/PortalDocuments blobs deleted with
// their own record) — the blob IS the record's file, never shared imagery. Erasure keeps its own
// ownership-anchored collection and uses this class only as the final cross-agent keep check.
public static class BlobReferences
{
    // Every column that stores a blob URL directly. Adding an image-URL column to the schema means
    // adding it here, or the new column's references are invisible to the keep check and the report.
    public static readonly IReadOnlyList<(string Table, string Column)> UrlColumns = new[]
    {
        ("AgentUsers",             "PhotoUrl"),
        ("StockPictures",          "Url"),          // 780: the shared library; an adviser who used one and removes it must not delete it
        ("StockPictures",          "BannerUrl"),
        ("AgentWebsites",          "LogoUrl"),
        ("WebsiteMediaAssets",     "BlobUrl"),
        ("AgentDocuments",         "BlobUrl"),
        ("PortalDocuments",        "BlobUrl"),
        ("Articles",               "ImageUrl"),
        ("WebsiteStarterArticles", "ImageUrl"),
        ("WebsiteStarterBlocks",   "ImageUrl"),
        ("ECardDesigns",           "ImageUrl"),
        ("NewsLetters",            "BannerUrl"),
        // 683 (audit 2026-11-26, D01-05): an article added to a newsletter from the library is copied into the
        // newsletter's own article rows, picture address included, and the email is built from those rows when it
        // is sent. Nothing here looked at them, so replacing the article's cover or deleting the article deleted
        // a picture a scheduled or delivered newsletter still showed.
        ("NewsLetterArticles",     "ImageUrl"),
        // 683 (audit 2026-11-26, W08-09, review of batch 12): a section's own picture. A section of a website was
        // read for its settings only (below), and its picture field takes any http(s) address: a gallery photo's
        // address pasted in as another section's picture was "used by nothing", so deleting the gallery (which
        // now deletes its photos) would have taken that section's picture with it.
        ("WebsiteContentBlocks",   "ImageUrl")
    };

    // Stored HTML/JSON that can EMBED a blob URL: newsletter and drip bodies (image tags), article
    // content, e-letter bodies, and block settings (gallery images live inside SettingsJson).
    public static readonly IReadOnlyList<(string Table, string Column)> ContentColumns = new[]
    {
        ("NewsLetters",          "HtmlBody"),
        ("NewsLetterArticles",   "Content"),   // 683 (D01-05): pictures inside a copied article's text
        ("DripCampaignSteps",    "HtmlBody"),
        ("Articles",             "Content"),
        ("ELetters",             "Body"),
        ("WebsiteContentBlocks", "SettingsJson"),
        // 683 (W08-09, review of batch 12): and a section's text, where an address can be typed or pasted.
        ("WebsiteContentBlocks", "Body"),
        // 572: the site as it was before a Template Builder package replaced it, kept so it can be
        // put back. A picture only that copy still names must outlive a tidy-up of the media library,
        // or putting the site back would bring back dead pictures. The copy is cleared once used.
        ("WebsiteBuilderImports", "SnapshotJson"),
        // 574: so does the newest hand-over of a site. Its package comes back naming pictures by
        // their content, and an unchanged one is linked to the file it had: that file must still be
        // there. (An older hand-over's list is emptied when a newer one is recorded.)
        ("WebsiteBuilderHandovers", "DeliveredJson"),
        // 576: and the sections it sent out as locked boxes. A gallery deleted in iPro while its
        // package is out comes back with the return, so its pictures must still be there.
        ("WebsiteBuilderHandovers", "HostSectionsJson"),
        // 779-03: the files of a client in Recently Deleted. Their rows are gone for the 30 days and only this list
        // names the files, so the storage report showed them as used by nothing, and a clean-up made from the report
        // would have deleted what a restore still needs.
        ("ClientRecycleBinItems", "BlobUrlsJson")
    };

    // The containers this application owns, and what each holds. The report enumerates exactly
    // these — an unknown container is a finding in itself, not something to scan silently.
    public static readonly IReadOnlyList<(string Container, string Holds)> Containers = new[]
    {
        ("agent-photos",     "Agent profile photos (also embedded in newsletter footers)"),
        ("agent-logos",      "Website logos"),
        ("agent-documents",  "Agent document library"),
        ("portal-documents", "Client portal documents and invoices"),
        ("article-media",    "Article images (copied by reference into newsletters)"),
        ("website-media",    "Website page media assets"),
        ("website-gallery",  "Gallery block images"),
        // M18 (audit): both existed and were uploaded to, but were missing from this enumeration
        // -- so the orphan report silently never scanned them. The URL columns that reference
        // them (ECardDesigns.ImageUrl, WebsiteStarterBlocks/Articles.ImageUrl) were registered
        // all along; only the report's container list was blind.
        ("ecard-art",        "E-card artwork designs (SuperAdmin-managed)"),
        ("starter-content",  "Starter library images (SuperAdmin-managed)")
    };

    // 635: containers the application owns whose files no row names, because they are not pictures
    // or documents at all. The report shows them (an unknown container is still a finding, M18) but
    // never scans them for "unreferenced" files: every file in them is unreferenced by design, and
    // listing each as such would invite a human to delete a file that must never be deleted.
    public static readonly IReadOnlyList<(string Container, string Holds)> NotScannedContainers = new[]
    {
        ("data-protection-keys", "Second copy of the portal's sign-in key ring (635). Every file is needed: never delete one.")
    };

    public static async Task<bool> IsReferencedAsync(IPRODbContext db, string? blobUrl, CancellationToken ct = default) =>
        await CountReferencesAsync(db, blobUrl, ct) > 0;

    // How many rows still point at this URL: exact matches on the URL columns plus substring
    // matches inside the content columns. Missing tables are tolerated (fresh databases; same rule
    // as StartupSchemaRepair). A null/empty URL is never "referenced".
    public static async Task<int> CountReferencesAsync(IPRODbContext db, string? blobUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(blobUrl)) return 0;
        var url = blobUrl.Trim();
        return (await CountReferencesAsync(db, new[] { url }, ct))[url];
    }

    // 683 (audit 2026-11-26, W09-03 and A02-10): the same question about MANY addresses, asked once per
    // column, not once per address. Asked one at a time, every file cost 36 round trips (18 look-ups of the
    // schema, 10 exact counts, 8 scans of every tenant's stored text): a draft with 25 new pictures ran 900
    // queries inside each "See it on my site", and the Blob Storage report ran that for every file in storage
    // inside one page request. Here each column is read once for up to UrlsPerQuery addresses, and whether a
    // table or column exists is asked once and remembered. The comparisons are the database's own, exactly as
    // before ("=" on the URL columns, LIKE with the same three spellings on the stored text), so an address is
    // counted as referenced here whenever it was before: this can still only ever keep more files.
    // The answer has every address given (trimmed; blank ones are left out), with 0 for one nothing names.
    public const int UrlsPerQuery = 50;

    public static async Task<IReadOnlyDictionary<string, int>> CountReferencesAsync(IPRODbContext db, IEnumerable<string?> blobUrls, CancellationToken ct = default)
    {
        var urls = blobUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u!.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var totals = urls.ToDictionary(u => u, _ => 0, StringComparer.Ordinal);
        if (urls.Count == 0) return totals;
        var chunks = urls.Chunk(UrlsPerQuery).ToList();

        foreach (var (table, column) in UrlColumns)
        {
            if (!await ExistsAsync(db, table, null, ct)) continue;
            foreach (var chunk in chunks)
            {
                var names = chunk.Select((_, i) => $"@p{i}").ToList();
                var sql = "SELECT " + string.Join(", ", names.Select(n => $"COALESCE(SUM(`{column}` = {n}), 0)"))
                          + $" FROM `{table}` WHERE `{column}` IN (" + string.Join(", ", names) + ")";
                var counts = await CountsAsync(db, table, null, sql, chunk.Length, ct, chunk.Select((u, i) => new MySqlParameter($"@p{i}", u)).ToArray());
                if (counts == null) break;   // the table went away since it was last seen: as if it were not there
                for (var i = 0; i < chunk.Length; i++) totals[chunk[i]] += counts[i];
            }
        }

        // LIKE with explicit escaping: a URL containing % or _ (rare but legal in query strings)
        // must match itself, not act as a wildcard.
        // 576: and the address is looked for in every spelling stored JSON gives it (Spellings).
        foreach (var (table, column) in ContentColumns)
        {
            // The column, not only its table: one of these is added to an existing table by a
            // start-up step (576), and a step that failed once must not make every "is this file
            // still used?" question fail with it.
            if (!await ExistsAsync(db, table, column, ct)) continue;
            foreach (var chunk in chunks)
            {
                var sums = new List<string>();
                var parameters = new List<MySqlParameter>();
                for (var i = 0; i < chunk.Length; i++)
                {
                    var spellings = Spellings(chunk[i]);
                    sums.Add("COALESCE(SUM(" + string.Join(" OR ", spellings.Select((_, j) => $"`{column}` LIKE @p{i}_{j} ESCAPE '\\\\'")) + "), 0)");
                    parameters.AddRange(spellings.Select((spelling, j) =>
                        new MySqlParameter($"@p{i}_{j}", "%" + spelling.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%")));
                }
                var counts = await CountsAsync(db, table, column, "SELECT " + string.Join(", ", sums) + $" FROM `{table}`", chunk.Length, ct, parameters.ToArray());
                if (counts == null) break;
                for (var i = 0; i < chunk.Length; i++) totals[chunk[i]] += counts[i];
            }
        }

        return totals;
    }

    // Of these addresses, the ones nothing names any more (as given; a blank one is never among them).
    public static async Task<IReadOnlyList<string>> UnreferencedAsync(IPRODbContext db, IEnumerable<string?> blobUrls, CancellationToken ct = default)
    {
        var given = blobUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u!).ToList();
        var counts = await CountReferencesAsync(db, given, ct);
        return given.Where(u => counts[u.Trim()] == 0).ToList();
    }

    // An address inside stored JSON is not always written as it is. The settings classes (a gallery's
    // photos, a price list's pictures) use the default JSON writer, which turns an accent and a few
    // other characters into an escape: "Montr\u00E9al.jpg". And settings kept inside another JSON
    // text (the kept copy of a site, a hand-over's record of a locked box) have every backslash
    // doubled. A picture named only in one of those spellings was taken for unused (found by the
    // security audit of 576). All three are looked for: this can only ever keep more files.
    public static IReadOnlyList<string> Spellings(string url)
    {
        var asJson = System.Text.Json.JsonSerializer.Serialize(url);
        var written = asJson[1..^1];
        return new[] { url, written, written.Replace("\\", "\\\\") }.Distinct(StringComparer.Ordinal).ToList();
    }

    // One row of counts, one for each address asked about. Null when the table or column is not there after
    // all (it was dropped since it was last seen): it is forgotten, and the caller goes on as if it never was.
    private static async Task<int[]?> CountsAsync(IPRODbContext db, string table, string? column, string sql, int howMany, CancellationToken ct, MySqlParameter[] parameters)
    {
        var connection = db.Database.GetDbConnection();
        var wasClosed = connection.State != System.Data.ConnectionState.Open;
        if (wasClosed) await ConnectionReopen.OpenAsync(connection, ct);   // 683 (DRV-1): a broken connection is closed first
        try
        {
            await using var command = connection.CreateCommand();
            // The eraser's post-shred re-check runs inside its transaction (A5-M-ERASEATOMIC);
            // a raw command on the same connection must join it or MySqlConnector refuses.
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = sql;
            foreach (var p in parameters) command.Parameters.Add(p);
            var counts = new int[howMany];
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                for (var i = 0; i < howMany; i++) counts[i] = reader.IsDBNull(i) ? 0 : Convert.ToInt32(reader.GetValue(i));
            }
            return counts;
        }
        catch (MySqlException ex) when (ex.ErrorCode is MySqlErrorCode.NoSuchTable or MySqlErrorCode.BadFieldError)
        {
            Seen.TryRemove(Key(connection.Database, table, column), out _);
            return null;
        }
        finally
        {
            if (wasClosed) await connection.CloseAsync();
        }
    }

    // Whether the table (column null) or the column is in this database. A yes is remembered for the life of
    // the process, by database: a table or column is added by a start-up step and never taken away, so asking
    // INFORMATION_SCHEMA 18 times for every address was the largest share of the queries. A no is asked again
    // each time (the start-up step may yet add it).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Seen = new(StringComparer.Ordinal);

    private static string Key(string database, string table, string? column) => $"{database}|{table}|{column}";

    private static async Task<bool> ExistsAsync(IPRODbContext db, string table, string? column, CancellationToken ct)
    {
        var key = Key(db.Database.GetDbConnection().Database, table, column);
        if (Seen.ContainsKey(key)) return true;
        var there = column == null ? await TableExistsAsync(db, table, ct) : await ColumnExistsAsync(db, table, column, ct);
        if (there) Seen[key] = true;
        return there;
    }

    private static async Task<bool> ColumnExistsAsync(IPRODbContext db, string table, string column, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var wasClosed = connection.State != System.Data.ConnectionState.Open;
        if (wasClosed) await ConnectionReopen.OpenAsync(connection, ct);   // 683 (DRV-1): a broken connection is closed first
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText =
                "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @t AND COLUMN_NAME = @c";
            command.Parameters.Add(new MySqlParameter("@t", table));
            command.Parameters.Add(new MySqlParameter("@c", column));
            return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) > 0;
        }
        finally
        {
            if (wasClosed) await connection.CloseAsync();
        }
    }

    private static async Task<bool> TableExistsAsync(IPRODbContext db, string table, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var wasClosed = connection.State != System.Data.ConnectionState.Open;
        if (wasClosed) await ConnectionReopen.OpenAsync(connection, ct);   // 683 (DRV-1): a broken connection is closed first
        try
        {
            await using var command = connection.CreateCommand();
            // The eraser's post-shred re-check runs inside its transaction (A5-M-ERASEATOMIC);
            // a raw command on the same connection must join it or MySqlConnector refuses.
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText =
                "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @t";
            command.Parameters.Add(new MySqlParameter("@t", table));
            return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) > 0;
        }
        finally
        {
            if (wasClosed) await connection.CloseAsync();
        }
    }
}
