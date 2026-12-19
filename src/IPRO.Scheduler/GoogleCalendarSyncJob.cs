using System.Net;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

public class GoogleCalendarSyncJob
{
    // ExternalCalendarEvents.Title and both GoogleEventId columns, as StartupSchemaRepair makes them (S01-06).
    public const int ExternalTitleLength = 500;
    public const int GoogleEventIdLength = 255;
    // 683 (S01-25): how many listed event ids one look-up asks about.
    public const int EventLookupChunk = 500;

    private readonly IPRODbContext _db;
    private readonly IGoogleCalendarService _googleCalendar;
    private readonly IDataProtector _tokenProtector;
    // 632 (the audit's L-4): only advisers whose package has the sync are synced.
    private readonly IPackageEntitlementService _entitlements;
    private readonly ILogger<GoogleCalendarSyncJob> _logger;
    // 608: who is told when the adviser moves a client's appointment in Google (the web app; none in a bare run).
    private readonly IAppointmentMoveNotifier? _moveNotifier;
    // 632: the adviser is emailed when their connection stops (the web app; none in a bare run).
    private readonly IEmailService? _email;
    private readonly IConfiguration? _configuration;
    private readonly List<(int FollowUpId, DateTime From, DateTime To)> _moved = new();

    public GoogleCalendarSyncJob(IPRODbContext db, IGoogleCalendarService googleCalendar, IDataProtectionProvider dataProtectionProvider, IPackageEntitlementService entitlements, ILogger<GoogleCalendarSyncJob> logger, IAppointmentMoveNotifier? moveNotifier = null, IEmailService? email = null, IConfiguration? configuration = null)
    {
        _entitlements = entitlements;
        _moveNotifier = moveNotifier;
        _email = email;
        _configuration = configuration;
        _db = db;
        _googleCalendar = googleCalendar;
        _tokenProtector = dataProtectionProvider.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1");
        _logger = logger;
    }

    // 632 (the 2026-09-17 audit's E-4): one run at a time. Two runs at once each find the same new follow-ups and
    // each create them at Google, which is a duplicate the adviser has to clean up by hand. No automatic retries:
    // the next run is fifteen minutes away (as DomainAutomationJob).
    // 762: the lock has a name of its own, shared with SyncNowAsync below, so the adviser's Sync now and the
    // fifteen-minute run are never at one calendar together (by default the lock is per method).
    [Hangfire.DisableConcurrentExecution(SyncLock, 10 * 60)]
    [Hangfire.AutomaticRetry(Attempts = 0)]
    public async Task RunAsync()
    {
        await RevokeClosedAccountsAsync();
        await RetryPendingDeletesAsync();   // TODO 748 (X05-06)

        // 632 (the audit's L-4): the job synced every connection it found, whatever the adviser's account and
        // package -- a suspended account's calendar kept being read, and an adviser who moved from Platinum to
        // Gold kept a sync Gold does not have. Now only an open account whose package has the sync. The connection
        // is paused, not removed: it starts again by itself when the account or the package allows it, and
        // Profile says it is paused and keeps Disconnect within reach.
        var candidates = await _db.GoogleCalendarConnections.AsNoTracking()
            .Where(c => c.IsActive && _db.AgentUsers.Any(a => a.Id == c.AgentUserId && a.IsActive))
            .OrderBy(c => c.Id)
            .Select(c => new { c.Id, c.AgentUserId })
            .ToListAsync();
        var access = await _entitlements.HasAccessBulkAsync(candidates.Select(c => c.AgentUserId), PackageFeatureCodes.GoogleCalendarSync);

        foreach (var candidate in candidates)
        {
            if (!access.GetValueOrDefault(candidate.AgentUserId)) continue;
            await SyncOneAsync(candidate.Id);
        }
    }

    public const string SyncLock = "google-calendar-sync";

    // 762 (the owner, 2026-12-13: "yes add a sync now button"): one adviser's calendar, now, from Sync now on the
    // Follow-up Calendar (GoogleCalendarController.SyncNow queues it). The same rules as a run: an open account, a
    // package with the sync, an active connection. Behind the run's own lock, so the two never both create an event.
    [Hangfire.DisableConcurrentExecution(SyncLock, 10 * 60)]
    [Hangfire.AutomaticRetry(Attempts = 0)]
    public async Task SyncNowAsync(int agentUserId)
    {
        var candidate = await _db.GoogleCalendarConnections.AsNoTracking()
            .Where(c => c.AgentUserId == agentUserId && c.IsActive && _db.AgentUsers.Any(a => a.Id == c.AgentUserId && a.IsActive))
            .OrderBy(c => c.Id)
            .Select(c => new { c.Id })
            .FirstOrDefaultAsync();
        if (candidate == null) return;
        if (!await _entitlements.HasAccessAsync(agentUserId, PackageFeatureCodes.GoogleCalendarSync)) return;
        // A failed Sync now is not counted towards "your calendar stopped syncing": that notice is about two hours
        // of failed runs, not about a button pressed eight times.
        await SyncOneAsync(candidate.Id, countFailure: false);
    }

    private async Task SyncOneAsync(int connectionId, bool countFailure = true)
    {
            // 632 (the audit's E-2): each adviser from a clean slate, read now rather than at the start of the run.
            // Nothing a run kept back for one adviser (below) is then written with the next one's save, and an
            // adviser who disconnected while earlier advisers were syncing is simply not found.
            _db.ChangeTracker.Clear();
            var connection = await _db.GoogleCalendarConnections.FirstOrDefaultAsync(c => c.Id == connectionId && c.IsActive);
            if (connection == null) return;

            try
            {
                await SyncConnectionAsync(connection);
            }
            catch (ConnectionChangedException)
            {
                // Not a failure: the adviser disconnected, or connected another account, while this run was
                // reading their calendar. What it had not yet written was dropped; the next run starts from what is there now.
                _logger.LogInformation("Google Calendar for agent {AgentUserId} was disconnected or reconnected during the sync; the rest of this run was dropped", connection.AgentUserId);
            }
            catch (Exception ex)
            {
                // Once the adviser has been told, the next failures are expected: a warning, not an error every 15 minutes.
                _logger.Log(connection.StoppedSyncingAt == null ? LogLevel.Error : LogLevel.Warning, ex, "Google Calendar sync failed for agent {AgentUserId}", connection.AgentUserId);
                if (countFailure) await RecordFailedRunAsync(connection);
            }
    }

    // 632 (the audit's E-3): a connection Google no longer accepts failed every 15 minutes for ever and the adviser was
    // never told; their follow-ups simply stopped reaching Google. Eight runs in a row is two hours, past any passing
    // outage. The job keeps trying, so an outage that ends clears itself; the fix for a withdrawn permission is the
    // adviser's own, Reconnect on Profile.
    private const int FailedRunsBeforeTelling = 8;

    private async Task RecordFailedRunAsync(GoogleCalendarConnection connection)
    {
        try
        {
            var failedRuns = connection.FailedRuns + 1;
            var tell = failedRuns >= FailedRunsBeforeTelling && connection.StoppedSyncingAt == null;
            var stoppedAt = tell ? DateTime.UtcNow : connection.StoppedSyncingAt;
            // Straight to the row: the failed run may have left half its work tracked, and this must not save it.
            await _db.GoogleCalendarConnections.Where(c => c.Id == connection.Id).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.FailedRuns, failedRuns)
                .SetProperty(c => c.StoppedSyncingAt, stoppedAt));
            if (tell) await TellAdviserAsync(connection);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A failed Google Calendar sync could not be recorded for agent {AgentUserId}", connection.AgentUserId);
        }
    }

    private async Task TellAdviserAsync(GoogleCalendarConnection connection)
    {
        if (_email == null || _configuration == null) return;

        var agent = await _db.AgentUsers.AsNoTracking()
            .Where(a => a.Id == connection.AgentUserId)
            .Select(a => new { a.Email, a.FirstName, a.LastName, a.IsActive })
            .FirstOrDefaultAsync();
        if (agent == null || !agent.IsActive || string.IsNullOrWhiteSpace(agent.Email)) return;

        var profile = $"{IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(_configuration).TrimEnd('/')}/Account/Profile";
        var account = WebUtility.HtmlEncode(connection.GoogleAccountEmail);
        var html = $"""
            <div style="font-family:Arial,sans-serif;max-width:640px;margin:auto;color:#17223a">
              <p>Hi {WebUtility.HtmlEncode(agent.FirstName)},</p>
              <p>iPro has not been able to reach your Google Calendar ({account}) for the last two hours. Until this is fixed, follow-ups you add in iPro will not appear in Google, and changes in Google will not come back to iPro. Your follow-ups in iPro are safe.</p>
              <p>This usually means Google's permission was removed or has expired. Open your Profile and, under Calendar Source, choose Reconnect Google Calendar.</p>
              <p style="margin-top:24px"><a href="{profile}" style="display:inline-block;padding:11px 18px;background:#1457d9;color:white;text-decoration:none;border-radius:6px">Open my Profile</a></p>
              <p style="color:#5b6b7a;font-size:13px">If it was a passing outage at Google, syncing starts again by itself and you can ignore this email.</p>
            </div>
            """;
        var text = $"Hi {agent.FirstName},\n\niPro has not been able to reach your Google Calendar ({connection.GoogleAccountEmail}) for the last two hours. Until this is fixed, follow-ups you add in iPro will not appear in Google, and changes in Google will not come back to iPro. Your follow-ups in iPro are safe.\n\nThis usually means Google's permission was removed or has expired. Open your Profile and, under Calendar Source, choose Reconnect Google Calendar: {profile}\n\nIf it was a passing outage at Google, syncing starts again by itself and you can ignore this email.";

        var name = $"{agent.FirstName} {agent.LastName}".Trim();
        var result = await _email.SendDetailedAsync(agent.Email, string.IsNullOrWhiteSpace(name) ? agent.Email : name, "Your Google Calendar has stopped syncing with iPro", html, text);
        if (!result.Success)
        {
            // TODO 748 (X04-03): the provider's own reason when there is one; Message is the sentence for a screen.
            _logger.LogWarning("The stopped-syncing email for agent {AgentUserId} was not sent: {Message}; Profile still shows the notice", connection.AgentUserId, result.DetailOrMessage);
        }
    }

    // 623: an account closed in SuperAdmin left its token here (GoogleRevocation): this app holds the keys to
    // read it. Tried a few times, because the row must not sit for ever; a token nobody can read is dropped.
    private const int RevocationAttempts = 5;

    private async Task RevokeClosedAccountsAsync()
    {
        // 683 (audit 2026-11-26, KEY-3): never tried first, then tried longest ago (was: by Id). Rows kept
        // because the keys could not be reached would otherwise fill the 50 and hold every later row back.
        var owed = await _db.GoogleRevocations.OrderBy(r => r.LastAttemptAt != null).ThenBy(r => r.LastAttemptAt).ThenBy(r => r.Id).Take(50).ToListAsync();
        foreach (var revocation in owed)
        {
            try
            {
                await _googleCalendar.RevokeTokenAsync(_tokenProtector.Unprotect(revocation.EncryptedRefreshToken));
                _db.GoogleRevocations.Remove(revocation);
            }
            catch (System.Security.Cryptography.CryptographicException ex) when (KeyRingReach.NotReached(ex))
            {
                // 683 (audit 2026-11-26, KEY-3): the token is not unreadable for good; Key Vault (or the app's
                // Azure identity, or the network) did not answer when its key was opened. Dropping the row
                // here left the closed account's access at Google never withdrawn, and nobody was told. The
                // row stays, uncounted, and the next run (or the first one after a restart) tries again. When
                // it was tried is noted, so rows that are waiting go behind the ones not yet tried.
                revocation.LastAttemptAt = DateTime.UtcNow;
                _logger.LogWarning(ex, "683 (KEY-3): a closed account's Google token could not be opened because the key ring's keys could not be reached; it is kept and tried again. If this continues once Key Vault answers, restart the app");
                continue;
            }
            catch (System.Security.Cryptography.CryptographicException ex)
            {
                _logger.LogError(ex, "A closed account's Google token could not be read, so its access was not withdrawn");
                _db.GoogleRevocations.Remove(revocation);
            }
            catch (Exception ex)
            {
                revocation.Attempts++;
                revocation.LastAttemptAt = DateTime.UtcNow;
                if (revocation.Attempts < RevocationAttempts)
                {
                    _logger.LogWarning(ex, "A closed account's Google access was not withdrawn yet (attempt {Attempts})", revocation.Attempts);
                    continue;
                }
                _logger.LogError(ex, "A closed account's Google access could not be withdrawn after {Attempts} attempts", revocation.Attempts);
                _db.GoogleRevocations.Remove(revocation);
            }
        }
        if (owed.Count > 0) await _db.SaveChangesAsync();
    }

    // ---- TODO 748 (X05-06): the Google deletes iPro still owes ---------------------------------------------
    //
    // An adviser who deletes a follow-up that was copied to Google has its event deleted at Google in the same
    // request (ClientsController). Two things were wrong. A failure was only logged, and nothing tried again, so
    // the event stayed in the adviser's Google Calendar for good. And the request waited for Google for as long
    // as Google took, up to 100 seconds, with the adviser looking at a page that did not answer.
    //
    // Now the request gives Google ten seconds (DeleteEventNowOrLaterAsync). An event not deleted in that time is
    // written to GoogleCalendarPendingDeletes, and each run of this job tries the oldest of them again. A try that
    // ends with the event gone (deleted, or 404/410: not there any more) removes the row. Eight tries is two hours
    // of runs, past any passing outage (FailedRunsBeforeTelling's reason); after that the row is dropped with one
    // warning. A row is also dropped when the adviser has disconnected, or connected another Google account: the
    // permission the delete needs is gone.

    // How long one delete may wait for Google, in the adviser's request and in this job.
    public static readonly TimeSpan DeleteLimit = TimeSpan.FromSeconds(10);
    public const int PendingDeleteAttempts = 8;
    // A run tries at most this many, and stops starting new ones after PendingDeletesBudget: with Google down
    // every try waits its full ten seconds, and the advisers' syncs wait behind this step.
    public const int PendingDeletesPerRun = 20;
    private static readonly TimeSpan PendingDeletesBudget = TimeSpan.FromSeconds(60);
    // How many rows left without a connection one run clears.
    private const int PendingDeletesDroppedPerRun = 200;

    // The delete made while the adviser waits. Returns null when the event is gone or there is no connection to
    // delete it with, and otherwise what went wrong, for the caller's log line; the event has then been written
    // down for this job. It never throws: the adviser's own action goes ahead either way.
    public static async Task<Exception?> DeleteEventNowOrLaterAsync(IPRODbContext db, IGoogleCalendarService googleCalendar, IDataProtector tokenProtector, int agentUserId, string googleEventId, TimeSpan? limit = null)
    {
        GoogleCalendarConnection? connection = null;
        try
        {
            connection = await db.GoogleCalendarConnections.FirstOrDefaultAsync(c => c.AgentUserId == agentUserId && c.IsActive);
            if (connection == null) return null;

            // One limit for everything asked of Google here: a token refresh that hangs is the same wait to the adviser.
            using var limitSource = new CancellationTokenSource(limit ?? DeleteLimit);
            var accessToken = tokenProtector.Unprotect(connection.EncryptedAccessToken);
            if (connection.AccessTokenExpiresAt <= DateTime.UtcNow.AddMinutes(5))
            {
                var refreshToken = tokenProtector.Unprotect(connection.EncryptedRefreshToken);
                var (newAccessToken, expiresAt) = await googleCalendar.RefreshAccessTokenAsync(refreshToken).WaitAsync(limitSource.Token);
                accessToken = newAccessToken;
                connection.EncryptedAccessToken = tokenProtector.Protect(newAccessToken);
                connection.AccessTokenExpiresAt = expiresAt;
                await db.SaveChangesAsync();
            }

            await googleCalendar.DeleteEventOrThrowAsync(accessToken, connection.GoogleCalendarId, googleEventId, limitSource.Token);
            return null;
        }
        catch (Exception ex)
        {
            if (connection == null) return ex;
            try
            {
                await QueuePendingDeleteAsync(db, connection, googleEventId, ex);
                return ex;
            }
            catch (Exception notWritten)
            {
                // Both reasons reach the caller's log line: the event stays in Google and nothing will try again.
                return new AggregateException("The Google Calendar event was not deleted, and it could not be written down to try again.", ex, notWritten);
            }
        }
    }

    // One statement straight to the table, not a tracked row: the caller's context holds the adviser's own
    // unsaved work (the follow-up being deleted), and this must neither save it early nor wait for its save.
    private static async Task QueuePendingDeleteAsync(IPRODbContext db, GoogleCalendarConnection connection, string googleEventId, Exception why)
    {
        var accountHash = GoogleCalendarAccountMemory.Hash(connection.AgentUserId, connection.GoogleAccountEmail);
        var error = ShortError(why);
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO `GoogleCalendarPendingDeletes` (`AgentUserId`, `GoogleCalendarId`, `GoogleEventId`, `AccountHash`, `Attempts`, `CreatedAt`, `LastAttemptAt`, `LastError`) VALUES ({connection.AgentUserId}, {connection.GoogleCalendarId}, {googleEventId}, {accountHash}, 0, {now}, NULL, {error})");
    }

    // What is kept, and logged, about a failed try: a sentence of iPro's own chosen by the kind of failure. Never
    // the exception's text, which can carry Google's answer and with it an address or an event's title.
    public static string ShortError(Exception ex) => ex switch
    {
        OperationCanceledException or TimeoutException => "Google did not answer in time",
        HttpRequestException { StatusCode: { } status } => $"Google answered {(int)status}",
        HttpRequestException => "Google could not be reached",
        System.Security.Cryptography.CryptographicException => "The stored Google token could not be opened",
        InvalidOperationException when GoogleCalendarService.IsForAdviser(ex) => "Google did not accept the stored permission",
        _ => ClientLifeEventReminderJob.Clip(ex.GetType().Name, GoogleCalendarPendingDelete.LastErrorLength)
    };

    private async Task RetryPendingDeletesAsync()
    {
        try
        {
            _db.ChangeTracker.Clear();
            await DropPendingDeletesWithoutConnectionAsync();

            // The same rule as the sync below (L-4): only an open account with a connection whose package has the
            // sync. A paused adviser's rows wait, untried and uncounted, and do not take the places of the others.
            var agentIds = await _db.GoogleCalendarPendingDeletes.AsNoTracking()
                .Where(p => _db.GoogleCalendarConnections.Any(c => c.AgentUserId == p.AgentUserId && c.IsActive)
                    && _db.AgentUsers.Any(a => a.Id == p.AgentUserId && a.IsActive))
                .Select(p => p.AgentUserId)
                .Distinct()
                .ToListAsync();
            if (agentIds.Count == 0) return;
            var access = await _entitlements.HasAccessBulkAsync(agentIds, PackageFeatureCodes.GoogleCalendarSync);
            var allowed = agentIds.Where(id => access.GetValueOrDefault(id)).ToList();
            if (allowed.Count == 0) return;

            // Oldest first, by when each was last tried (or written, if never): a row that keeps failing goes to
            // the back and does not hold the others up.
            var due = await _db.GoogleCalendarPendingDeletes.AsNoTracking()
                .Where(p => allowed.Contains(p.AgentUserId))
                .OrderBy(p => p.LastAttemptAt ?? p.CreatedAt)
                .ThenBy(p => p.Id)
                .Take(PendingDeletesPerRun)
                .ToListAsync();

            // An adviser whose token could not be had (unreadable, or Google refused the refresh) fails the same
            // way for each of their rows: asked once a run, and the others counted with it.
            var noToken = new Dictionary<int, Exception>();
            var started = System.Diagnostics.Stopwatch.StartNew();
            foreach (var pending in due)
            {
                if (started.Elapsed > PendingDeletesBudget) break;

                _db.ChangeTracker.Clear();
                var connection = await _db.GoogleCalendarConnections.FirstOrDefaultAsync(c => c.AgentUserId == pending.AgentUserId && c.IsActive);
                if (connection == null) continue;   // disconnected since the list was read: the next run drops the row

                Exception? failure = null;
                if (pending.AccountHash != GoogleCalendarAccountMemory.Hash(connection.AgentUserId, connection.GoogleAccountEmail))
                {
                    // Another Google account is connected now: its calendar never had this event.
                    await _db.GoogleCalendarPendingDeletes.Where(p => p.Id == pending.Id).ExecuteDeleteAsync();
                    _logger.LogWarning("TODO 748 (X05-06): Google Calendar event {GoogleEventId} of agent {AgentUserId} was not deleted on Google: another Google account is connected now. iPro has stopped trying; the event stays in the earlier account's calendar", pending.GoogleEventId, pending.AgentUserId);
                    continue;
                }

                if (noToken.TryGetValue(pending.AgentUserId, out var sameFailure))
                {
                    failure = sameFailure;
                }
                else
                {
                    string? accessToken = null;
                    try
                    {
                        accessToken = await EnsureFreshAccessTokenAsync(connection);   // saved under the connection's lock
                    }
                    catch (ConnectionChangedException)
                    {
                        continue;   // disconnected or reconnected this moment: the next run decides
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                        noToken[pending.AgentUserId] = ex;
                    }

                    if (accessToken != null)
                    {
                        try
                        {
                            using var limit = new CancellationTokenSource(DeleteLimit);
                            await _googleCalendar.DeleteEventOrThrowAsync(accessToken, pending.GoogleCalendarId, pending.GoogleEventId, limit.Token);
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                        }
                    }
                }

                await RecordPendingDeleteAsync(pending, connection, failure);
            }
        }
        catch (Exception ex)
        {
            // The deletes owed are tried again next run; they never stop the advisers' syncs below.
            _logger.LogError(ex, "TODO 748 (X05-06): the Google Calendar deletes still owed could not be worked through in this run");
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    // Rows whose adviser has no connection any more (Disconnect deletes it and withdraws iPro's access at Google,
    // so the event can no longer be deleted by iPro). The delete statement asks again, so a connection made
    // between the read and the delete keeps its rows.
    private async Task DropPendingDeletesWithoutConnectionAsync()
    {
        var orphaned = await _db.GoogleCalendarPendingDeletes.AsNoTracking()
            .Where(p => !_db.GoogleCalendarConnections.Any(c => c.AgentUserId == p.AgentUserId && c.IsActive))
            .OrderBy(p => p.Id)
            .Take(PendingDeletesDroppedPerRun)
            .Select(p => new { p.Id, p.AgentUserId })
            .ToListAsync();
        foreach (var adviser in orphaned.GroupBy(p => p.AgentUserId))
        {
            var ids = adviser.Select(p => p.Id).ToList();
            var dropped = await _db.GoogleCalendarPendingDeletes
                .Where(p => ids.Contains(p.Id) && !_db.GoogleCalendarConnections.Any(c => c.AgentUserId == p.AgentUserId && c.IsActive))
                .ExecuteDeleteAsync();
            if (dropped > 0)
            {
                _logger.LogWarning("TODO 748 (X05-06): {Count} Google Calendar event(s) of agent {AgentUserId} were not deleted on Google: the calendar is no longer connected. iPro has stopped trying; the events stay in that Google Calendar", dropped, adviser.Key);
            }
        }
    }

    // What a try ended in, written under the connection's row lock like every other write of this job
    // (SaveForThisConnectionAsync says why), and by statements on the one row, so nothing else the run holds is saved.
    private async Task RecordPendingDeleteAsync(GoogleCalendarPendingDelete pending, GoogleCalendarConnection connection, Exception? failure)
    {
        _db.ChangeTracker.Clear();
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `GoogleCalendarConnections` WHERE `Id` = {connection.Id} FOR UPDATE");
        var current = await _db.GoogleCalendarConnections.AsNoTracking()
            .Where(c => c.Id == connection.Id)
            .Select(c => new { c.IsActive, c.GoogleAccountEmail })
            .FirstOrDefaultAsync();
        var stillConnected = current != null && current.IsActive && current.GoogleAccountEmail == connection.GoogleAccountEmail;
        var row = _db.GoogleCalendarPendingDeletes.Where(p => p.Id == pending.Id);

        if (failure == null)
        {
            await row.ExecuteDeleteAsync();   // the event is gone from Google
        }
        else if (!stillConnected)
        {
            await row.ExecuteDeleteAsync();
            _logger.LogWarning("TODO 748 (X05-06): Google Calendar event {GoogleEventId} of agent {AgentUserId} was not deleted on Google: the calendar was disconnected or another account connected meanwhile. iPro has stopped trying", pending.GoogleEventId, pending.AgentUserId);
        }
        else if (pending.Attempts + 1 >= PendingDeleteAttempts)
        {
            await row.ExecuteDeleteAsync();
            _logger.LogWarning("TODO 748 (X05-06): Google Calendar event {GoogleEventId} of agent {AgentUserId} could not be deleted on Google after {Attempts} tries ({Reason}). iPro has stopped trying; the event stays in the adviser's Google Calendar", pending.GoogleEventId, pending.AgentUserId, pending.Attempts + 1, ShortError(failure));
        }
        else
        {
            var attempts = pending.Attempts + 1;
            DateTime? now = DateTime.UtcNow;
            string? error = ShortError(failure);
            await row.ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Attempts, attempts)
                .SetProperty(p => p.LastAttemptAt, now)
                .SetProperty(p => p.LastError, error));
        }

        await transaction.CommitAsync();
    }

    private async Task SyncConnectionAsync(GoogleCalendarConnection connection)
    {
        _moved.Clear();
        var accessToken = await EnsureFreshAccessTokenAsync(connection);

        // 601 (2026-10-24): the adviser's own zone (Profile), the same one every portal page uses for "today".
        // A follow-up's DueAt is a wall clock in it and is never converted in the database (INVARIANTS rule 10);
        // only what goes to Google, and what comes back, is turned to and from Google's instants with it.
        var agentTimeZone = await _db.AgentUsers.AsNoTracking()
            .Where(a => a.Id == connection.AgentUserId)
            .Select(a => a.TimeZone)
            .FirstOrDefaultAsync();
        var zone = AgentLocalTime.Zone(agentTimeZone);

        await PushIproFollowUpsToGoogleAsync(connection, accessToken, zone);
        await PullGoogleChangesIntoIproAsync(connection, accessToken, zone);
        await NotifyMovesAsync(connection);

        connection.LastSyncedAt = DateTime.UtcNow;
        connection.FailedRuns = 0;          // 632: a run that works clears the notice by itself
        connection.StoppedSyncingAt = null;
        // 632 (E-5): a connection made before the account was remembered gets it recorded now, so a later
        // reconnect can tell the same account from another.
        if (!string.IsNullOrWhiteSpace(connection.GoogleAccountEmail) && await GoogleCalendarAccountMemory.RememberedAsync(_db, connection.AgentUserId) == null)
        {
            await GoogleCalendarAccountMemory.RememberAsync(_db, connection.AgentUserId, connection.GoogleAccountEmail);
        }
        await SaveForThisConnectionAsync(connection);
    }

    // 632 (2026-11-24, the 2026-09-17 audit's E-2): a run reads the adviser's calendar first and writes what it
    // read after, a second or two later. If the adviser pressed Disconnect in between, Disconnect deleted the
    // copies of their Google events and then this run wrote them back, with no connection left to show or remove
    // them -- the adviser's Google data kept after they asked for it to go. A Reconnect with another account in
    // between was worse: the old account's copies and token written over the new connection.
    //
    // So every write the run makes takes the connection's row lock first, in one transaction, and goes ahead only
    // if the connection is still there with the same account. Disconnect and the connect callback take the same
    // row's lock before they change anything (GoogleCalendarController), so the two always happen one after the
    // other: a run that saves first is then cleaned up by the Disconnect, and a run that saves after finds the
    // connection gone or changed and keeps nothing. Both sides take this lock before anything else, so neither
    // can hold something the other is waiting for.
    private async Task SaveForThisConnectionAsync(GoogleCalendarConnection connection, bool keepIfDisconnected = false)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `GoogleCalendarConnections` WHERE `Id` = {connection.Id} FOR UPDATE");
        var current = await _db.GoogleCalendarConnections.AsNoTracking()
            .Where(c => c.Id == connection.Id)
            .Select(c => new { c.IsActive, c.GoogleAccountEmail })
            .FirstOrDefaultAsync();

        if (current == null || !current.IsActive || current.GoogleAccountEmail != connection.GoogleAccountEmail)
        {
            // Only the push's new event ids are worth keeping once the connection is gone: the events exist in
            // that account's calendar. Not once another account has been connected, whose calendar lacks them.
            var keep = false;
            if (keepIfDisconnected && current == null)
            {
                var remembered = await GoogleCalendarAccountMemory.RememberedAsync(_db, connection.AgentUserId);
                keep = remembered == null || remembered == GoogleCalendarAccountMemory.Hash(connection.AgentUserId, connection.GoogleAccountEmail);
            }
            if (!keep) throw new ConnectionChangedException();
            _db.Entry(connection).State = EntityState.Unchanged;   // its row is gone: write the follow-ups only
        }

        await _db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private sealed class ConnectionChangedException : Exception
    {
    }

    private async Task<string> EnsureFreshAccessTokenAsync(GoogleCalendarConnection connection)
    {
        if (connection.AccessTokenExpiresAt > DateTime.UtcNow.AddMinutes(5))
        {
            return _tokenProtector.Unprotect(connection.EncryptedAccessToken);
        }

        var refreshToken = _tokenProtector.Unprotect(connection.EncryptedRefreshToken);
        var (accessToken, expiresAt) = await _googleCalendar.RefreshAccessTokenAsync(refreshToken);
        connection.EncryptedAccessToken = _tokenProtector.Protect(accessToken);
        connection.AccessTokenExpiresAt = expiresAt;
        await SaveForThisConnectionAsync(connection);   // 632: never over a reconnected account's own token
        return accessToken;
    }

    private async Task PushIproFollowUpsToGoogleAsync(GoogleCalendarConnection connection, string accessToken, TimeZoneInfo zone)
    {
        var unsyncedFollowUps = await _db.ClientFollowUps
            .Include(f => f.Client)
            // 493: GoogleUnlinkedAt marks a follow-up the adviser deleted from Google (the pull below
            // unlinks it rather than deleting the IPRO record). Without it the unlink put the follow-up
            // straight back into this query, and the event came back fifteen minutes later, forever.
            .Where(f => f.Client.AgentUserId == connection.AgentUserId && f.GoogleEventId == null && f.GoogleUnlinkedAt == null && !f.IsCompleted)
            .OrderBy(f => f.DueAt)
            .Take(100)
            .ToListAsync();

        // 658: a booked meeting goes out at its own length; anything else is an hour, as before.
        var unsyncedIds = unsyncedFollowUps.Select(f => f.Id).ToList();
        var lengths = await _db.Bookings.AsNoTracking()
            .Where(b => b.AgentUserId == connection.AgentUserId && b.Status == BookingStatus.Booked && b.ClientFollowUpId != null && unsyncedIds.Contains(b.ClientFollowUpId.Value))
            .Select(b => new { b.ClientFollowUpId, b.Minutes })
            .ToListAsync();
        var anySynced = false;
        var sent = new List<(ClientFollowUp FollowUp, DateTime DueAt)>();
        foreach (var followUp in unsyncedFollowUps)
        {
            try
            {
                // 601: DueAt as stored -- the adviser's wall clock -- with their zone; never ToUtc'd first.
                var googleEventId = await _googleCalendar.CreateEventAsync(accessToken, connection.GoogleCalendarId, followUp.Title, followUp.DueAt,
                    lengths.FirstOrDefault(l => l.ClientFollowUpId == followUp.Id) is { } booked ? followUp.DueAt.AddMinutes(booked.Minutes) : null, zone);
                followUp.GoogleEventId = googleEventId;
                anySynced = true;
                sent.Add((followUp, followUp.DueAt));
            }
            catch (Exception ex)
            {
                // Isolate per follow-up: if this one call throws, earlier follow-ups in this batch
                // already have a real Google event created and their GoogleEventId set in memory -
                // letting the exception propagate here would skip the SaveChangesAsync below and lose
                // that event ID, causing a duplicate Google event to be created for them next run.
                _logger.LogError(ex, "Google Calendar event creation failed for follow-up {FollowUpId}, agent {AgentUserId}", followUp.Id, connection.AgentUserId);
            }
        }

        if (anySynced)
        {
            // 632: the events now exist in that account's calendar, so their ids are kept even if the adviser
            // disconnected meanwhile (a reconnect of the same account then does not write them twice); not if
            // another account was connected in the meantime, whose calendar does not have them.
            // 658: while the events were being written somebody may have moved or cancelled their booked meeting. Asked
            // and saved behind the lock those take (BookingDesk), so no move or cancellation falls in between: such a
            // follow-up is left for the next run and the event just made for it is taken back. Before, one deleted
            // follow-up made the save fail and every other new id with it.
            var stale = new List<string>();
            await using (var calendar = await PublicContactLock.AcquireAsync(_db, connection.AgentUserId, PublicContactLock.BookingCalendar, _logger, waitSeconds: 10))
            {
                var ids = sent.Select(s => s.FollowUp.Id).ToList();
                var current = await _db.ClientFollowUps.AsNoTracking().Where(f => ids.Contains(f.Id)).ToDictionaryAsync(f => f.Id, f => f.DueAt);
                foreach (var (followUp, dueAt) in sent)
                {
                    // 779-08: without the lock a move or a cancellation can still fall in between, so nothing just
                    // sent is kept: its event is taken back and the next run sends it again.
                    if (calendar.Held && current.TryGetValue(followUp.Id, out var now) && now == dueAt) continue;
                    stale.Add(followUp.GoogleEventId!);
                    _db.Entry(followUp).State = EntityState.Detached;
                }
                await SaveForThisConnectionAsync(connection, keepIfDisconnected: true);
            }
            foreach (var eventId in stale)
            {
                try
                {
                    using var limit = new CancellationTokenSource(DeleteLimit);
                    await _googleCalendar.DeleteEventOrThrowAsync(accessToken, connection.GoogleCalendarId, eventId, limit.Token);
                }
                catch (Exception ex)
                {
                    await QueuePendingDeleteAsync(_db, connection, eventId, ex);
                }
            }
        }
    }

    // 601 (2026-10-24): how the pull knows what changed in Google. There is no per-event comparison (no 'updated'
    // timestamp, no etag): the sync token makes Google list only the events changed since the last run, and every
    // listed event linked to a follow-up has always overwritten its title and due time. Two consequences:
    // - an event the sync itself just wrote comes straight back in the next listing, so reading it back must give
    //   exactly the stored DueAt (ApplyGoogleTime returns early when it does); and
    // - "listed" is not "moved by the adviser". The events written before 601 sit in Google shifted by the
    //   adviser's UTC offset. They are listed again whenever the adviser touches one, whenever Google expires the
    //   token, on a reconnect -- and once, on purpose, right after the release (below). Read naively they would
    //   look like moves and drag every DueAt by four or five hours, the very thing TRUTH_SWEEP_2026-09-18 item 11
    //   warned about. ApplyGoogleTime recognises them instead and re-writes them from the stored DueAt.
    private async Task PullGoogleChangesIntoIproAsync(GoogleCalendarConnection connection, string accessToken, TimeZoneInfo zone)
    {
        // 601: one full read per connection after the release, whatever token it holds. With the token alone the
        // old events would only be put right when the adviser happened to touch them; a full read (the past 30
        // days to a year ahead, the same window as a first sync) finds them all now, and also re-stores the copies
        // of the adviser's own events at their own time. Marked done only once the read has been applied, so a
        // run that fails part-way does it again.
        var syncToken = connection.LocalTimesResyncedAt == null ? null : connection.SyncToken;
        var result = await _googleCalendar.ListEventsAsync(accessToken, connection.GoogleCalendarId, syncToken);

        if (result.RequiresFullResync)
        {
            // The stored sync token was rejected by Google (expired/invalid) - clear it so the
            // next run performs a fresh full sync instead of failing repeatedly.
            connection.SyncToken = null;
            _logger.LogWarning("Google Calendar sync token expired for agent {AgentUserId}; will re-sync fully next run", connection.AgentUserId);
            return;
        }

        // 683 (audit 2026-11-26, S01-25): the follow-ups and the copies the listed events belong to are read up
        // front, a few hundred ids at a time, and matched in memory. Each listed event cost one question for its
        // follow-up and one for its copy: a reconnect (the full read, every instance for 13 months) of a calendar
        // with 5,000 entries asked 10,000 questions one after another inside the 15-minute job, and every other
        // adviser's sync waited behind it. Ids are matched without regard to case, as the database matched them.
        var listedIds = result.Events
            .Select(e => e.GoogleEventId)
            .Where(id => id.Length <= GoogleEventIdLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var followUpsByEvent = new Dictionary<string, ClientFollowUp>(StringComparer.OrdinalIgnoreCase);
        var copiesByEvent = new Dictionary<string, ExternalCalendarEvent>(StringComparer.OrdinalIgnoreCase);
        foreach (var ids in listedIds.Chunk(EventLookupChunk))
        {
            var chunk = ids.ToList();   // a List: EF Core 8 cannot translate Contains on an array under C# 14
            var followUps = await _db.ClientFollowUps
                .Include(f => f.Client)
                .Where(f => f.Client.AgentUserId == connection.AgentUserId && f.GoogleEventId != null && chunk.Contains(f.GoogleEventId))
                .OrderBy(f => f.Id)
                .ToListAsync();
            foreach (var followUp in followUps) followUpsByEvent.TryAdd(followUp.GoogleEventId!, followUp);
            var copies = await _db.ExternalCalendarEvents
                .Where(e => e.AgentUserId == connection.AgentUserId && chunk.Contains(e.GoogleEventId))
                .OrderBy(e => e.Id)
                .ToListAsync();
            foreach (var copy in copies) copiesByEvent.TryAdd(copy.GoogleEventId, copy);
        }

        foreach (var googleEvent in result.Events)
        {
            // 683 (S01-06): what Google sends is cut to what iPro's columns hold. A title longer than a follow-up's
            // 160 characters (or a copy's 500) made the database refuse the save, and with it this adviser's whole
            // sync: no new token was kept, so every later run read the same event and failed the same way, and
            // after eight runs the adviser was told to reconnect, which reads that event again. Google keeps the
            // full title; iPro shows it cut. An id longer than the column cannot be cut: that one event is left out.
            if (googleEvent.GoogleEventId.Length > GoogleEventIdLength) continue;

            followUpsByEvent.TryGetValue(googleEvent.GoogleEventId, out var linkedFollowUp);

            if (linkedFollowUp != null)
            {
                if (googleEvent.IsCancelled)
                {
                    // Unlink rather than delete - a follow-up is CRM history, not just a calendar
                    // block, so vanishing from Google shouldn't silently destroy the IPRO record.
                    linkedFollowUp.GoogleEventId = null;
                    linkedFollowUp.GoogleUnlinkedAt = DateTime.UtcNow;   // 493: and it stays off Google
                }
                else
                {
                    linkedFollowUp.Title = ClientLifeEventReminderJob.FollowUpTitle(googleEvent.Title);
                    await ApplyGoogleTimeAsync(linkedFollowUp, googleEvent, connection, accessToken, zone);
                }
                continue;
            }

            copiesByEvent.TryGetValue(googleEvent.GoogleEventId, out var externalEvent);

            if (googleEvent.IsCancelled)
            {
                if (externalEvent != null)
                {
                    _db.ExternalCalendarEvents.Remove(externalEvent);
                    copiesByEvent.Remove(googleEvent.GoogleEventId);
                }
                continue;
            }

            // 601: copies of the adviser's own Google events are kept at their wall clock too -- the Calendar page
            // files them under StartAt.Date as the adviser's day, so a 9 p.m. dinner stored as UTC showed the next day.
            var startAt = AdviserTime(googleEvent.StartAt, googleEvent.IsAllDay, zone);
            DateTime? endAt = googleEvent.EndAt.HasValue ? AdviserTime(googleEvent.EndAt.Value, googleEvent.IsAllDay, zone) : null;

            if (externalEvent == null)
            {
                var added = new ExternalCalendarEvent
                {
                    AgentUserId = connection.AgentUserId,
                    GoogleEventId = googleEvent.GoogleEventId,
                    Title = ClientLifeEventReminderJob.Clip(googleEvent.Title, ExternalTitleLength),
                    StartAt = startAt,
                    EndAt = endAt,
                    LastSyncedAt = DateTime.UtcNow
                };
                await _db.ExternalCalendarEvents.AddAsync(added);
                copiesByEvent[googleEvent.GoogleEventId] = added;   // S01-25: listed twice in one read, it is still one copy
            }
            else
            {
                externalEvent.Title = ClientLifeEventReminderJob.Clip(googleEvent.Title, ExternalTitleLength);
                externalEvent.StartAt = startAt;
                externalEvent.EndAt = endAt;
                externalEvent.LastSyncedAt = DateTime.UtcNow;
            }
        }

        if (!string.IsNullOrWhiteSpace(result.NextSyncToken))
        {
            connection.SyncToken = result.NextSyncToken;
        }

        connection.LocalTimesResyncedAt ??= DateTime.UtcNow;   // 601: the full read above is done
        await SaveForThisConnectionAsync(connection);   // 632 (E-2): the copies are kept only while still connected
    }

    // 601 (2026-10-24): a linked event's time, from Google into the follow-up. Three cases, in this order:
    // 1. It reads back as the stored DueAt: the sync's own event (or an untouched one). Nothing to do.
    // 2. It is exactly where the code before 601 put it -- timeZone "UTC" (or none) and its instant equal to DueAt
    //    read as UTC. The stored DueAt is the truth: it is what every iPro page has shown the adviser all along.
    //    The follow-up keeps it, and the event is re-written in Google at the adviser's own time (all-day for a
    //    date with no time), keeping the length it had. If the re-write fails it is only logged: the DueAt is
    //    still right, and the next time Google lists the event it is tried again.
    //    Note: under the old code a move made in Google was itself stored as the event's instant read as UTC, so
    //    such an event also matches here and stays where iPro already shows it (the iPro time, not the drag).
    // 3. Anything else is the adviser's own move in Google, seen in their own calendar: it becomes the DueAt at
    //    their wall clock (an old-shaped event dragged elsewhere included). An all-day event is a bare date.
    private async Task ApplyGoogleTimeAsync(ClientFollowUp followUp, GoogleCalendarEventData googleEvent, GoogleCalendarConnection connection, string accessToken, TimeZoneInfo zone)
    {
        var adviserTime = AdviserTime(googleEvent.StartAt, googleEvent.IsAllDay, zone);
        if (SameSecond(adviserTime, followUp.DueAt)) return;

        if (WrittenBefore601(googleEvent, followUp.DueAt))
        {
            DateTime? localEnd = null;
            if (googleEvent.EndAt is { } endUtc && endUtc > googleEvent.StartAt)
            {
                localEnd = followUp.DueAt + (endUtc - googleEvent.StartAt);
            }

            try
            {
                await _googleCalendar.UpdateEventAsync(accessToken, connection.GoogleCalendarId, googleEvent.GoogleEventId, followUp.Title, followUp.DueAt, localEnd, zone);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Google Calendar event {GoogleEventId} written before 601 could not be re-written at the adviser's time (follow-up {FollowUpId}, agent {AgentUserId}); the follow-up keeps its time", googleEvent.GoogleEventId, followUp.Id, connection.AgentUserId);
            }
            return;
        }

        _moved.Add((followUp.Id, followUp.DueAt, adviserTime));   // 608: told after the pull has saved it
        followUp.DueAt = adviserTime;
    }

    // 608: each move the pull saved is offered to the web app, which writes to the client when the follow-up is
    // their appointment. A letter that fails is logged; it never undoes the move or stops the sync.
    private async Task NotifyMovesAsync(GoogleCalendarConnection connection)
    {
        if (_moveNotifier != null)
        {
            // 658: booked meetings whose event the adviser deleted or moved in Google. Read from what is stored, not from
            // what this run saw: a run stopped after its save (a release) is made good by the next one.
            var since = DateTime.UtcNow.AddDays(-1);
            var changed = await (
                from b in _db.Bookings.AsNoTracking()
                join f in _db.ClientFollowUps.AsNoTracking() on b.ClientFollowUpId equals (int?)f.Id
                where b.AgentUserId == connection.AgentUserId && b.Status == BookingStatus.Booked && b.StartsAt > since
                    && (f.GoogleUnlinkedAt != null || f.DueAt != b.StartsAt)
                select new { f.Id, b.StartsAt, f.DueAt, Deleted = f.GoogleUnlinkedAt != null }).ToListAsync();
            foreach (var booking in changed)
            {
                try
                {
                    if (booking.Deleted) await _moveNotifier.NotifyRemovedAsync(booking.Id);
                    else await _moveNotifier.NotifyAsync(booking.Id, booking.StartsAt, booking.DueAt);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "The booking of follow-up {FollowUpId} (agent {AgentUserId}), changed in Google, could not be changed here; the next run tries again", booking.Id, connection.AgentUserId);
                }
            }
            foreach (var (followUpId, from, to) in _moved)
            {
                try
                {
                    await _moveNotifier.NotifyAsync(followUpId, from, to);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Telling the client that follow-up {FollowUpId} moved failed (agent {AgentUserId}); the move stands", followUpId, connection.AgentUserId);
                }
            }
        }
        _moved.Clear();
    }

    // The shape the code before 601 wrote: DueAt sent as a UTC instant with timeZone "UTC". The sync since 601
    // always names the adviser's zone, so an event of its own never matches (case 1 above catches an adviser
    // whose zone IS UTC first).
    public static bool WrittenBefore601(GoogleCalendarEventData googleEvent, DateTime dueAt) =>
        !googleEvent.IsAllDay
        && (googleEvent.TimeZone is null or "UTC" or "Etc/UTC" or "GMT" or "Etc/GMT")
        && SameSecond(googleEvent.StartAt, dueAt);

    // Google's instant -> the adviser's wall clock; an all-day date is already the adviser's date.
    private static DateTime AdviserTime(DateTime googleTime, bool allDay, TimeZoneInfo zone) =>
        allDay
            ? DateTime.SpecifyKind(googleTime.Date, DateTimeKind.Unspecified)
            : DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(googleTime, DateTimeKind.Utc), zone), DateTimeKind.Unspecified);

    // Google keeps whole seconds; a stored DueAt can carry fractions (a value typed with seconds, a test's Now).
    private static bool SameSecond(DateTime a, DateTime b) =>
        a.Ticks / TimeSpan.TicksPerSecond == b.Ticks / TimeSpan.TicksPerSecond;
}
