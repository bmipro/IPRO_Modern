using System;
using System.Data;
using System.Data.Common;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.DataAccess;

// Startup must not be able to take the site down. (TODO 445, 2026-09-01.)
//
// Both apps run ~30 schema-repair calls (live ALTER TABLE / CREATE TABLE IF NOT EXISTS), a schema
// guard, and a dozen seeders on the main thread before the app listens. On 2026-09-01 a deploy's
// second restart killed the web app mid-DDL; the dead session held a MySQL metadata lock; every
// later startup blocked on it until MySqlConnector's 30s command timeout threw, unhandled -- exit
// 134, five times in a row, production 503 on every path for 24 minutes. The database was healthy
// throughout. Nothing in that sequence needed to stop the site: on an established database every
// repair is a no-op check, and a repair that genuinely cannot run costs one feature a 500 with a
// named reason, not the whole site a 503 with none.
//
// Three rules, applied in Program.cs of BOTH apps:
//
//   1. RunStepAsync wraps every repair and seeder: log it (logger AND stderr, because the container
//      log is readable even when telemetry never flushes), clear the tracker so a failed entity is
//      not re-attempted by the next SaveChanges, continue. Mirrors what the seeders already did.
//   2. EnterAsync holds a MySQL advisory lock for the whole block, so web and admin -- which deploy
//      minutes apart and run the SAME block against the SAME database -- never run repairs
//      concurrently. Unlike SeedGuard, a timeout does NOT skip the work: startup runs regardless,
//      unlocked, with a warning. The connection is held open for the scope so the lock (which is
//      per-connection) and the session variable below are reliable.
//   3. ArmRepairTimeoutsAsync, called AFTER MigrateAsync, makes a blocked DDL fail fast: 15s command
//      timeout and 15s lock_wait_timeout, so a stuck lock costs 15 seconds and a log line, not 30
//      seconds and the process. Deliberately after migrations, so a real future migration is never
//      cut off at 15 seconds.
//
// MigrateAsync itself is deliberately NOT wrapped: refusing to start on a failed migration is the
// one place where "down" beats "up on the wrong schema", and on the incident path (a held lock)
// MigrateAsync is a no-op read that succeeds anyway.
public static class StartupGuard
{
    public const string LockName = "ipro_startup";
    public const int LockWaitSeconds = 90;       // longer than a healthy startup (34-54s observed)
    public const int RepairTimeoutSeconds = 15;

    // 683 (audit 2026-11-26, D02-13): how long a start-up step may spend BUILDING an index or changing a column's
    // type. The 15 seconds above are right for a step that is waiting behind someone else's lock (that wait is
    // bounded by lock_wait_timeout, which stays at 15), and wrong for an ALTER that is working: on a table grown
    // to millions of rows the build was cut off at 15 seconds at every start, so the index never arrived and each
    // start logged the same failed step. Two minutes: well past any build on today's tables, and inside the
    // 230 seconds Azure gives a container to start.
    public const int IndexBuildTimeoutSeconds = 120;

    // 683 (audit 2026-11-26, D02-13; TODO 737 (9)): the longer limit is per ALTER, and nothing bounded the sum: two
    // slow builds of 100 seconds each on top of a 34-54 second start pass Azure's 230 seconds, the container is
    // killed in the middle of the ALTER and the next start does the same. So all the index builds of one start
    // share ONE allowance of IndexBuildTimeoutSeconds. Each build may use what is left of it; once 15 seconds or
    // fewer are left, a build keeps the ordinary 15-second limit, as before the longer limit existed.
    public sealed class IndexBuildBudget
    {
        private readonly int _seconds;
        private long _spentTicks;

        public IndexBuildBudget(int seconds) => _seconds = seconds;

        // Whole seconds left. The time spent is added up exactly and rounded down here, so many short builds do add up.
        public int RemainingSeconds =>
            Math.Max(0, _seconds - (int)Math.Min(int.MaxValue, TimeSpan.FromTicks(System.Threading.Interlocked.Read(ref _spentTicks)).TotalSeconds));

        public void Spend(TimeSpan elapsed)
        {
            if (elapsed > TimeSpan.Zero) System.Threading.Interlocked.Add(ref _spentTicks, elapsed.Ticks);
        }
    }

    // The one allowance of this process: StartupSchemaRepair.EnsureUniqueIndexAsync draws on it.
    public static IndexBuildBudget StartupIndexBuilds { get; } = new(IndexBuildTimeoutSeconds);

    // Runs one ALTER with the longer limit and puts the limit back, whatever happens. This form gives the build an
    // allowance of its own; the start-up repair uses the form below with StartupIndexBuilds.
    public static Task WithIndexBuildTimeoutAsync(IPRODbContext db, Func<Task> alter) =>
        WithIndexBuildTimeoutAsync(db, alter, new IndexBuildBudget(IndexBuildTimeoutSeconds));

    // The same, drawing on a shared allowance: the limit is raised to what is left of it (never above
    // IndexBuildTimeoutSeconds), the time the ALTER took is taken off it, and with RepairTimeoutSeconds or fewer left
    // the limit is not touched at all.
    public static async Task WithIndexBuildTimeoutAsync(IPRODbContext db, Func<Task> alter, IndexBuildBudget budget)
    {
        var before = db.Database.GetCommandTimeout();
        var allowed = Math.Min(IndexBuildTimeoutSeconds, budget.RemainingSeconds);
        var raised = allowed > RepairTimeoutSeconds && (before == null || before.Value < allowed);
        if (raised) db.Database.SetCommandTimeout(allowed);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await alter();
        }
        finally
        {
            budget.Spend(clock.Elapsed);
            if (raised) db.Database.SetCommandTimeout(before);
        }
    }

    public static async Task<bool> RunStepAsync(string name, Func<Task> step, IPRODbContext db, ILogger logger)
    {
        try
        {
            await step();
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Startup] {Step} failed; the app is starting anyway.", name);
            Console.Error.WriteLine($"[Startup:{name}] FAILED: {ex}");
            // A swallowed failure leaves the failed entities TRACKED on this shared DbContext; the
            // next SaveChangesAsync anywhere in the startup scope would re-attempt them and die.
            db.ChangeTracker.Clear();
            return false;
        }
    }

    public static async Task<StartupLease> EnterAsync(IPRODbContext db, ILogger logger)
    {
        var connection = db.Database.GetDbConnection();
        var opened = false;
        try
        {
            if (connection.State != ConnectionState.Open)
            {
                await ConnectionReopen.OpenAsync(connection);   // 683 (DRV-1): a broken connection is closed first
                opened = true;
            }
        }
        catch (Exception ex)
        {
            // No connection means no lock and no session variable; the steps will each fail and be
            // logged individually. Starting anyway is still the right call.
            logger.LogWarning(ex, "[Startup] could not open the startup connection; continuing without the advisory lock.");
            return new StartupLease(connection, held: false, opened: false, logger);
        }

        var held = false;
        try
        {
            held = await AcquireAsync(connection, LockName, LockWaitSeconds);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Startup] advisory lock attempt failed; continuing without it.");
        }

        if (held)
            logger.LogInformation("[Startup] holding advisory lock '{Lock}' for the repair block.", LockName);
        else
            logger.LogWarning("[Startup] another instance held '{Lock}' for {Seconds}s; continuing WITHOUT the lock.", LockName, LockWaitSeconds);
        // 641 (445's follow-up): production keeps Warning and above only, so the line above never reached the
        // container log when the lock WAS held, and a clean start showed only as silence. One plain line on stdout
        // either way, so the container log says positively that the two apps took turns.
        Console.WriteLine(held
            ? $"[Startup] advisory lock '{LockName}' held for the repair block."
            : $"[Startup] advisory lock '{LockName}' NOT held after {LockWaitSeconds}s; repairs ran without it.");

        return new StartupLease(connection, held, opened, logger);
    }

    // After MigrateAsync, never before.
    public static async Task ArmRepairTimeoutsAsync(IPRODbContext db, ILogger logger)
    {
        db.Database.SetCommandTimeout(RepairTimeoutSeconds);
        try
        {
            await db.Database.ExecuteSqlRawAsync($"SET SESSION lock_wait_timeout = {RepairTimeoutSeconds}");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Startup] could not set lock_wait_timeout; the command timeout still bounds a blocked repair.");
        }
    }

    public sealed class StartupLease : IAsyncDisposable
    {
        private readonly DbConnection _connection;
        private readonly bool _opened;
        private readonly ILogger _logger;

        internal StartupLease(DbConnection connection, bool held, bool opened, ILogger logger)
        {
            _connection = connection;
            LockHeld = held;
            _opened = opened;
            _logger = logger;
        }

        public bool LockHeld { get; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (LockHeld) await ReleaseAsync(_connection, LockName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Startup] could not release '{Lock}'; it dies with the connection.", LockName);
            }
            finally
            {
                if (_opened)
                {
                    try { await _connection.CloseAsync(); } catch { /* closing is best effort */ }
                }
            }
        }
    }

    // Same two statements SeedGuard uses; kept local because SeedGuard's semantics (skip on
    // timeout, 30s, "ipro_seed:" prefix) are right for seeders and wrong here.
    private static async Task<bool> AcquireAsync(DbConnection connection, string name, int timeoutSeconds)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT GET_LOCK(@name, @timeoutSeconds)";
        // 683 (audit 2026-11-26, W10-14): the command kept MySqlConnector's 30-second default, so a wait meant to
        // last 90 seconds threw at 30 and startup went on without the lock; the command now outlives the wait.
        command.CommandTimeout = LockCommandTimeoutSeconds(timeoutSeconds);
        AddParameter(command, "@name", name);
        AddParameter(command, "@timeoutSeconds", timeoutSeconds);
        var result = await command.ExecuteScalarAsync();
        // 1 = acquired, 0 = timed out, NULL = error.
        return result is not null and not DBNull && Convert.ToInt64(result) == 1L;
    }

    // A GET_LOCK that waits N seconds needs a command allowed to run longer than N.
    public static int LockCommandTimeoutSeconds(int lockWaitSeconds) => lockWaitSeconds + 10;

    private static async Task ReleaseAsync(DbConnection connection, string name)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT RELEASE_LOCK(@name)";
        AddParameter(command, "@name", name);
        await command.ExecuteScalarAsync();
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
