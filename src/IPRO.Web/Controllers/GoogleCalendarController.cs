using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
using Hangfire;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IPRO.Web.Controllers;

[Authorize]
public class GoogleCalendarController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IGoogleCalendarService _googleCalendar;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IConfiguration _configuration;
    private readonly IDataProtector _stateProtector;
    private readonly IDataProtector _tokenProtector;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public GoogleCalendarController(IPRODbContext db, IGoogleCalendarService googleCalendar, IPackageEntitlementService entitlements, IConfiguration configuration, IDataProtectionProvider dataProtectionProvider)
    {
        _db = db;
        _googleCalendar = googleCalendar;
        _entitlements = entitlements;
        _configuration = configuration;
        _stateProtector = dataProtectionProvider.CreateProtector("IPRO.Web.GoogleCalendar.State.v1");
        _tokenProtector = dataProtectionProvider.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1");
    }

    // Google's OAuth client only has a couple of fixed redirect URIs registered (the canonical
    // portal host + the azurewebsites.net fallback). Agents can reach this same action from their
    // own custom/temporary domain (e.g. someagent.247advisers.com/Account/Profile), and Url.ActionLink
    // would then build a redirect_uri Google has never seen, failing with redirect_uri_mismatch. Bounce
    // to the canonical host first so the redirect_uri we send always matches what's registered.
    //
    // This is the ONE caller that bounces instead of preserving the session host, and only because
    // Google enforces a pre-registered redirect-URI allowlist. PayPal does not (return_url is
    // per-order), which is why Billing/Account keep the host instead. The bounce itself lives in
    // PortalUrlHelper so "which hosts are ours" has a single answer — the private copy that used to
    // sit here knew only canonical + azurewebsites and had already drifted from the platform list.
    public async Task<IActionResult> Connect()
    {
        var canonicalUrl = PortalUrlHelper.CanonicalRedirectUrlIfNeeded(Request, _configuration);
        if (canonicalUrl != null) return Redirect(canonicalUrl);

        var gate = await RequireGoogleCalendarAccessAsync();
        if (gate != null) return gate;

        // 485: the registered address, from configuration -- Url.ActionLink reflects the route table
        // and has answered /portal/GoogleCalendar/Callback since 2026-08-07 (redirect_uri_mismatch).
        var redirectUri = PortalUrlHelper.GoogleCalendarRedirectUri(_configuration);
        var state = _stateProtector.Protect($"{AgentId}|{DateTime.UtcNow.Ticks}");
        return Redirect(_googleCalendar.BuildAuthorizationUrl(redirectUri, state));
    }

    // No canonical bounce here on purpose: Google only ever calls the redirect_uri that was
    // registered with it, which is on the canonical host — this action cannot arrive anywhere else.
    // The explicit route (485) keeps it answering at exactly the registered path whatever the
    // conventional routes do; the exchange below quotes the same fixed address Connect sent.
    [HttpGet("/GoogleCalendar/Callback")]
    public async Task<IActionResult> Callback(string? code, string? state, string? error)
    {
        var gate = await RequireGoogleCalendarAccessAsync();
        if (gate != null) return gate;

        if (!string.IsNullOrWhiteSpace(error))
        {
            TempData["Error"] = "Google Calendar connection was cancelled or denied.";
            return RedirectToAction("Profile", "Account");
        }

        int agentIdFromState;
        try
        {
            var unprotected = _stateProtector.Unprotect(state ?? string.Empty);
            var parts = unprotected.Split('|');
            agentIdFromState = int.Parse(parts[0]);
            var ticks = long.Parse(parts[1]);
            if (DateTime.UtcNow.Ticks - ticks > TimeSpan.FromMinutes(10).Ticks)
            {
                TempData["Error"] = "The Google Calendar connection request expired. Please try again.";
                return RedirectToAction("Profile", "Account");
            }
        }
        catch
        {
            TempData["Error"] = "The Google Calendar connection request was invalid. Please try again.";
            return RedirectToAction("Profile", "Account");
        }

        if (agentIdFromState != AgentId)
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            TempData["Error"] = "Google did not return an authorization code.";
            return RedirectToAction("Profile", "Account");
        }

        try
        {
            var redirectUri = PortalUrlHelper.GoogleCalendarRedirectUri(_configuration);
            var tokenResult = await _googleCalendar.ExchangeCodeAsync(code, redirectUri);

            // 683 (audit 2026-11-26, W09-09): without the account's email iPro cannot tell a different Google account
            // from the one before, so it would keep the old account's event ids and copies (the open follow-ups then
            // never reach the new calendar). Nothing is changed; the adviser connects again.
            if (string.IsNullOrWhiteSpace(tokenResult.AccountEmail))
            {
                TempData["Error"] = AccountUnreadMessage;
                return RedirectToAction("Profile", "Account");
            }

            // 632: the lock the sync takes before each write (GoogleCalendarSyncJob.SaveForThisConnectionAsync), taken
            // before anything is read, so a run saving now finishes first and everything below sees what it wrote,
            // and a run saving after sees the account this changes.
            var existingId = await _db.GoogleCalendarConnections.AsNoTracking().Where(c => c.AgentUserId == AgentId).Select(c => (int?)c.Id).FirstOrDefaultAsync();
            await using var transaction = await _db.Database.BeginTransactionAsync();
            if (existingId != null)
            {
                await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `GoogleCalendarConnections` WHERE `Id` = {existingId.Value} FOR UPDATE");
            }
            var existing = await _db.GoogleCalendarConnections.FirstOrDefaultAsync(c => c.AgentUserId == AgentId);
            if (existing == null)
            {
                existing = new GoogleCalendarConnection { AgentUserId = AgentId, ConnectedAt = DateTime.UtcNow };
                await _db.GoogleCalendarConnections.AddAsync(existing);
            }

            // 632 (2026-11-24, the 2026-09-17 audit's E-5): the follow-ups keep their Google event ids through a
            // Disconnect, so the same account connected again is not sent them twice. Another account's calendar
            // does not have those events, and the push only sends follow-ups with no id: connecting a different
            // account sent it nothing, ever. Now the ids are forgotten when the account is a different one, so the
            // open follow-ups go to the new calendar, and the copies of the old account's events go too (they are
            // that account's data, and its sync will not run again to correct them). An account never remembered
            // (connected and disconnected before this) counts as the same one, as before.
            var previous = await GoogleCalendarAccountMemory.RememberedAsync(_db, AgentId)
                ?? (string.IsNullOrWhiteSpace(existing.GoogleAccountEmail) ? null : GoogleCalendarAccountMemory.Hash(AgentId, existing.GoogleAccountEmail));
            var otherAccount = !string.IsNullOrWhiteSpace(tokenResult.AccountEmail)
                && previous != null
                && previous != GoogleCalendarAccountMemory.Hash(AgentId, tokenResult.AccountEmail);
            if (otherAccount)
            {
                await _db.ClientFollowUps
                    .Where(f => f.GoogleEventId != null && _db.Clients.Any(c => c.Id == f.ClientId && c.AgentUserId == AgentId))
                    .ExecuteUpdateAsync(u => u.SetProperty(f => f.GoogleEventId, (string?)null));
                await _db.ExternalCalendarEvents.Where(e => e.AgentUserId == AgentId).ExecuteDeleteAsync();
            }
            if (!string.IsNullOrWhiteSpace(tokenResult.AccountEmail))
            {
                await GoogleCalendarAccountMemory.RememberAsync(_db, AgentId, tokenResult.AccountEmail);
            }

            existing.GoogleAccountEmail = tokenResult.AccountEmail;
            existing.EncryptedAccessToken = _tokenProtector.Protect(tokenResult.AccessToken);
            existing.EncryptedRefreshToken = _tokenProtector.Protect(tokenResult.RefreshToken);
            existing.AccessTokenExpiresAt = tokenResult.ExpiresAt;
            existing.IsActive = true;
            existing.SyncToken = null;
            existing.FailedRuns = 0;            // 632: reconnecting is the fix the Profile notice asks for
            existing.StoppedSyncingAt = null;
            await _db.SaveChangesAsync();
            await transaction.CommitAsync();

            TempData["Success"] = otherAccount
                ? $"Connected to Google Calendar as {tokenResult.AccountEmail}. This is a different Google account from before, so your open follow-ups will be added to this calendar within 15 minutes, and the events copied from the other account were removed from your calendar here."
                : $"Connected to Google Calendar as {tokenResult.AccountEmail}.";
        }
        catch (InvalidOperationException ex) when (GoogleCalendarService.IsForAdviser(ex))
        {
            TempData["Error"] = ex.Message;
        }
        catch (Exception ex)
        {
            // 683 (audit 2026-11-26, W09-08): a timeout at Google, an answer that cannot be read or a database error
            // showed the error page, or its raw text (any InvalidOperationException, EF's included). It is logged,
            // and the adviser reads one plain sentence; the transaction above rolls back, so nothing half-saved stays.
            HttpContext?.RequestServices?.GetService<ILogger<GoogleCalendarController>>()?.LogError(ex, "Google Calendar connect failed for adviser {AgentId}", AgentId);
            TempData["Error"] = ConnectFailedMessage;
        }

        return RedirectToAction("Profile", "Account");
    }

    public const string AccountUnreadMessage = "Google did not tell iPro which Google account you connected, so nothing was changed. Please try connecting again.";
    public const string ConnectFailedMessage = "iPro could not finish connecting your Google Calendar. Nothing was changed. Please try again in a few minutes.";

    // 762 (the owner, 2026-12-13): Sync now on the Follow-up Calendar. The sync itself runs in the background
    // (GoogleCalendarSyncJob.SyncNowAsync, behind the fifteen-minute run's own lock); the page then asks SyncStatus
    // until the connection's last-synced time moves, and loads itself again. One press a minute per account.
    // 763: the wait between presses was a minute. A change made on a phone can take a minute to reach Google, so the
    // first sync often finds nothing and the adviser presses again: fifteen seconds still stops a held-down button.
    public static readonly TimeSpan SyncNowWait = TimeSpan.FromSeconds(15);
    public const string SyncNowTooSoon = "A sync with Google Calendar was started a few seconds ago. Please wait a moment, then press Sync now again.";
    public const string SyncNowNotConnected = "Google Calendar is not connected. Connect it on your Profile page first.";

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SyncNow(int? year, int? month)
    {
        var gate = await RequireGoogleCalendarAccessAsync();
        if (gate != null) return gate;

        var back = year is >= 2000 and <= 2100 && month is >= 1 and <= 12
            ? $"/portal/Clients/Calendar?year={year}&month={month}"
            : "/portal/Clients/Calendar";
        var connection = await _db.GoogleCalendarConnections.AsNoTracking()
            .Where(c => c.AgentUserId == AgentId && c.IsActive)
            .Select(c => new { c.LastSyncedAt })
            .FirstOrDefaultAsync();
        if (connection == null)
        {
            TempData["Error"] = SyncNowNotConnected;
            return Redirect(back);
        }

        var cache = HttpContext.RequestServices.GetService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
        var key = $"gcal-sync-now:{AgentId}";
        if (cache != null && cache.TryGetValue(key, out _))
        {
            TempData["Error"] = SyncNowTooSoon;
            return Redirect(back);
        }
        var jobs = HttpContext.RequestServices.GetService<Hangfire.IBackgroundJobClient>();
        if (jobs == null)
        {
            TempData["Error"] = ConnectFailedMessage;
            return Redirect(back);
        }
        var agentId = AgentId;
        jobs.Enqueue<IPRO.Scheduler.GoogleCalendarSyncJob>(job => job.SyncNowAsync(agentId));
        cache?.Set(key, true, SyncNowWait);

        var since = (connection.LastSyncedAt ?? DateTime.MinValue).Ticks;
        return Redirect(back + (back.Contains('?') ? "&" : "?") + "syncing=" + since);
    }

    // 762: what the waiting page asks. Only the last-synced time of the signed-in account's own connection.
    [HttpGet]
    public async Task<IActionResult> SyncStatus()
    {
        var last = await _db.GoogleCalendarConnections.AsNoTracking()
            .Where(c => c.AgentUserId == AgentId && c.IsActive)
            .Select(c => c.LastSyncedAt)
            .FirstOrDefaultAsync();
        Response.Headers["Cache-Control"] = "no-store";
        return Json(new { lastSynced = (last ?? DateTime.MinValue).Ticks.ToString() });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Disconnect()
    {
        if (OwnerOnlyAreas.IsTeamMember(User))
        {
            TempData["Error"] = OwnerOnlyAreas.Message;
            return Redirect("/portal/Dashboard");
        }
        var connection = await _db.GoogleCalendarConnections.AsNoTracking().FirstOrDefaultAsync(c => c.AgentUserId == AgentId);
        if (connection != null)
        {
            try
            {
                var refreshToken = _tokenProtector.Unprotect(connection.EncryptedRefreshToken);
                await _googleCalendar.RevokeTokenAsync(refreshToken);
            }
            catch
            {
                // Best-effort revoke; still remove the local connection either way.
            }
        }

        // 490: the events copied in from Google are that person's Google data, and they leave with the
        // connection -- someone who disconnects expects nothing of theirs to stay behind, the privacy
        // policy reads that way, and Google's reviewer watches this exact step. Follow-ups are IPRO
        // records and stay; their GoogleEventId stays too, so a later reconnect does not push them to
        // Google a second time. Runs whether or not a connection row was found, so copies left behind by
        // a disconnect from before 490 go the next time the button is pressed.
        //
        // 632 (2026-11-24, the 2026-09-17 audit's E-2): one transaction, the connection's row first. A sync
        // running for this adviser takes that row's lock before each write (GoogleCalendarSyncJob
        // .SaveForThisConnectionAsync), so deleting it waits for a write in progress, and the copies are then
        // deleted by a statement that sees that write. The copies were read before the delete and removed one by
        // one, which left behind any copy a sync wrote in between, with no connection left to show or remove it.
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await _db.GoogleCalendarConnections.Where(c => c.AgentUserId == AgentId).ExecuteDeleteAsync();
        var copies = await _db.ExternalCalendarEvents.Where(e => e.AgentUserId == AgentId).ExecuteDeleteAsync();
        // 760: deletes still waiting to be tried at Google leave with the connection (its token is revoked above, so
        // they could never be made; the sync job dropped them on its next run, now they go at once).
        await _db.GoogleCalendarPendingDeletes.Where(p => p.AgentUserId == AgentId).ExecuteDeleteAsync();
        await transaction.CommitAsync();

        TempData["Success"] = copies == 0
            ? "Google Calendar disconnected."
            : $"Google Calendar disconnected. {copies} event{(copies == 1 ? "" : "s")} copied from Google removed from your calendar; your follow-ups are untouched.";
        return RedirectToAction("Profile", "Account");
    }

    private async Task<IActionResult?> RequireGoogleCalendarAccessAsync()
    {
        // 678 (audit A-1): the connection sends every open follow-up, with client names, to the Google account
        // connected, so it is the owner's alone; the middleware refuses team members first.
        if (OwnerOnlyAreas.IsTeamMember(User))
        {
            TempData["Error"] = OwnerOnlyAreas.Message;
            return Redirect("/portal/Dashboard");
        }
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.GoogleCalendarSync);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Profile", "Account");
    }
}
