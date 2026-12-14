using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Utility;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 762 (the owner, 2026-12-13: "yes add a sync now button"): Google Calendar and iPro meet every fifteen
// minutes, and an adviser who has just changed something in Google waits for the next quarter hour. Sync now on the
// Follow-up Calendar queues one sync of that adviser's own calendar, behind the same lock as the fifteen-minute run,
// and the page waits in view until the connection's last-synced time moves.
public class SyncNow762Tests
{
    [Fact]
    public async Task Sync_now_syncs_the_adviser_named_and_nobody_else()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var mine = await SeedAgentAsync(db, "now-a");
        var other = await SeedAgentAsync(db, "now-b");
        await SeedConnectionAsync(db, provider, mine);
        await SeedConnectionAsync(db, provider, other);
        var google = new StubGoogle();

        await Job(db, google, provider, new Grant()).SyncNowAsync(mine);

        db.ChangeTracker.Clear();
        Assert.NotNull((await db.GoogleCalendarConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == mine)).LastSyncedAt);
        Assert.Null((await db.GoogleCalendarConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == other)).LastSyncedAt);
        Assert.Equal(1, google.ListCalls);
    }

    [Fact]
    public async Task Sync_now_does_nothing_without_the_package_or_for_a_closed_account()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var noPackage = await SeedAgentAsync(db, "now-c");
        var closed = await SeedAgentAsync(db, "now-d", isActive: false);
        var notConnected = await SeedAgentAsync(db, "now-e");
        await SeedConnectionAsync(db, provider, noPackage);
        await SeedConnectionAsync(db, provider, closed);
        var google = new StubGoogle();
        var job = Job(db, google, provider, new Grant(noPackage));

        await job.SyncNowAsync(noPackage);
        await job.SyncNowAsync(closed);
        await job.SyncNowAsync(notConnected);

        Assert.Equal(0, google.ListCalls);
        Assert.False(await db.GoogleCalendarConnections.AsNoTracking().AnyAsync(c => c.LastSyncedAt != null));
    }

    // "Your calendar stopped syncing" is told after eight failed runs, two hours. A button pressed eight times in
    // eight minutes is not that.
    [Fact]
    public async Task A_sync_now_that_fails_is_not_counted_as_a_failed_run()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "now-f");
        await SeedConnectionAsync(db, provider, agent);
        var google = new StubGoogle { ListFails = true };
        var job = Job(db, google, provider, new Grant());

        await job.SyncNowAsync(agent);
        db.ChangeTracker.Clear();
        var afterNow = await db.GoogleCalendarConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == agent);
        Assert.Equal(0, afterNow.FailedRuns);
        Assert.Null(afterNow.LastSyncedAt);

        // The fifteen-minute run still counts its own.
        await job.RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(1, (await db.GoogleCalendarConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == agent)).FailedRuns);
    }

    // Two syncs of one calendar at once each create the same new follow-up at Google (632, E-4). By default
    // Hangfire's lock is per method, which would let Sync now run beside the fifteen-minute run.
    [Fact]
    public void Sync_now_and_the_run_wait_on_one_lock_and_neither_is_retried()
    {
        var run = typeof(GoogleCalendarSyncJob).GetMethod(nameof(GoogleCalendarSyncJob.RunAsync))!;
        var now = typeof(GoogleCalendarSyncJob).GetMethod(nameof(GoogleCalendarSyncJob.SyncNowAsync))!;
        foreach (var method in new[] { run, now })
        {
            var lockOn = method.GetCustomAttribute<DisableConcurrentExecutionAttribute>();
            Assert.NotNull(lockOn);
            Assert.Equal(GoogleCalendarSyncJob.SyncLock, lockOn!.Resource);
            Assert.Equal(0, method.GetCustomAttribute<AutomaticRetryAttribute>()!.Attempts);
        }
        Assert.False(string.IsNullOrWhiteSpace(GoogleCalendarSyncJob.SyncLock));
    }

    [Fact]
    public async Task The_button_queues_one_sync_of_the_signed_in_account_and_a_second_press_within_a_minute_is_refused()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "now-g");
        await SeedConnectionAsync(db, provider, agent);
        var jobs = new QueuedJobs();
        var services = new ServiceCollection().AddMemoryCache().AddSingleton<IBackgroundJobClient>(jobs).BuildServiceProvider();

        var first = Assert.IsType<RedirectResult>(await Controller(db, provider, agent, services, new Grant()).SyncNow(2026, 12));
        Assert.Equal("/portal/Clients/Calendar?year=2026&month=12&syncing=" + DateTime.MinValue.Ticks, first.Url);
        var queued = Assert.Single(jobs.Queued);
        Assert.Equal(typeof(GoogleCalendarSyncJob), queued.Type);
        Assert.Equal(nameof(GoogleCalendarSyncJob.SyncNowAsync), queued.Method.Name);
        Assert.Equal(agent, Assert.Single(queued.Args));

        var again = Controller(db, provider, agent, services, new Grant());
        var second = Assert.IsType<RedirectResult>(await again.SyncNow(2026, 12));
        Assert.Equal("/portal/Clients/Calendar?year=2026&month=12", second.Url);
        Assert.Equal(GoogleCalendarController.SyncNowTooSoon, again.TempData["Error"]);
        Assert.Single(jobs.Queued);

        // A month that is not a month goes back to the calendar's own default, never into the address as typed.
        var other = await SeedAgentAsync(db, "now-h");
        await SeedConnectionAsync(db, provider, other);
        var odd = Assert.IsType<RedirectResult>(await Controller(db, provider, other, services, new Grant()).SyncNow(2026, 99));
        Assert.StartsWith("/portal/Clients/Calendar?syncing=", odd.Url);
    }

    [Fact]
    public async Task The_button_queues_nothing_without_a_connection_or_without_the_package()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var notConnected = await SeedAgentAsync(db, "now-i");
        var noPackage = await SeedAgentAsync(db, "now-j");
        await SeedConnectionAsync(db, provider, noPackage);
        var jobs = new QueuedJobs();
        var services = new ServiceCollection().AddMemoryCache().AddSingleton<IBackgroundJobClient>(jobs).BuildServiceProvider();

        var controller = Controller(db, provider, notConnected, services, new Grant(noPackage));
        var result = Assert.IsType<RedirectResult>(await controller.SyncNow(null, null));
        Assert.Equal("/portal/Clients/Calendar", result.Url);
        Assert.Equal(GoogleCalendarController.SyncNowNotConnected, controller.TempData["Error"]);

        var refused = await Controller(db, provider, noPackage, services, new Grant(noPackage)).SyncNow(null, null);
        Assert.IsType<RedirectToActionResult>(refused);
        Assert.Empty(jobs.Queued);
    }

    [Fact]
    public async Task The_waiting_page_is_told_only_the_last_synced_time_of_its_own_connection()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "now-k");
        var other = await SeedAgentAsync(db, "now-l");
        await SeedConnectionAsync(db, provider, agent);
        await SeedConnectionAsync(db, provider, other, lastSyncedAt: new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc));
        var services = new ServiceCollection().AddMemoryCache().BuildServiceProvider();

        var json = Assert.IsType<JsonResult>(await Controller(db, provider, agent, services, new Grant()).SyncStatus());
        var text = System.Text.Json.JsonSerializer.Serialize(json.Value);
        Assert.Equal("{\"lastSynced\":\"" + DateTime.MinValue.Ticks + "\"}", text);
    }

    [Fact]
    public void The_calendar_page_offers_the_button_and_waits_in_view()
    {
        var view = Read(Path.Combine("src", "IPRO.Web", "Views", "Clients", "Calendar.cshtml"));
        Assert.Contains("action=\"/portal/GoogleCalendar/SyncNow\"", view);
        Assert.Contains("@Html.AntiForgeryToken()", view);
        Assert.Contains("Sync now", view);
        Assert.Contains("fa-hourglass-half", view);
        Assert.Contains("role=\"status\"", view);
        Assert.Contains("/portal/GoogleCalendar/SyncStatus", view);
        Assert.Contains("<script nonce=\"@Context.GetCspNonce()\">", view);
        // 763: a finished sync says so (one that found nothing new looked like nothing had happened), and the wait
        // between presses is fifteen seconds, not a minute.
        Assert.Contains("data-done=\"@(MonthUrl(monthStart))&synced=1\"", view);
        Assert.Contains("id=\"google-sync-done\"", view);
        Assert.Contains("var synced = googleSyncNow && !syncing && Context.Request.Query[\"synced\"].ToString() == \"1\";", view);
        Assert.Equal(TimeSpan.FromSeconds(15), GoogleCalendarController.SyncNowWait);

        var action = typeof(GoogleCalendarController).GetMethod(nameof(GoogleCalendarController.SyncNow))!;
        Assert.NotNull(action.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());

        var controller = Read(Path.Combine("src", "IPRO.Web", "Controllers", "ClientsController.cs"));
        Assert.Contains("ViewBag.GoogleSyncNow = googleConnected && !OwnerOnlyAreas.IsTeamMember(User)", controller);
    }

    // ---- the small items released with it (758, 760, 692) -------------------------------------------------

    // 760: deletes still waiting to be tried at Google leave with the connection, at once.
    [Fact]
    public async Task Disconnect_removes_the_accounts_own_waiting_deletes_and_nobody_elses()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = await SeedAgentAsync(db, "now-m");
        var other = await SeedAgentAsync(db, "now-n");
        await SeedConnectionAsync(db, provider, agent);
        await SeedConnectionAsync(db, provider, other);
        foreach (var owner in new[] { agent, other })
        {
            db.Add(new GoogleCalendarPendingDelete
            {
                AgentUserId = owner, GoogleCalendarId = "primary", GoogleEventId = "evt-760-" + owner,
                AccountHash = GoogleCalendarAccountMemory.Hash(owner, $"calendar{owner}@example.test"), CreatedAt = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var services = new ServiceCollection().AddMemoryCache().BuildServiceProvider();

        await Controller(db, provider, agent, services, new Grant()).Disconnect();

        var left = await db.GoogleCalendarPendingDeletes.AsNoTracking().Select(p => p.AgentUserId).ToListAsync();
        Assert.Equal(new[] { other }, left);
        Assert.False(await db.GoogleCalendarConnections.AsNoTracking().AnyAsync(c => c.AgentUserId == agent));
    }

    // 758: a visitor's address in an Information line is the masked form, as every Warning and Error line (X04-02).
    [Fact]
    public void The_public_forms_log_a_visitors_address_masked()
    {
        var code = Read(Path.Combine("src", "IPRO.Web", "Controllers", "PublicWebsiteController.cs"));
        Assert.Contains("submissionType, EmailSendText.Recipient(model.Email), NormalizeHost(Request.Host.Host));", code);
        Assert.Contains("nothing was created.\", EmailSendText.Recipient(email), website.AgentUserId);", code);
        Assert.DoesNotContain("submissionType, model.Email,", code);
        Assert.DoesNotContain("nothing was created.\", email, website.AgentUserId);", code);
        Assert.Equal("v***@example.test", IPRO.Email.EmailSendText.Recipient("visitor@example.test"));
    }

    // 692: a stored zone that is not one of the choices is offered, so saving the profile does not store Eastern.
    [Fact]
    public void The_profile_offers_a_stored_time_zone_that_is_not_one_of_its_choices()
    {
        var view = Read(Path.Combine("src", "IPRO.Web", "Views", "Account", "Profile.cshtml"));
        Assert.Contains("@if (!string.IsNullOrWhiteSpace(Model.TimeZone) && !timeZones.Contains(Model.TimeZone))", view);
        Assert.Contains("<option value=\"@Model.TimeZone\">@Model.TimeZone</option>", view);
    }

    // ---- helpers ------------------------------------------------------------------------------------------

    private static GoogleCalendarSyncJob Job(IPRODbContext db, IGoogleCalendarService google, IDataProtectionProvider provider,
        IPRO.Business.Interfaces.IPackageEntitlementService entitlements) =>
        new(db, google, provider, entitlements, NullLogger<GoogleCalendarSyncJob>.Instance);

    private static GoogleCalendarController Controller(IPRODbContext db, IDataProtectionProvider provider, int agentId, IServiceProvider services,
        IPRO.Business.Interfaces.IPackageEntitlementService entitlements)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"))
        };
        var controller = new GoogleCalendarController(db, new StubGoogle(), entitlements, new ConfigurationBuilder().Build(), provider)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        controller.Url = new NoUrls(controller.ControllerContext);   // RedirectToAction asks for one
        return controller;
    }

    private static async Task<int> SeedAgentAsync(IPRODbContext db, string prefix, bool isActive = true)
    {
        var agent = new AgentUser
        {
            UserName = $"{prefix}-{Guid.NewGuid():N}"[..20],
            Email = $"{prefix}-{Guid.NewGuid():N}"[..12] + "@example.test",
            FirstName = "Calendar", LastName = "Adviser",
            DomainName = $"{prefix}-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario",
            IsActive = isActive
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return agent.Id;
    }

    private static async Task SeedConnectionAsync(IPRODbContext db, IDataProtectionProvider provider, int agentId, DateTime? lastSyncedAt = null)
    {
        var tokens = provider.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1");
        db.Add(new GoogleCalendarConnection
        {
            AgentUserId = agentId,
            GoogleAccountEmail = $"calendar{agentId}@example.test",
            EncryptedAccessToken = tokens.Protect("access-token"),
            EncryptedRefreshToken = tokens.Protect("refresh-token"),
            AccessTokenExpiresAt = DateTime.UtcNow.AddHours(1),
            SyncToken = "sync-0",
            LocalTimesResyncedAt = DateTime.UtcNow,
            LastSyncedAt = lastSyncedAt
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }

    private sealed class StubGoogle : IGoogleCalendarService
    {
        public bool ListFails { get; init; }
        public int ListCalls { get; private set; }

        public string BuildAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri) => throw new NotSupportedException();
        public Task<(string AccessToken, DateTime ExpiresAt)> RefreshAccessTokenAsync(string refreshToken) =>
            Task.FromResult(("access-refreshed", DateTime.UtcNow.AddHours(1)));
        public Task<GoogleEventListResult> ListEventsAsync(string accessToken, string calendarId, string? syncToken)
        {
            ListCalls++;
            if (ListFails) throw new System.Net.Http.HttpRequestException("Google answered 503");
            return Task.FromResult(new GoogleEventListResult(Array.Empty<GoogleCalendarEventData>(), "sync-next", false));
        }
        public Task<string> CreateEventAsync(string accessToken, string calendarId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => throw new NotSupportedException();
        public Task UpdateEventAsync(string accessToken, string calendarId, string googleEventId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => Task.CompletedTask;
        public Task DeleteEventAsync(string accessToken, string calendarId, string googleEventId) => Task.CompletedTask;
        public Task DeleteEventOrThrowAsync(string accessToken, string calendarId, string googleEventId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RevokeTokenAsync(string token) => Task.CompletedTask;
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

    private sealed class QueuedJobs : IBackgroundJobClient
    {
        public List<Job> Queued { get; } = new();
        public string Create(Job job, IState state)
        {
            Assert.IsType<EnqueuedState>(state);
            Queued.Add(job);
            return Queued.Count.ToString();
        }
        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }

    private sealed class NoUrls(ActionContext context) : IUrlHelper
    {
        public ActionContext ActionContext { get; } = context;
        public string? Action(Microsoft.AspNetCore.Mvc.Routing.UrlActionContext actionContext) => "/portal/" + actionContext.Controller + "/" + actionContext.Action;
        public string? Content(string? contentPath) => contentPath;
        public bool IsLocalUrl(string? url) => true;
        public string? Link(string? routeName, object? values) => null;
        public string? RouteUrl(Microsoft.AspNetCore.Mvc.Routing.UrlRouteContext routeContext) => null;
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
