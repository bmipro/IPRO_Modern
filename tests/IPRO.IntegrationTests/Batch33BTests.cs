using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 33, writer B.
// X06-02  every other test makes controllers and services by hand, with fakes; nothing built the service container
//         Program.cs makes in IPRO.Web or IPRO.Admin. A constructor parameter registered in one app and not the other
//         passed the suite and failed on first use in production (a SuperAdmin page, or a Hangfire job at night).
//         Here each app is started in memory from its own Program.cs (WebApplicationFactory), on a new database of
//         its own, with the container checked as it is built (ValidateOnBuild: every registration can be made;
//         ValidateScopes: nothing request-scoped is taken from the root). Then every controller and every Hangfire
//         job is made from that container, the way MVC and Hangfire make them.
//
// What the start-up settings below change, and why (everything else is the app's own appsettings.json):
//   environment "Testing"      not Development: no appsettings.Development.json (its email-to-a-folder setting), and
//                              the Production-only branches stay off too. Closest to production without its secrets.
//   DefaultConnection          this class's own new database (TestDatabase's name shape, so its sweep drops a leftover).
//                              The database is created empty first: the Hangfire storage connects to it before
//                              MigrateAsync runs.
//   Jobs:RecurringDisabled     no Hangfire server and no schedule: nothing runs a job against the test database.
//   Email:Provider "Azure"     the one provider (a machine's own Email__Provider must not change the test).
//   App:Environment ""         never a staging copy, whatever the machine has set.
//   Azure:StorageConnection... the local storage emulator. appsettings.json holds a placeholder that is no connection
//                              string, and the blob service is made outside the step guard at start-up. Without the
//                              emulator the two container steps fail inside StartupGuard.RunStepAsync, logged, and
//                              the start goes on (a few seconds of retries).
//   Azure:StorageAccountName "" NewsletterMediaProxy is static: the placeholder name must not leak into other tests.
//   PayPal:IsSandbox false     the QA package seeder calls PayPal's sandbox when this is true; nothing here may.
//   Key Vault and the key-ring copy are left unset: both are off outside App Service (KeyRingCopy.AzureKeyFolder).
//
// Expect a minute or two per app on the work PC (all migrations and the start-up steps on an empty database). The
// two classes share one collection so they start one after the other: both take the server-wide "ipro_startup" lock.
public static class Batch33BApps
{
    public const string Collection = "Batch33B apps started in memory";
    public const string EnvironmentName = "Testing";

    public static IReadOnlyDictionary<string, string> Settings(string connectionString) => new Dictionary<string, string>
    {
        ["ConnectionStrings:DefaultConnection"] = connectionString,
        ["Jobs:RecurringDisabled"] = "true",
        ["Email:Provider"] = "Azure",
        ["Email:AzureCommunicationConnectionString"] = "",
        ["App:Environment"] = "",
        ["Azure:StorageConnectionString"] = "UseDevelopmentStorage=true",
        ["Azure:StorageAccountName"] = "",
        ["PayPal:IsSandbox"] = "false",
        ["PayPal:ClientId"] = "",
        ["AzureDomainAutomation:Enabled"] = "false",
        ["Admin:RecoveryReset"] = "false",
    };

    // No redirect is followed (a test reads where it goes), and HTTPS as every real request is.
    public static HttpClient Client<T>(WebApplicationFactory<T> app) where T : class =>
        app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });

    // What MVC's controller activator does (TypeActivatorCache): a factory per type, every argument from the request's
    // services. A controller with an unregistered parameter, or two usable constructors, fails here as it would there.
    public static async Task<int> MakeEveryControllerAsync(IServiceProvider root)
    {
        var parts = root.GetRequiredService<ApplicationPartManager>();
        var feature = new ControllerFeature();
        parts.PopulateFeature(feature);
        var failures = new List<string>();
        await using (var scope = root.CreateAsyncScope())
        {
            foreach (var controller in feature.Controllers)
            {
                try
                {
                    var instance = ActivatorUtilities.CreateFactory(controller.AsType(), Type.EmptyTypes)(scope.ServiceProvider, Array.Empty<object?>());
                    (instance as IDisposable)?.Dispose();
                }
                catch (Exception ex)
                {
                    failures.Add($"{controller.FullName}: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        Assert.True(failures.Count == 0, "Controllers the real container cannot make:\n" + string.Join("\n", failures));
        return feature.Controllers.Count;
    }

    // What Hangfire's activator does in an ASP.NET Core app (AspNetCoreJobActivator): inside a scope of the job's own,
    // the job is taken from the container if registered, otherwise made with ActivatorUtilities.
    public static async Task MakeEachJobAsync(IServiceProvider root, IEnumerable<Type> jobs)
    {
        var failures = new List<string>();
        foreach (var type in jobs)
        {
            await using var scope = root.CreateAsyncScope();
            try
            {
                var job = ActivatorUtilities.GetServiceOrCreateInstance(scope.ServiceProvider, type);
                if (!type.IsInstanceOfType(job)) failures.Add($"{type.FullName}: made a {job.GetType().FullName}");
            }
            catch (Exception ex)
            {
                failures.Add($"{type.FullName}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        Assert.True(failures.Count == 0, "Jobs the real container cannot make:\n" + string.Join("\n", failures));
    }

    public static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }
}

// Every job class Hangfire runs. All of them run in IPRO.Web, the only app with a Hangfire server, including the one
// IPRO.Admin enqueues (TemplateRetiredNoticeJob): so each must be made from IPRO.Web's container. The last test below
// keeps this list equal to the jobs the code schedules or enqueues.
public static class Batch33BJobs
{
    public static readonly Type[] All =
    {
        // Recurring (src/IPRO.Web/Program.cs).
        typeof(IPRO.Scheduler.NewsLetterDispatchJob),
        typeof(IPRO.Scheduler.PollDispatchJob),
        typeof(IPRO.Scheduler.DidYouKnowEmailDispatchJob),
        typeof(IPRO.Scheduler.DripCampaignJob),
        typeof(IPRO.Scheduler.SubscriptionBillingJob),
        typeof(IPRO.Scheduler.DomainAutomationJob),
        typeof(IPRO.Scheduler.RecurringClientInvoiceJob),
        typeof(IPRO.Scheduler.GoogleCalendarSyncJob),
        typeof(IPRO.Scheduler.ClientLifeEventReminderJob),
        typeof(IPRO.Scheduler.CampaignAutoStartJob),
        typeof(IPRO.Scheduler.OverdueInvoiceReminderJob),
        typeof(IPRO.Scheduler.FollowUpReminderJob),
        typeof(IPRO.Scheduler.ReferralJob),
        typeof(IPRO.Scheduler.ClientRecycleBinPurgeJob),
        typeof(IPRO.Scheduler.AiDailyDigestJob),
        typeof(IPRO.Scheduler.TrialReminderJob),
        typeof(IPRO.Scheduler.ECardDispatchJob),
        typeof(IPRO.Scheduler.ELetterDispatchJob),
        typeof(IPRO.Scheduler.CertificateExpiryJob),
        typeof(IPRO.Scheduler.FreeAddressCertificateJob),
        typeof(IPRO.Scheduler.PageViewRetentionJob),
        typeof(IPRO.Scheduler.WebsiteSpamAttemptPurgeJob),
        typeof(IPRO.Scheduler.BuilderImportCopyPurgeJob),
        typeof(IPRO.Scheduler.DatabaseDumpJob),
        typeof(IPRO.Scheduler.SuspendedAccountReviewJob),
        typeof(IPRO.Scheduler.BuilderBetaJob),
        typeof(IPRO.Scheduler.HeldLeadNotificationJob),
        typeof(IPRO.Scheduler.StuckSendWatchJob),
        typeof(IPRO.Scheduler.UnsubscribeNoticeJob),
        typeof(IPRO.Scheduler.StripeDeauthorizationJob),
        typeof(IPRO.Scheduler.UnpaidSignupRemovalJob),
        typeof(IPRO.Scheduler.CancelledAccountsDueJob),
        typeof(IPRO.Web.Infrastructure.DocumentRequestReminderJob),
        typeof(IPRO.Web.Infrastructure.BookingReminderJob),
        typeof(IPRO.Web.Infrastructure.FileScanJob),
        // Enqueued or scheduled one at a time.
        typeof(IPRO.Web.Infrastructure.PasswordResetEmailJob),
        typeof(IPRO.Web.Infrastructure.SignInLockNoticeJob),
        typeof(IPRO.Web.Infrastructure.SecurityNoticeJob),   // 805
        typeof(IPRO.Web.Infrastructure.HeldCodeLockRetryJob),
        typeof(IPRO.Web.Infrastructure.TwoStepNoticeJob),
        typeof(IPRO.Scheduler.TemplateRetiredNoticeJob),
        typeof(IPRO.Scheduler.FirstPagesJob),   // 730
    };
}

// TestServer gives a request no client address; every real request has one, and the rate limiters count by it.
internal sealed class Batch33BClientAddress : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextStep) =>
        {
            context.Connection.RemoteIpAddress ??= IPAddress.Loopback;
            await nextStep();
        });
        next(app);
    };
}

// One app, started once for a test class, on a database of its own that is dropped afterwards.
public abstract class Batch33BAppFixture<TEntry> : IAsyncLifetime where TEntry : class
{
    private readonly string _connectionString = TestDatabase.ConnectionStringForNewDatabase();
    private AppFactory? _factory;

    public WebApplicationFactory<TEntry> App => _factory ?? throw new InvalidOperationException("The app did not start.");

    public async Task InitializeAsync()
    {
        await OnServerAsync($"CREATE DATABASE `{DatabaseName()}`");
        try
        {
            var factory = new AppFactory(_connectionString);
            _factory = factory;
            // Builds the container (ValidateOnBuild throws here), runs Program.cs's start-up block and starts the host.
            await Task.Run(() => factory.Server);
        }
        catch
        {
            await StopAndDropAsync();
            throw;
        }
    }

    public Task DisposeAsync() => StopAndDropAsync();

    private async Task StopAndDropAsync()
    {
        var factory = _factory;
        _factory = null;
        try
        {
            if (factory != null) await factory.DisposeAsync();
        }
        finally
        {
            // Program.cs hands Hangfire the app's logger factory through a static. Once the app is disposed, that
            // factory is too, and any later test that builds a Hangfire attribute (AutomaticRetry asks for a logger
            // in its constructor) would throw ObjectDisposedException. Hand the static back empty.
            Hangfire.Logging.LogProvider.SetCurrentLogProvider(null);
            await OnServerAsync($"DROP DATABASE IF EXISTS `{DatabaseName()}`");
        }
    }

    public string DatabaseName() => new MySqlConnector.MySqlConnectionStringBuilder(_connectionString).Database;

    // The settings reached Program.cs before it read them: the app's own context points at this class's database,
    // not at appsettings.json's placeholder.
    public void AssertUsesItsOwnDatabase()
    {
        using var scope = App.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IPRO.DataAccess.IPRODbContext>();
        Assert.Equal(DatabaseName(), Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GetDbConnection(db.Database).Database);
    }

    private async Task OnServerAsync(string sql)
    {
        var server = new MySqlConnector.MySqlConnectionStringBuilder(_connectionString) { Database = "" };
        await using var connection = new MySqlConnector.MySqlConnection(server.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class AppFactory : WebApplicationFactory<TEntry>
    {
        private readonly string _connectionString;

        public AppFactory(string connectionString) => _connectionString = connectionString;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Host settings reach Program.cs as command-line arguments, so they are seen before builder.Build().
            builder.UseEnvironment(Batch33BApps.EnvironmentName);
            foreach (var (key, value) in Batch33BApps.Settings(_connectionString))
                builder.UseSetting(key, value);
            builder.UseDefaultServiceProvider(options =>
            {
                options.ValidateScopes = true;
                options.ValidateOnBuild = true;
            });
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, Batch33BClientAddress>());
        }
    }
}

// The type parameter only names the app's assembly: both apps have a top-level Program, and the two names would clash.
public sealed class Batch33BWebApp : Batch33BAppFixture<IPRO.Web.Controllers.AccountController>
{
}

public sealed class Batch33BAdminApp : Batch33BAppFixture<IPRO.Admin.Controllers.AdminController>
{
}

[Collection(Batch33BApps.Collection)]
public class Batch33BWebTests : IClassFixture<Batch33BWebApp>
{
    private readonly Batch33BWebApp _web;

    public Batch33BWebTests(Batch33BWebApp web) => _web = web;

    [Fact]
    public async Task X0602_the_portal_starts_with_every_registration_checked_and_health_answers()
    {
        using var client = Batch33BApps.Client(_web.App);
        using var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _web.AssertUsesItsOwnDatabase();
    }

    [Fact]
    public async Task X0602_every_portal_controller_is_made_from_the_real_container()
    {
        var made = await Batch33BApps.MakeEveryControllerAsync(_web.App.Services);
        Assert.True(made >= 40, $"only {made} controllers found: the scan is looking in the wrong place");
    }

    [Fact]
    public async Task X0602_every_background_job_is_made_from_the_real_container()
    {
        await Batch33BApps.MakeEachJobAsync(_web.App.Services, Batch33BJobs.All);
    }

    [Fact]
    public void X0602_the_two_start_up_services_the_bystander_switch_leaves_out_can_be_made_too()
    {
        // Jobs:RecurringDisabled (set above) skips registering these two; production registers them.
        foreach (var type in new[] { typeof(IPRO.Web.Infrastructure.GalleryTileBackfillService), typeof(IPRO.Web.Infrastructure.EmailOptOutBackfillService) })
        {
            var service = ActivatorUtilities.CreateInstance(_web.App.Services, type);
            Assert.IsType(type, service);
            (service as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task X0602_a_signed_out_visitor_to_a_portal_page_is_sent_to_the_sign_in_page_and_it_renders()
    {
        using var client = Batch33BApps.Client(_web.App);
        using var portal = await client.GetAsync("/portal/Dashboard");
        Assert.Equal(HttpStatusCode.Redirect, portal.StatusCode);
        var location = portal.Headers.Location;
        Assert.NotNull(location);
        var target = location!.IsAbsoluteUri ? location : new Uri(client.BaseAddress!, location);
        Assert.Equal("/Account/Login", target.AbsolutePath);
        Assert.Contains("ReturnUrl=/portal/Dashboard", Uri.UnescapeDataString(target.Query));

        using var signIn = await client.GetAsync(target.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        var page = await signIn.Content.ReadAsStringAsync();
        Assert.Contains("name=\"password\"", page);
        Assert.Contains("__RequestVerificationToken", page);
    }
}

[Collection(Batch33BApps.Collection)]
public class Batch33BAdminTests : IClassFixture<Batch33BAdminApp>
{
    private readonly Batch33BAdminApp _admin;

    public Batch33BAdminTests(Batch33BAdminApp admin) => _admin = admin;

    [Fact]
    public async Task X0602_SuperAdmin_starts_with_every_registration_checked_and_health_answers()
    {
        // /health is one of the two paths the Microsoft front door check lets through without a person.
        using var client = Batch33BApps.Client(_admin.App);
        using var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _admin.AssertUsesItsOwnDatabase();
    }

    [Fact]
    public async Task X0602_every_SuperAdmin_controller_is_made_from_the_real_container()
    {
        var made = await Batch33BApps.MakeEveryControllerAsync(_admin.App.Services);
        Assert.True(made >= 20, $"only {made} controllers found: the scan is looking in the wrong place");
    }
}

public class Batch33BJobListTests
{
    [Fact]
    public void X0602_the_job_list_is_exactly_the_jobs_the_code_schedules_or_enqueues()
    {
        var pattern = new Regex(@"\b(?:AddOrUpdate|Enqueue|Schedule)<([A-Za-z_][A-Za-z0-9_.]*)>");
        var bin = Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar;
        var obj = Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar;
        var named = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Batch33BApps.RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(bin, StringComparison.OrdinalIgnoreCase) || file.Contains(obj, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (Match match in pattern.Matches(File.ReadAllText(file)))
                named.Add(match.Groups[1].Value.Split('.').Last());
        }
        Assert.True(named.Count >= 30, $"only {named.Count} job names found under src: the scan is looking in the wrong place");

        var listed = new SortedSet<string>(Batch33BJobs.All.Select(t => t.Name), StringComparer.Ordinal);
        var missing = named.Where(n => !listed.Contains(n)).ToList();
        var extra = listed.Where(n => !named.Contains(n)).ToList();
        Assert.True(missing.Count == 0, "Jobs the code schedules or enqueues that Batch33BJobs.All does not list: " + string.Join(", ", missing));
        Assert.True(extra.Count == 0, "Jobs Batch33BJobs.All lists that no code schedules or enqueues: " + string.Join(", ", extra));
    }
}
