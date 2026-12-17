using System;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace IPRO.DataAccess;

// TODO 748 (X05-01): a visitor's double click on a public form made two contacts. Both posts looked for the address,
// both found nobody, and both added one. The adviser's own screens stop that with a lock on the account's row
// (ClientsController.LockContactsAsync), but a public form must never wait long or fail because the adviser is in
// the middle of an import, so it does not take that lock. It takes this one instead: a MySQL named lock
// (GET_LOCK / RELEASE_LOCK) for one adviser and one address, held only while the contact is looked up and, when
// there is none, added and saved. The second post waits a moment for the first, then finds the first one's contact.
//
// Three rules, the same ones SeedGuard and StartupGuard keep:
//   - a named lock belongs to the database session, so the context's connection is opened here and stays open
//     until the lock is given back;
//   - the command that waits for the lock is allowed to run longer than the wait;
//   - when the lock does not come (the wait ran out, or the database gave an error) the form goes on WITHOUT it,
//     as it did before this lock existed, and one Warning is logged. The address is never written to the log.
public static class PublicContactLock
{
    // How long a post waits for the other post of the same address. The holder only looks up and saves one contact.
    public const int WaitSeconds = 5;

    // 658: the same lock on an adviser's booking calendar, under a name no address can have. Its callers book nothing
    // when it is not held.
    public const string BookingCalendar = "#booking-calendar";

    // MySQL takes a lock name of at most 64 characters. This one is at most 35: the prefix, the adviser's id, and
    // the first 16 hex characters of the SHA-256 of the address (trimmed, lower case), so the name holds no address.
    public static string NameOf(int agentUserId, string? email)
    {
        var address = (email ?? string.Empty).Trim().ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address)))[..16].ToLowerInvariant();
        return $"ipro:pc:{agentUserId}:{hash}";
    }

    // Always answers a lease, held or not; disposing it gives the lock back (and closes the connection when it was
    // opened here). The caller looks the contact up AFTER this returns and saves a new one BEFORE disposing.
    public static async Task<Lease> AcquireAsync(IPRODbContext db, int agentUserId, string? email, ILogger? logger, int waitSeconds = WaitSeconds)
    {
        var name = NameOf(agentUserId, email);
        var connection = db.Database.GetDbConnection();
        var opened = false;
        var held = false;
        try
        {
            if (connection.State != ConnectionState.Open)
            {
                await ConnectionReopen.OpenAsync(connection);   // 683 (DRV-1): a broken connection is closed first
                opened = true;
            }
            held = await GetAsync(db, connection, name, waitSeconds);
            if (!held)
            {
                logger?.LogWarning(
                    "The public contact lock for adviser {AgentId} did not come free in {Seconds}s; the form goes on without it.",
                    agentUserId, waitSeconds);
            }
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or TimeoutException)
        {
            held = false;
            logger?.LogWarning(ex,
                "The public contact lock for adviser {AgentId} could not be asked for; the form goes on without it.",
                agentUserId);
        }

        if (!held && opened)
        {
            // Nothing is held, so nothing needs this session kept: the context opens the connection again itself.
            try { await connection.CloseAsync(); } catch (DbException) { /* closing is best effort */ }
            opened = false;
        }
        return new Lease(db, connection, name, held, opened, agentUserId, logger);
    }

    public sealed class Lease : IAsyncDisposable
    {
        private readonly IPRODbContext _db;
        private readonly DbConnection _connection;
        private readonly string _name;
        private readonly bool _opened;
        private readonly int _agentUserId;
        private readonly ILogger? _logger;
        private int _disposed;

        internal Lease(IPRODbContext db, DbConnection connection, string name, bool held, bool opened, int agentUserId, ILogger? logger)
        {
            _db = db;
            _connection = connection;
            _name = name;
            Held = held;
            _opened = opened;
            _agentUserId = agentUserId;
            _logger = logger;
        }

        // False when the form went on without the lock.
        public bool Held { get; }

        // Safe to call more than once: a form gives the lock back as soon as the contact is saved, and the
        // "await using" that guards every other way out of the action disposes it again.
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                if (Held && _connection.State == ConnectionState.Open) await ReleaseAsync(_db, _connection, _name);
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException or TimeoutException)
            {
                _logger?.LogWarning(ex,
                    "The public contact lock for adviser {AgentId} could not be given back; it ends with the connection.",
                    _agentUserId);
            }
            finally
            {
                if (_opened)
                {
                    try { await _connection.CloseAsync(); } catch (DbException) { /* closing is best effort */ }
                }
            }
        }
    }

    private static async Task<bool> GetAsync(IPRODbContext db, DbConnection connection, string name, int waitSeconds)
    {
        await using var command = NewCommand(db, connection);
        command.CommandText = "SELECT GET_LOCK(@name, @timeoutSeconds)";
        // The command outlives the wait (W10-14), so a busy lock ends as "not held" and not as a time-out error.
        command.CommandTimeout = StartupGuard.LockCommandTimeoutSeconds(waitSeconds);
        AddParameter(command, "@name", name);
        AddParameter(command, "@timeoutSeconds", waitSeconds);
        var result = await command.ExecuteScalarAsync();
        // 1 = acquired, 0 = the wait ran out, NULL = error. Converted, not matched on a CLR type (see SeedGuard).
        return result is not null and not DBNull && Convert.ToInt64(result) == 1L;
    }

    private static async Task ReleaseAsync(IPRODbContext db, DbConnection connection, string name)
    {
        await using var command = NewCommand(db, connection);
        command.CommandText = "SELECT RELEASE_LOCK(@name)";
        AddParameter(command, "@name", name);
        await command.ExecuteScalarAsync();
    }

    // The driver refuses a command that does not carry the connection's open transaction. The public forms have
    // none today; a caller that has one still gets its lock (a named lock is the session's, not the transaction's).
    private static DbCommand NewCommand(IPRODbContext db, DbConnection connection)
    {
        var command = connection.CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        return command;
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
