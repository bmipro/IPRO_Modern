using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace IPRO.DataAccess;

public sealed record DatabaseDumpSummary(string DatabaseName, int Tables, long Rows);

// 474 (2026-09-11): a logical dump of the whole database, written in-process because Linux App
// Service has no mysqldump. For every base table (Hangfire's own tables excluded): DROP, the
// server's CREATE TABLE, then the rows as INSERT statements in batches, every value escaped the way
// the MySQL client would. The result replays into an EMPTY database with plain `mysql < file`.
public static class DatabaseDump
{
    private const int BatchRows = 200;

    // 683 (audit 2026-11-26, DAT-11): one INSERT statement also ends at about this many bytes. A batch was 200 rows
    // whatever their size, and 200 long rows (website pages, newsletters, the recycle bin's snapshots) made one
    // statement larger than the restore will take (the mysql client and the server each refuse a statement over
    // their max_allowed_packet; 16 MB is a common setting), which would only be found on the day of a restore.
    // A single row larger than this still goes out, alone in its statement.
    public const int BatchBytes = 1024 * 1024;

    public static async Task<DatabaseDumpSummary> WriteAsync(IPRODbContext db, TextWriter writer)
    {
        var connection = db.Database.GetDbConnection();
        await ConnectionReopen.OpenAsync(connection);   // 683 (DRV-1): a broken connection is closed first

        // 683 (audit 2026-11-26, D01-13, S01-24): every table is read as the database stood at ONE moment. Each
        // table was read by its own statement, so a client saved while the dump ran could be in the file without
        // their adviser's row, or an invoice without its lines. One read-only transaction with a consistent
        // snapshot (what mysqldump --single-transaction does) gives every SELECT below the same moment and locks
        // nothing. It ends in the finally below; a table whose structure changes while the dump runs (a release
        // starting at that minute) makes MySQL refuse the read, the dump fails and the job's retry takes it again.
        var ownSnapshot = db.Database.CurrentTransaction == null;
        if (ownSnapshot)
        {
            await ExecuteAsync(connection, "SET TRANSACTION ISOLATION LEVEL REPEATABLE READ");
            await ExecuteAsync(connection, SnapshotStatement);
        }
        try
        {
            return await WriteTablesAsync(connection, writer);
        }
        finally
        {
            if (ownSnapshot)
            {
                // Nothing was written, so there is nothing to keep: the snapshot is let go.
                try { await ExecuteAsync(connection, "ROLLBACK"); } catch (Exception) { /* the connection is gone; so is the snapshot */ }
            }
        }
    }

    public const string SnapshotStatement = "START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY";

    private static async Task<DatabaseDumpSummary> WriteTablesAsync(DbConnection connection, TextWriter writer)
    {
        var databaseName = Convert.ToString(await ScalarAsync(connection, "SELECT DATABASE()")) ?? string.Empty;
        var tables = (await StringsAsync(connection,
                "SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'BASE TABLE' ORDER BY TABLE_NAME"))
            .Where(t => !t.StartsWith("Hangfire_", StringComparison.OrdinalIgnoreCase))
            .ToList();

        await writer.WriteLineAsync($"-- IPRO database dump of `{databaseName}`, taken {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC, {tables.Count} tables");
        await writer.WriteLineAsync("-- Replay into an EMPTY database:  mysql -h <host> -u <user> -p --ssl-mode=REQUIRED <database> < this-file.sql");
        await writer.WriteLineAsync("SET NAMES utf8mb4;");
        await writer.WriteLineAsync("SET FOREIGN_KEY_CHECKS=0;");
        await writer.WriteLineAsync("SET UNIQUE_CHECKS=0;");
        await writer.WriteLineAsync("SET SQL_MODE='NO_AUTO_VALUE_ON_ZERO';");

        long rows = 0;
        foreach (var table in tables)
        {
            await writer.WriteLineAsync();
            await writer.WriteLineAsync($"-- {table}");
            await writer.WriteLineAsync($"DROP TABLE IF EXISTS `{table}`;");
            await writer.WriteLineAsync(await CreateTableAsync(connection, table) + ";");
            rows += await WriteRowsAsync(connection, table, writer);
        }

        await writer.WriteLineAsync();
        await writer.WriteLineAsync("SET FOREIGN_KEY_CHECKS=1;");
        await writer.WriteLineAsync("SET UNIQUE_CHECKS=1;");
        await writer.WriteLineAsync($"-- end of dump: {rows} rows");
        await writer.FlushAsync();
        return new DatabaseDumpSummary(databaseName, tables.Count, rows);
    }

    private static async Task<string> CreateTableAsync(DbConnection connection, string table)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SHOW CREATE TABLE `{table}`";
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new InvalidOperationException($"SHOW CREATE TABLE returned nothing for {table}");
        return reader.GetString(1);
    }

    private static async Task<long> WriteRowsAsync(DbConnection connection, string table, TextWriter writer)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM `{table}`";
        command.CommandTimeout = 600;
        await using var reader = await command.ExecuteReaderAsync();

        var columns = new List<string>();
        for (var i = 0; i < reader.FieldCount; i++) columns.Add(reader.GetName(i));
        var header = $"INSERT INTO `{table}` ({string.Join(", ", columns.Select(c => $"`{c}`"))}) VALUES";

        long rows = 0;
        var inBatch = 0;
        long batchBytes = 0;
        var line = new StringBuilder();
        while (await reader.ReadAsync())
        {
            line.Clear();
            line.Append('(');
            for (var i = 0; i < reader.FieldCount; i++)
            {
                if (i > 0) line.Append(", ");
                line.Append(reader.IsDBNull(i) ? "NULL" : Literal(reader.GetValue(i)));
            }
            line.Append(')');
            var values = line.ToString();
            var rowBytes = Encoding.UTF8.GetByteCount(values);

            // 683 (DAT-11): the statement ends at 200 rows, or before the row that would take it past BatchBytes.
            if (inBatch > 0 && (inBatch == BatchRows || batchBytes + rowBytes > BatchBytes))
            {
                await writer.WriteLineAsync(";");
                inBatch = 0;
                batchBytes = 0;
            }
            await writer.WriteAsync(inBatch == 0 ? header + "\n" : ",\n");
            await writer.WriteAsync(values);
            rows++;
            inBatch++;
            batchBytes += rowBytes;
        }
        if (inBatch > 0) await writer.WriteLineAsync(";");
        return rows;
    }

    // A SQL literal for one value, as the mysql client would write it.
    private static string Literal(object value) => value switch
    {
        bool b => b ? "1" : "0",
        byte[] bytes => bytes.Length == 0 ? "''" : "X'" + Convert.ToHexString(bytes) + "'",
        DateTime d => "'" + d.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "'",
        DateTimeOffset o => "'" + o.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "'",
        TimeSpan t => "'" + t.ToString("c", CultureInfo.InvariantCulture) + "'",
        DateOnly dateOnly => "'" + dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "'",
        TimeOnly timeOnly => "'" + timeOnly.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "'",
        Guid g => "'" + g.ToString("D") + "'",
        string s => "'" + Escape(s) + "'",
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        double dbl => dbl.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        _ => "'" + Escape(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty) + "'"
    };

    // 678 (audit 2026-11-24 F-3): escaped the way mysqldump escapes. MySqlHelper.EscapeString escapes only quotes and
    // the backslash, so a NUL or a Ctrl-Z stored in a text column went into the file raw, and the mysql client stops
    // at a NUL ("ASCII '\0' appeared in the statement"), leaving every later table unrestored. Anyone could plant
    // one (a utm_ value in a marketing-site address, a form field). Line breaks are escaped too, so each statement
    // stays on its own lines.
    public static string Escape(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            switch (c)
            {
                case '\0': builder.Append("\\0"); break;
                case '\'': builder.Append("\\'"); break;
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\u001A': builder.Append("\\Z"); break;
                default: builder.Append(c); break;
            }
        }
        return builder.ToString();
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static async Task<List<string>> StringsAsync(DbConnection connection, string sql)
    {
        var values = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) values.Add(reader.GetString(0));
        return values;
    }
}
