using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Utility;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 748 (X05-06), the remainder batch 31 left: a Google Calendar event whose delete failed when the adviser
// deleted its follow-up was only logged, and stayed in the adviser's Google Calendar for good; and the delete
// waited for Google for as long as Google took. Now the delete made while the adviser waits has ten seconds, an
// event not deleted is written to GoogleCalendarPendingDeletes, and GoogleCalendarSyncJob tries it again.
//
// The delete made while the adviser waits is GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync, tested here on
// its own: it never throws, so the adviser's action goes ahead whatever Google does.
public class Remainders748CalendarDeleteTests
{
    private const string Account = "calendar@example.test";

    // ---- the delete made while the adviser waits ---------------------------------------------------------

    [Fact]
    public async Task A_delete_google_refuses_is_written_down_and_does_not_throw()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "inline-a");
        await SeedConnectionAsync(db, provider, agent, Account);
        var google = new StubGoogle { DeleteAnswer = HttpStatusCode.ServiceUnavailable };

        var failure = await GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync(db, google, Tokens(provider), agent, "evt-748-a");

        Assert.IsType<HttpRequestException>(failure);
        var row = Assert.Single(await db.GoogleCalendarPendingDeletes.AsNoTracking().ToListAsync());
        Assert.Equal(agent, row.AgentUserId);
        Assert.Equal("evt-748-a", row.GoogleEventId);
        Assert.Equal("primary", row.GoogleCalendarId);
        Assert.Equal(GoogleCalendarAccountMemory.Hash(agent, Account), row.AccountHash);
        Assert.Equal(0, row.Attempts);
        Assert.Null(row.LastAttemptAt);
        Assert.Equal("Google answered 503", row.LastError);
    }

    [Fact]
    public async Task A_delete_google_does_not_answer_gives_up_at_the_limit_and_is_written_down()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "inline-b");
        await SeedConnectionAsync(db, provider, agent, Account);
        var google = new StubGoogle { DeleteNeverAnswers = true };

        var started = System.Diagnostics.Stopwatch.StartNew();
        var failure = await GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync(db, google, Tokens(provider), agent, "evt-748-b", TimeSpan.FromMilliseconds(300));

        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(8), "The delete waited " + started.Elapsed + " for a Google that does not answer.");
        Assert.Equal(TimeSpan.FromSeconds(10), GoogleCalendarSyncJob.DeleteLimit);
        var row = Assert.Single(await db.GoogleCalendarPendingDeletes.AsNoTracking().ToListAsync());
        Assert.Equal("Google did not answer in time", row.LastError);
    }

    // A token refresh that hangs is the same wait to the adviser: it is under the same limit.
    [Fact]
    public async Task A_token_refresh_google_does_not_answer_is_under_the_same_limit()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "inline-c");
        await SeedConnectionAsync(db, provider, agent, Account, expiresAt: DateTime.UtcNow.AddMinutes(-10));
        var google = new StubGoogle { RefreshNeverAnswers = true };

        var failure = await GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync(db, google, Tokens(provider), agent, "evt-748-c", TimeSpan.FromMilliseconds(300));

        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Empty(google.Deleted);
        Assert.Equal(1, await db.GoogleCalendarPendingDeletes.CountAsync(p => p.AgentUserId == agent && p.GoogleEventId == "evt-748-c"));
    }

    // A stored token that cannot be opened fails before Google is asked (batch 31's own case): written down too.
    [Fact]
    public async Task A_token_that_cannot_be_opened_is_written_down_with_a_reason_of_ipros_own()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "inline-d");
        db.Add(new GoogleCalendarConnection
        {
            AgentUserId = agent, GoogleAccountEmail = Account, EncryptedAccessToken = "not-a-sealed-token",
            EncryptedRefreshToken = "not-a-sealed-token", AccessTokenExpiresAt = DateTime.UtcNow.AddHours(1), IsActive = true
        });
        await db.SaveChangesAsync();

        var failure = await GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync(db, new StubGoogle(), Tokens(provider), agent, "evt-748-d");

        Assert.NotNull(failure);
        var row = Assert.Single(await db.GoogleCalendarPendingDeletes.AsNoTracking().ToListAsync());
        Assert.Equal("The stored Google token could not be opened", row.LastError);
        Assert.DoesNotContain("example.test", row.LastError!);
    }

    [Fact]
    public async Task A_delete_that_works_and_an_adviser_with_no_connection_leave_nothing_behind()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var connected = await SeedAgentAsync(db, "inline-e");
        var notConnected = await SeedAgentAsync(db, "inline-f");
        await SeedConnectionAsync(db, provider, connected, Account);
        var google = new StubGoogle();

        Assert.Null(await GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync(db, google, Tokens(provider), connected, "evt-748-e"));
        Assert.Null(await GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync(db, google, Tokens(provider), notConnected, "evt-748-f"));

        Assert.Equal(new[] { "evt-748-e" }, google.Deleted);
        Assert.False(await db.GoogleCalendarPendingDeletes.AnyAsync());
    }

    // The row is written by its own statement: what the adviser's request has not saved yet is not saved with it.
    [Fact]
    public async Task Writing_the_event_down_does_not_save_the_requests_own_unsaved_work()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "inline-g");
        await SeedConnectionAsync(db, provider, agent, Account);
        var tracked = await db.AgentUsers.SingleAsync(a => a.Id == agent);
        tracked.FirstName = "Unsaved";

        Assert.NotNull(await GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync(db, new StubGoogle { DeleteAnswer = HttpStatusCode.InternalServerError }, Tokens(provider), agent, "evt-748-g"));

        await using var other = testDb.CreateContext();
        Assert.Equal("Calendar", (await other.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agent)).FirstName);
        Assert.Equal(1, await other.GoogleCalendarPendingDeletes.CountAsync());
    }

    // ---- the job's step ------------------------------------------------------------------------------------

    [Fact]
    public async Task The_job_deletes_the_event_and_the_row_once_google_answers()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "job-a");
        await SeedConnectionAsync(db, provider, agent, Account);
        var google = new StubGoogle { DeleteAnswer = HttpStatusCode.ServiceUnavailable };
        Assert.NotNull(await GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync(db, google, Tokens(provider), agent, "evt-748-job"));
        Assert.Equal(1, await db.GoogleCalendarPendingDeletes.CountAsync());

        google.DeleteAnswer = HttpStatusCode.NoContent;   // Google is back
        var log = new ListLogger();
        await NewJob(db, google, provider, new Grant(), log).RunAsync();

        Assert.Equal(new[] { "access-token|primary|evt-748-job" }, google.DeletedWith);
        Assert.False(await db.GoogleCalendarPendingDeletes.AnyAsync());
        Assert.DoesNotContain(log.Lines, l => l.Level >= LogLevel.Warning);
    }

    // 404 (not found) and 410 (already deleted) mean the event is gone: the real service says so, and the job
    // then removes the row. Anything else is a failure the caller sees.
    [Fact]
    public async Task Not_found_and_already_gone_count_as_deleted()
    {
        Assert.True(GoogleCalendarService.DeleteIsDone(HttpStatusCode.NoContent));
        Assert.True(GoogleCalendarService.DeleteIsDone(HttpStatusCode.NotFound));
        Assert.True(GoogleCalendarService.DeleteIsDone(HttpStatusCode.Gone));
        Assert.False(GoogleCalendarService.DeleteIsDone(HttpStatusCode.Unauthorized));
        Assert.False(GoogleCalendarService.DeleteIsDone(HttpStatusCode.TooManyRequests));
        Assert.False(GoogleCalendarService.DeleteIsDone(HttpStatusCode.ServiceUnavailable));

        var web = new StubWeb { DeleteAnswer = HttpStatusCode.NotFound };
        IGoogleCalendarService service = new GoogleCalendarService(web, Options.Create(new GoogleCalendarSettings()), NullLogger<GoogleCalendarService>.Instance);
        await service.DeleteEventOrThrowAsync("access-token", "primary", "evt-gone", CancellationToken.None);
        web.DeleteAnswer = HttpStatusCode.Gone;
        await service.DeleteEventOrThrowAsync("access-token", "primary", "evt-gone", CancellationToken.None);
        web.DeleteAnswer = HttpStatusCode.ServiceUnavailable;
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => service.DeleteEventOrThrowAsync("access-token", "primary", "evt-gone", CancellationToken.None));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.DoesNotContain("answer-text-from-google", refused.Message);

        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "job-b");
        await SeedConnectionAsync(db, provider, agent, Account);
        await SeedPendingAsync(db, agent, "evt-gone", attempts: 3);
        web.DeleteAnswer = HttpStatusCode.NotFound;
        var log = new ListLogger();

        await NewJob(db, service, provider, new Grant(), log).RunAsync();

        Assert.Contains(web.Asked, a => a.StartsWith("DELETE ", StringComparison.Ordinal) && a.EndsWith("/events/evt-gone", StringComparison.Ordinal));
        Assert.False(await db.GoogleCalendarPendingDeletes.AnyAsync());
        Assert.DoesNotContain(log.Lines, l => l.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_try_that_fails_is_counted_and_the_tries_stop_at_the_limit()
    {
        Assert.Equal(8, GoogleCalendarSyncJob.PendingDeleteAttempts);

        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "job-c");
        await SeedConnectionAsync(db, provider, agent, Account);
        var early = await SeedPendingAsync(db, agent, "evt-early", attempts: 0);
        var last = await SeedPendingAsync(db, agent, "evt-last", attempts: GoogleCalendarSyncJob.PendingDeleteAttempts - 1);
        var google = new StubGoogle { DeleteAnswer = HttpStatusCode.ServiceUnavailable };
        var log = new ListLogger();

        await NewJob(db, google, provider, new Grant(), log).RunAsync();

        var kept = Assert.Single(await db.GoogleCalendarPendingDeletes.AsNoTracking().ToListAsync());
        Assert.Equal(early, kept.Id);
        Assert.Equal(1, kept.Attempts);
        Assert.NotNull(kept.LastAttemptAt);
        Assert.Equal("Google answered 503", kept.LastError);
        Assert.False(await db.GoogleCalendarPendingDeletes.AnyAsync(p => p.Id == last));

        var gaveUp = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("evt-last"));
        Assert.Contains($"agent {agent} ", gaveUp.Text);
        Assert.Contains("after 8 tries", gaveUp.Text);
        Assert.DoesNotContain(log.Lines, l => l.Text.Contains("evt-early"));
        Assert.DoesNotContain(log.Lines, l => l.Text.Contains("example.test"));
        // The sync itself still ran for this adviser after the step.
        Assert.NotNull((await db.GoogleCalendarConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == agent)).LastSyncedAt);
    }

    // Eight failed runs in a row, as an outage of two hours gives: the row is there after seven and gone after eight.
    [Fact]
    public async Task Eight_failed_runs_end_the_tries()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "job-d");
        await SeedConnectionAsync(db, provider, agent, Account);
        await SeedPendingAsync(db, agent, "evt-outage", attempts: 0);
        var google = new StubGoogle { DeleteAnswer = HttpStatusCode.BadGateway };

        for (var run = 1; run <= GoogleCalendarSyncJob.PendingDeleteAttempts - 1; run++)
        {
            await NewJob(db, google, provider, new Grant(), new ListLogger()).RunAsync();
            Assert.Equal(run, (await db.GoogleCalendarPendingDeletes.AsNoTracking().SingleAsync()).Attempts);
        }
        await NewJob(db, google, provider, new Grant(), new ListLogger()).RunAsync();

        Assert.False(await db.GoogleCalendarPendingDeletes.AnyAsync());
        Assert.Equal(GoogleCalendarSyncJob.PendingDeleteAttempts, google.DeleteCalls);
    }

    [Fact]
    public async Task A_row_of_an_adviser_who_disconnected_is_dropped_and_google_is_not_asked()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var gone = await SeedAgentAsync(db, "job-e");
        var stays = await SeedAgentAsync(db, "job-f");
        await SeedConnectionAsync(db, provider, stays, Account);
        await SeedPendingAsync(db, gone, "evt-no-connection-1", attempts: 0);
        await SeedPendingAsync(db, gone, "evt-no-connection-2", attempts: 2);
        var google = new StubGoogle();
        var log = new ListLogger();

        await NewJob(db, google, provider, new Grant(), log).RunAsync();

        Assert.False(await db.GoogleCalendarPendingDeletes.AnyAsync());
        Assert.Empty(google.Deleted);
        var warning = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning);
        Assert.Contains($"2 Google Calendar event(s) of agent {gone} ", warning.Text);
        Assert.Contains("no longer connected", warning.Text);
    }

    // Another Google account connected since: its calendar never had the event, and it is not asked about it.
    [Fact]
    public async Task A_row_written_for_another_google_account_is_dropped_and_google_is_not_asked()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "job-g");
        await SeedConnectionAsync(db, provider, agent, "second@example.test");
        await SeedPendingAsync(db, agent, "evt-first-account", attempts: 0, account: "first@example.test");
        var google = new StubGoogle();
        var log = new ListLogger();

        await NewJob(db, google, provider, new Grant(), log).RunAsync();

        Assert.False(await db.GoogleCalendarPendingDeletes.AnyAsync());
        Assert.Empty(google.Deleted);
        var warning = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning);
        Assert.Contains("evt-first-account", warning.Text);
        Assert.DoesNotContain("example.test", warning.Text);
    }

    // The sync's own rule (632, L-4): nothing is asked of Google for a closed account or a package without the
    // sync. Their rows wait, untried and uncounted, and do not take the run's places from the others.
    [Fact]
    public async Task A_paused_advisers_rows_wait_untouched_and_do_not_hold_the_others_up()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var noPackage = await SeedAgentAsync(db, "job-h");
        var closed = await SeedAgentAsync(db, "job-i");
        var open = await SeedAgentAsync(db, "job-j");
        await SeedConnectionAsync(db, provider, noPackage, "one@example.test");
        await SeedConnectionAsync(db, provider, closed, "two@example.test");
        await SeedConnectionAsync(db, provider, open, "three@example.test");
        for (var i = 0; i < GoogleCalendarSyncJob.PendingDeletesPerRun; i++)
        {
            await SeedPendingAsync(db, noPackage, $"evt-paused-{i}", attempts: 0, account: "one@example.test");
        }
        await SeedPendingAsync(db, closed, "evt-closed", attempts: 0, account: "two@example.test");
        await SeedPendingAsync(db, open, "evt-open", attempts: 0, account: "three@example.test");
        await db.AgentUsers.Where(a => a.Id == closed).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, false));
        var google = new StubGoogle();

        await NewJob(db, google, provider, new Grant(except: noPackage), new ListLogger()).RunAsync();

        Assert.Equal(new[] { "evt-open" }, google.Deleted);
        var left = await db.GoogleCalendarPendingDeletes.AsNoTracking().ToListAsync();
        Assert.Equal(GoogleCalendarSyncJob.PendingDeletesPerRun + 1, left.Count);
        Assert.All(left, p => Assert.Equal(0, p.Attempts));
        Assert.All(left, p => Assert.Null(p.LastAttemptAt));
    }

    // A run tries a bounded number, the ones waiting longest first; the rest are tried by the next runs.
    [Fact]
    public async Task A_run_tries_a_bounded_number_oldest_first()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "job-k");
        await SeedConnectionAsync(db, provider, agent, Account);
        var total = GoogleCalendarSyncJob.PendingDeletesPerRun + 3;
        for (var i = 0; i < total; i++)
        {
            // The later the row was added, the longer ago it was written: the order is by time, not by Id.
            await SeedPendingAsync(db, agent, $"evt-{i:00}", attempts: 0, createdAt: DateTime.UtcNow.AddMinutes(-i));
        }
        var google = new StubGoogle();

        await NewJob(db, google, provider, new Grant(), new ListLogger()).RunAsync();

        Assert.Equal(GoogleCalendarSyncJob.PendingDeletesPerRun, google.Deleted.Count);
        Assert.Equal($"evt-{total - 1:00}", google.Deleted[0]);
        var left = await db.GoogleCalendarPendingDeletes.AsNoTracking().OrderBy(p => p.GoogleEventId).Select(p => p.GoogleEventId).ToListAsync();
        Assert.Equal(new[] { "evt-00", "evt-01", "evt-02" }, left);
    }

    // An adviser whose token cannot be had fails the same way for each row: Google is asked for a new token once
    // a run, every row is counted, and the adviser's sync goes on to record its own failed run as before.
    [Fact]
    public async Task A_token_google_will_not_renew_is_asked_for_once_a_run_and_counts_for_each_row()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "job-l");
        await SeedConnectionAsync(db, provider, agent, Account, expiresAt: DateTime.UtcNow.AddMinutes(-10));
        await SeedPendingAsync(db, agent, "evt-t1", attempts: 0);
        await SeedPendingAsync(db, agent, "evt-t2", attempts: 0);
        await SeedPendingAsync(db, agent, "evt-t3", attempts: 0);
        var google = new StubGoogle { RefreshRefused = true };

        await NewJob(db, google, provider, new Grant(), new ListLogger()).RunAsync();

        Assert.Equal(2, google.RefreshCalls);   // once for the three rows, once by the adviser's own sync after it
        Assert.Empty(google.Deleted);
        var rows = await db.GoogleCalendarPendingDeletes.AsNoTracking().ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, p => Assert.Equal(1, p.Attempts));
        Assert.All(rows, p => Assert.Equal("Google did not accept the stored permission", p.LastError));
    }

    // ---- deleting the adviser, and the table itself ------------------------------------------------------

    [Fact]
    public async Task Deleting_the_adviser_leaves_no_row_and_keeps_another_advisers()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var erased = await SeedAgentAsync(db, "erase-a");
        var kept = await SeedAgentAsync(db, "erase-b");
        await SeedPendingAsync(db, erased, "evt-erased", attempts: 1);
        await SeedPendingAsync(db, kept, "evt-kept", attempts: 1);

        await AgentDataEraser.EraseAsync(db, erased);
        db.ChangeTracker.Clear();

        Assert.Equal(new[] { "evt-kept" }, await db.GoogleCalendarPendingDeletes.AsNoTracking().Select(p => p.GoogleEventId).ToListAsync());
        Assert.Contains("GoogleCalendarPendingDeletes", AgentDataEraser.CoveredTables);
    }

    [Fact]
    public async Task Start_up_makes_the_table_on_a_database_without_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "schema");
        await SeedConnectionAsync(db, provider, agent, Account);
        await db.Database.ExecuteSqlRawAsync("DROP TABLE `GoogleCalendarPendingDeletes`");   // production before this deploy

        await StartupSchemaRepair.EnsureClientPortalSchemaAsync(db);
        await StartupSchemaRepair.EnsureClientPortalSchemaAsync(db);

        Assert.NotNull(await GoogleCalendarSyncJob.DeleteEventNowOrLaterAsync(db, new StubGoogle { DeleteAnswer = HttpStatusCode.ServiceUnavailable }, Tokens(provider), agent, "evt-schema"));
        var row = await db.GoogleCalendarPendingDeletes.AsNoTracking().SingleAsync();
        Assert.Equal("evt-schema", row.GoogleEventId);
        var indexes = await db.Database.SqlQueryRaw<string>(
            "SELECT DISTINCT INDEX_NAME AS `Value` FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'GoogleCalendarPendingDeletes'").ToListAsync();
        Assert.Contains("IX_GoogleCalendarPendingDeletes_AgentUserId", indexes);
    }

    // A database where the table is missing (a start-up step that did not run) costs the deletes owed, never the sync.
    [Fact]
    public async Task The_sync_still_runs_when_the_deletes_owed_cannot_be_read()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "no-table");
        await SeedConnectionAsync(db, provider, agent, Account);
        await db.Database.ExecuteSqlRawAsync("DROP TABLE `GoogleCalendarPendingDeletes`");
        var log = new ListLogger();

        await NewJob(db, new StubGoogle(), provider, new Grant(), log).RunAsync();

        Assert.Single(log.Lines, l => l.Level == LogLevel.Error && l.Text.Contains("X05-06"));
        Assert.NotNull((await db.GoogleCalendarConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == agent)).LastSyncedAt);
    }

    // ---- X04-03 ------------------------------------------------------------------------------------------

    // The log line for a stopped-syncing email that was not sent carries the provider's own reason when there is one.
    [Fact]
    public void The_stopped_syncing_emails_log_line_reads_the_providers_reason()
    {
        var job = Read(@"src\IPRO.Scheduler\GoogleCalendarSyncJob.cs");
        Assert.Contains("Profile still shows the notice\", connection.AgentUserId, result.DetailOrMessage);", job);
        Assert.DoesNotContain("connection.AgentUserId, result.Message);", job);
    }

    // ---- harness ----------------------------------------------------------------------------------------

    private static IDataProtector Tokens(IDataProtectionProvider provider) => provider.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1");

    private static GoogleCalendarSyncJob NewJob(IPRODbContext db, IGoogleCalendarService google, IDataProtectionProvider provider,
        IPRO.Business.Interfaces.IPackageEntitlementService entitlements, ListLogger log) =>
        new(db, google, provider, entitlements, log);

    private static async Task<int> SeedAgentAsync(IPRODbContext db, string prefix)
    {
        var agent = new AgentUser
        {
            UserName = $"{prefix}-{Guid.NewGuid():N}"[..20],
            Email = $"{prefix}-{Guid.NewGuid():N}"[..12] + "@example.test",
            FirstName = "Calendar", LastName = "Adviser",
            DomainName = $"{prefix}-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario"
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return agent.Id;
    }

    private static async Task SeedConnectionAsync(IPRODbContext db, IDataProtectionProvider provider, int agentId, string account, DateTime? expiresAt = null)
    {
        var tokens = Tokens(provider);
        db.Add(new GoogleCalendarConnection
        {
            AgentUserId = agentId,
            GoogleAccountEmail = account,
            EncryptedAccessToken = tokens.Protect("access-token"),
            EncryptedRefreshToken = tokens.Protect("refresh-token"),
            AccessTokenExpiresAt = expiresAt ?? DateTime.UtcNow.AddHours(1),
            SyncToken = "sync-0",
            LocalTimesResyncedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task<int> SeedPendingAsync(IPRODbContext db, int agentId, string googleEventId, int attempts, string account = Account, DateTime? createdAt = null)
    {
        var pending = new GoogleCalendarPendingDelete
        {
            AgentUserId = agentId,
            GoogleCalendarId = "primary",
            GoogleEventId = googleEventId,
            AccountHash = GoogleCalendarAccountMemory.Hash(agentId, account),
            Attempts = attempts,
            CreatedAt = createdAt ?? DateTime.UtcNow.AddMinutes(-30),
            LastAttemptAt = null,
            LastError = attempts == 0 ? null : "Google answered 503"
        };
        db.Add(pending);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return pending.Id;
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }

    // Google as the job and the request see it. Deletes answer with DeleteAnswer, as the real service turns
    // Google's status into "gone" or an exception.
    private sealed class StubGoogle : IGoogleCalendarService
    {
        public HttpStatusCode DeleteAnswer { get; set; } = HttpStatusCode.NoContent;
        public bool DeleteNeverAnswers { get; init; }
        public bool RefreshNeverAnswers { get; init; }
        public bool RefreshRefused { get; init; }
        public int DeleteCalls { get; private set; }
        public int RefreshCalls { get; private set; }
        public List<string> Deleted { get; } = new();
        public List<string> DeletedWith { get; } = new();

        public string BuildAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri) => throw new NotSupportedException();
        public Task<(string AccessToken, DateTime ExpiresAt)> RefreshAccessTokenAsync(string refreshToken)
        {
            RefreshCalls++;
            if (RefreshNeverAnswers) return new TaskCompletionSource<(string, DateTime)>().Task;
            if (RefreshRefused) throw GoogleCalendarService.ForAdviser("Google Calendar connection has expired or was revoked. Please reconnect.");
            return Task.FromResult(("access-refreshed", DateTime.UtcNow.AddHours(1)));
        }
        public Task<GoogleEventListResult> ListEventsAsync(string accessToken, string calendarId, string? syncToken) =>
            Task.FromResult(new GoogleEventListResult(Array.Empty<GoogleCalendarEventData>(), "sync-next", false));
        public Task<string> CreateEventAsync(string accessToken, string calendarId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => throw new NotSupportedException();
        public Task UpdateEventAsync(string accessToken, string calendarId, string googleEventId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => Task.CompletedTask;
        public Task DeleteEventAsync(string accessToken, string calendarId, string googleEventId) => throw new NotSupportedException("The delete whose failure nobody sees is not used any more.");
        public async Task DeleteEventOrThrowAsync(string accessToken, string calendarId, string googleEventId, CancellationToken cancellationToken)
        {
            DeleteCalls++;
            if (DeleteNeverAnswers) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (!GoogleCalendarService.DeleteIsDone(DeleteAnswer))
            {
                throw new HttpRequestException($"Google did not delete the event: it answered {(int)DeleteAnswer}.", null, DeleteAnswer);
            }
            Deleted.Add(googleEventId);
            DeletedWith.Add($"{accessToken}|{calendarId}|{googleEventId}");
        }
        public Task RevokeTokenAsync(string token) => Task.CompletedTask;
    }

    // The web as the real GoogleCalendarService sees it: every delete answers DeleteAnswer, with a body that must
    // never reach an exception's text; every other request is an empty calendar.
    private sealed class StubWeb : HttpMessageHandler, IHttpClientFactory
    {
        public HttpStatusCode DeleteAnswer { get; set; } = HttpStatusCode.NoContent;
        public List<string> Asked { get; } = new();

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Delete)
            {
                return Task.FromResult(new HttpResponseMessage(DeleteAnswer) { Content = new StringContent("answer-text-from-google") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"items\":[],\"nextSyncToken\":\"sync-next\"}", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    // Every adviser's package has the sync, except the ones named.
    private sealed class Grant : IPRO.Business.Interfaces.IPackageEntitlementService
    {
        private readonly HashSet<int> _except;
        public Grant(params int[] except) => _except = new HashSet<int>(except);
        public Task<IPRO.Business.Interfaces.PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new IPRO.Business.Interfaces.PackageFeatureAccess { FeatureCode = featureCode, IsIncluded = !_except.Contains(agentId) });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(!_except.Contains(agentId));
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.Distinct().ToDictionary(a => a, a => !_except.Contains(a)));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    private sealed class ListLogger : ILogger<GoogleCalendarSyncJob>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }
}
