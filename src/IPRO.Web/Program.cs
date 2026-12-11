#nullable enable

using AspNetCoreRateLimit;
using Hangfire;
using Hangfire.Dashboard;
using Hangfire.Storage.MySql;
using Microsoft.AspNetCore.HttpOverrides;
using IPRO.Billing;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
using IPRO.Web.Middleware;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Application Insights is enabled via Azure's codeless auto-instrumentation agent
// (APPLICATIONINSIGHTS_CONNECTION_STRING app setting); adding the SDK here lets
// XDT_MicrosoftApplicationInsights_PreemptSdk (already set on the App Service) hand off to it, which
// is what makes the initializer below actually run instead of being bypassed by the bare agent.
builder.Services.AddApplicationInsightsTelemetry();
builder.Services.AddSingleton<ITelemetryInitializer, SensitiveDataTelemetryInitializer>();

var connStr = builder.Configuration.GetConnectionString("DefaultConnection")
             ?? throw new InvalidOperationException("ConnectionString 'DefaultConnection' not found.");
connStr = EnsureMySqlMigrationOptions(connStr);

// 683 (W10-03): the server's version is a constant. ServerVersion.AutoDetect stood inside this lambda, which runs
// for every request scope, and it opens a connection of its own to ask the server: one extra connection and round
// trip for every request and every job, before the request's own.
builder.Services.AddDbContext<IPRODbContext>(o =>
    o.UseMySql(connStr, IPRO.DataAccess.MySqlVersions.Assumed));

builder.Services.AddHangfire(config => config
   .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
   .UseSimpleAssemblyNameTypeSerializer()
   .UseRecommendedSerializerSettings()
   // 492 (owner): a job that has used up its retries is deleted from the dashboard instead of sitting
   // there until someone deletes it by hand. Every send path records its own outcome on its rows, so
   // nothing is lost with the job entry.
   .UseFilter(new AutomaticRetryAttribute { Attempts = 10, OnAttemptsExceeded = AttemptsExceededAction.Delete })
   .UseStorage(new MySqlStorage(connStr, new MySqlStorageOptions
    {
        TablesPrefix = "Hangfire_",
        // 683 (audit 2026-11-26, S01-10): how long a fetched job stays hidden from the other workers. The
        // storage's default is 30 minutes and it has no heartbeat: a job still running after that was handed to
        // a second worker and ran twice at once (the nightly AI digest and the database dump can take that
        // long). Three hours is above the longest run we accept. The same figure is how long a job whose
        // process was killed (a deploy) waits before it is run again: a daily job cut off by a restart resumes
        // up to three hours later, not thirty minutes; minutely and hourly jobs simply run at their next tick.
        InvisibilityTimeout = TimeSpan.FromHours(3)
    })));

// Config-hazard fix (2026-08-29, from the staging review round): every recurring job used to be
// registered unconditionally, and the Hangfire SERVER started unconditionally -- so any second
// boot of this codebase against a copied database (a staging box, a snapshot-rehearsal server, a
// local run with pasted prod settings) began mailing real addresses and hitting PayPal/Azure
// within sixty seconds. Jobs__RecurringDisabled=true makes an instance a bystander: no Hangfire
// server (a server on SHARED storage processes jobs even with no registrations of its own), no
// schedule registrations, and a loud log line saying so. The default (absent/false) leaves
// production exactly as it was -- no Azure config change is needed to deploy this. The
// snapshot-rehearsal runbook and any future second environment MUST set it before first boot.
var recurringJobsDisabled = builder.Configuration.GetValue<bool>("Jobs:RecurringDisabled");
if (!recurringJobsDisabled)
{
    builder.Services.AddHangfireServer(o =>
    {
        // 451: App Service gives a stopping container WEBSITES_CONTAINER_STOP_TIME_LIMIT seconds
        // (30 on both apps). Hangfire waits ShutdownTimeout for in-flight jobs before the host may
        // exit; it must fit inside that window with margin, or the container is killed mid-shutdown,
        // a worker's dequeue transaction never rolls back, and MySQL keeps the dead session's row lock
        // until it notices -- the next container's workers then stall on it (2026-09-02 16:37 UTC).
        o.ShutdownTimeout = TimeSpan.FromSeconds(10);
        o.WorkerCount = 5;
        o.Queues = new[] { "newsletters", "drip", "reminders", "default" };
    });
    // 535: gives gallery photos from before 535 their small copy, once, two minutes after start.
    builder.Services.AddHostedService<IPRO.Web.Infrastructure.GalleryTileBackfillService>();
    // 540: gives the suppressions made before 538 their reason, where the email history shows it.
    builder.Services.AddHostedService<IPRO.Web.Infrastructure.EmailOptOutBackfillService>();
}

// Liveness only -- no database or storage checks, deliberately. Azure's health check restarts an
// instance that reports unhealthy; a restart fixes a wedged worker process (the 2026-08-07 outage
// signature: instant 503s while "Running") but fixes nothing about a database outage, so external
// dependencies must not fail this probe.
builder.Services.AddHealthChecks();

//... rest unchanged...
builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();
builder.Services.AddScoped<IPasswordHasher<AgentUser>, PasswordHasher<AgentUser>>();
builder.Services.AddScoped<IPasswordHasher<Client>, PasswordHasher<Client>>();
builder.Services.AddScoped<IPasswordHasher<TeamMember>, PasswordHasher<TeamMember>>();
builder.Services.AddScoped<IAgentService, AgentService>();
// 583: the one email a sign-in lock sends, after the sign-in has answered.
builder.Services.AddSingleton<IPRO.Web.Infrastructure.ISignInLockNotices>(sp => new IPRO.Web.Infrastructure.SignInLockNotices(sp.GetRequiredService<IServiceScopeFactory>()));
// 593: two-step sign-in -- its emails, and the gate every right password passes through.
builder.Services.AddSingleton<IPRO.Web.Infrastructure.ITwoStepNotices>(sp => new IPRO.Web.Infrastructure.TwoStepNotices(sp.GetRequiredService<IServiceScopeFactory>()));
builder.Services.AddScoped(sp => new IPRO.Web.Infrastructure.TwoStepGate(
    sp.GetRequiredService<IPRODbContext>(),
    sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
    sp.GetRequiredService<IPRO.Web.Infrastructure.ITwoStepNotices>(),
    sp.GetRequiredService<IPRO.Web.Infrastructure.ISignInLockNotices>(),
    sp.GetRequiredService<ILogger<IPRO.Web.Infrastructure.TwoStepGate>>()));
builder.Services.AddScoped<IPackageEntitlementService, PackageEntitlementService>();
builder.Services.AddScoped<IClientService, ClientService>();
builder.Services.AddScoped<INewsLetterService, NewsLetterService>();
// Records SendGrid delivery events for every sender other than newsletters/drip campaigns.
builder.Services.AddScoped<IEmailDeliveryTracker, EmailDeliveryTracker>();
// The single "may we email this client?" decision point. Every dispatcher asks this and nothing
// re-implements it -- see EmailConsentService.
builder.Services.AddScoped<IEmailConsentService, EmailConsentService>();
// Lets EmailConsentService tell the agent when a client unsubscribes, without IPRO.Business having
// to reference IPRO.Email (the dependency runs the other way). Registered here only: IPRO.Admin has
// no reason to send this, and the service takes IEnumerable so its absence there is not an error.
builder.Services.AddScoped<IPRO.Business.Services.IUnsubscribeNotifier, IPRO.Email.UnsubscribeNotifier>();
builder.Services.AddScoped<IWebsiteService, WebsiteService>();
builder.Services.AddScoped<IClientInvoiceService, ClientInvoiceService>();
builder.Services.Configure<EmailSettings>(builder.Configuration.GetSection("Email"));
// Email provider (2026-08-30, TODO 431): Azure Communication Services sends iPro's own email.
// 683 (audit 2026-11-26, X06-13): it was "anything but Azure means SendGrid", so a mistyped value or an app
// without the setting started cleanly and sent nothing. No value now means Azure, and in Production any other
// value does not start the app (EmailProviderChoice says which, and why). Batch 32: SendGrid's sending code,
// dropped by the owner in 2026-09, is removed, so Resolve is called only for that start-up check.
// 491: one gate per process paces every Azure send to the subscription's limits (EmailSettings).
builder.Services.AddSingleton<EmailSendGate>();
// 531 (2026-09-30): Amazon SES for email an adviser sends to their clients, stream by stream
// (Email__Ses__Streams). RoutingEmailService sits in front of the current provider: a tagged client
// email on a switched-on stream goes through SES, everything else exactly as before.
builder.Services.AddSingleton<SesPacer>();
builder.Services.AddSingleton<SesTenants>();
builder.Services.AddSingleton<SesEmailService>();
EmailProviderChoice.Resolve(builder.Configuration["Email:Provider"], builder.Environment.IsProduction());
builder.Services.AddScoped<AzureEmailService>();
builder.Services.AddScoped<IEmailService>(sp => new RoutingEmailService(
    sp.GetRequiredService<AzureEmailService>(),
    sp.GetRequiredService<SesEmailService>(),
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<EmailSettings>>(),
    sp.GetRequiredService<ILogger<RoutingEmailService>>()));
// 593: on a developer's PC, Email__Provider=Folder keeps every email as a file in Email__Folder instead of
// sending it (two-step set-up needs its emailed code). Development only; never set it anywhere else (in
// Production the app would not start: X06-13, EmailProviderChoice). The files hold sign-in codes
// and reset links: with no folder named they go under the user's local app data, never into the repository.
if (builder.Environment.IsDevelopment() && string.Equals(builder.Configuration["Email:Provider"], "Folder", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddScoped<IEmailService>(_ => new FolderEmailService(builder.Configuration["Email:Folder"] is { Length: > 0 } folder
        ? folder : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ipro-local-mail")));
// 585: a staging copy of iPro (App:Environment "Staging") does not start with settings that could reach a
// real person or real money (StagingGuard), and emails only the addresses Email:OnlyTo names. Last, so the
// restriction wraps whichever email service is registered above.
StagingGuard.ThrowIfUnsafe(builder.Configuration);
builder.Services.RestrictEmailTo(StagingGuard.OnlyTo(builder.Configuration));
// 531: Amazon's delivery reports arrive through SNS; nothing in them is believed until it is signed.
builder.Services.AddSingleton<IPRO.Web.Infrastructure.ISnsTrust>(sp =>
    new IPRO.Web.Infrastructure.SnsTrust(sp.GetRequiredService<IHttpClientFactory>()));
builder.Services.AddScoped<NewsLetterDispatcher>();
builder.Services.AddScoped<ECardDispatcher>();
builder.Services.AddScoped<ELetterDispatcher>();
builder.Services.AddScoped<PollDispatcher>();
builder.Services.Configure<PayPalSettings>(builder.Configuration.GetSection("PayPal"));
builder.Services.Configure<AzureDomainAutomationOptions>(builder.Configuration.GetSection("AzureDomainAutomation"));
builder.Services.AddScoped<IBillingService, PayPalBillingService>();
// 630: one PayPal access token for the app, kept until shortly before it expires.
builder.Services.AddSingleton<PayPalAccessTokens>();
// 532: Refer a Friend's same-PayPal-payer check (ReferralJob) asks PayPal through the billing service.
builder.Services.AddScoped<IReferralPayerLookup, PayPalBillingService>();
// 678 (audit C-2): the setup fee a "keep my own website" checkout left out, paid when they switch to an iPro website.
builder.Services.AddScoped<IWebsiteSetupFee, PayPalBillingService>();
builder.Services.Configure<GoogleCalendarSettings>(builder.Configuration.GetSection("GoogleCalendar"));
builder.Services.AddScoped<IGoogleCalendarService, GoogleCalendarService>();
// 608: the Google sync tells a client when the adviser moves their appointment there.
builder.Services.AddScoped<IPRO.Scheduler.IAppointmentMoveNotifier, IPRO.Web.Infrastructure.AppointmentMoveNotifier>();
// 527: Stripe Connect -- the adviser's own processor. The keys are App Service settings; empty
// means "not set up", and the Payments page says so instead of failing.
builder.Services.Configure<StripeSettings>(builder.Configuration.GetSection("Stripe"));
builder.Services.AddScoped<IStripeConnectService, StripeConnectService>();
builder.Services.Configure<AiSettings>(builder.Configuration.GetSection("Ai"));
builder.Services.AddScoped<IAiSuggestionService, AnthropicAiSuggestionService>();
builder.Services.AddHttpClient();
// 683 (X04-01): the erase call to the builder follows no redirect (the shared service key would travel with it).
builder.Services.AddHttpClient(IPRO.Scheduler.BuilderBetaJob.BuilderClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<IBlobStorageService, AzureBlobStorageService>();
// 683 (audit 2026-11-26, U01-15): newsletter pictures are served from iPro's address only when they are on iPro's own storage account.
IPRO.Utility.NewsletterMediaProxy.UseStorageAccount(builder.Configuration["Azure:StorageAccountName"]);
// 635: a second copy of the Data Protection key ring (two-step secrets, Google tokens) in iPro's storage,
// beside the folder Azure has always kept it in, which stays the ring read first. On App Service only; see
// KeyRingCopy for what it does and why.
var keyFolder = IPRO.Web.Infrastructure.KeyRingCopy.AzureKeyFolder(Environment.GetEnvironmentVariable);
var keyCopyName = Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME");
var keyCopyStorage = builder.Configuration["Azure:StorageConnectionString"];
// 683 (audit 2026-11-26, W10-13): on App Service, a missing storage setting skipped everything below without a word.
if (IPRO.Web.Infrastructure.KeyRingVault.SkippedWarning(keyFolder != null, keyCopyName, keyCopyStorage,
        builder.Configuration[IPRO.Web.Infrastructure.KeyRingVault.Setting]) is { } keyRingSkipped)
    Console.WriteLine(keyRingSkipped);
if (keyFolder != null && !string.IsNullOrWhiteSpace(keyCopyName) && !string.IsNullOrWhiteSpace(keyCopyStorage))
{
    var dataProtection = builder.Services.AddDataProtection();
    // 681 (audit 2026-11-24 F-5): with Azure__DataProtectionKeyId set, every key is locked with that Key Vault key,
    // reached with the app's own Azure identity; without it nothing is locked (KeyRingVault says the rest).
    var keyVaultSetting = builder.Configuration[IPRO.Web.Infrastructure.KeyRingVault.Setting];
    // 683 (audit 2026-11-26, W10-13): a setting that is there but is no key address stops the start (it printed a line
    // and ran unlocked); no setting at all still means "not locked".
    var keyVaultKey = IPRO.Web.Infrastructure.KeyRingVault.KeyUriOrThrow(keyVaultSetting);
    IPRO.Web.Infrastructure.KeyRingVault.Use(dataProtection, keyVaultKey,
        new Azure.Security.KeyVault.Keys.Cryptography.KeyResolver(new Azure.Identity.ManagedIdentityCredential(Azure.Identity.ManagedIdentityId.SystemAssigned), IPRO.Web.Infrastructure.KeyVaultRetry.Options()));
    // 681: the ring lives in the portal's own folder; the shared one (Kudu's too) is looked at only by an app with no key
    // in its own folder and none in its storage copy (683, KEY-1).
    var sharedKeyFolder = IPRO.Web.Infrastructure.KeyRingCopy.SharedKeyFolder(Environment.GetEnvironmentVariable);
    builder.Services.AddOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>()
        .Configure<ILoggerFactory>((options, loggers) => options.XmlRepository = new IPRO.Web.Infrastructure.MirroredKeyRepository(
            keyFolder,
            // 683 (audit 2026-11-26, KEY-3): with a time limit, so storage that does not answer cannot hold the start for minutes.
            new IPRO.Web.Infrastructure.BlobKeyCopyStore(IPRO.Web.Infrastructure.KeyRingCopy.CopyContainer(keyCopyStorage), keyCopyName),
            // Decision 53 (2026-12-07): with Key Vault set, an empty folder is not filled from a copy holding an unlocked key.
            keyVaultKey != null,
            loggers,
            sharedKeyFolder));
}
// TODO 714 (2) (2026-12-03): soon after start, every key in the ring is opened once and any that does not open is logged.
builder.Services.AddHostedService<IPRO.Web.Infrastructure.KeyRingCheckService>();
builder.Services.AddScoped<IContactImporter, ContactImporter>();
builder.Services.AddScoped<IAzureDomainAutomationService, AzureDomainAutomationService>();
// 675: the *.247advisers.com certificate from Let's Encrypt (FreeAddressCertificateJob; Off unless FreeAddressCertificate__Mode).
builder.Services.AddScoped<FreeAddressCertificateService>();
builder.Services.AddScoped<IDomainCheckService, DomainCheckService>();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
   .AddCookie(o =>
    {
        o.LoginPath = "/Account/Login";
        o.LogoutPath = "/Account/Logout";
        o.AccessDeniedPath = "/Account/AccessDenied";
        o.ExpireTimeSpan = TimeSpan.FromHours(8);
        o.SlidingExpiration = true;
        o.Cookie.HttpOnly = true;
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        o.Cookie.SameSite = SameSiteMode.Lax;
        // M8 (2026-08-27): re-check the database on every authenticated request, the way Admin
        // has since ADMIN-7. Without this the 8-hour SLIDING cookie above outlives deactivation
        // and even deletion -- see AgentCookieRevalidator.
        o.EventsType = typeof(IPRO.Web.Infrastructure.AgentCookieRevalidator);
    })
   .AddCookie("ClientPortal", o =>
    {
        o.LoginPath = "/ClientPortalAccount/Login";
        o.LogoutPath = "/ClientPortalAccount/Logout";
        o.AccessDeniedPath = "/ClientPortalAccount/AccessDenied";
        o.Cookie.Name = "IPRO.ClientPortal";
        o.ExpireTimeSpan = TimeSpan.FromHours(8);
        o.SlidingExpiration = true;
        o.Cookie.HttpOnly = true;
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        o.Cookie.SameSite = SameSiteMode.Lax;
        // Pre-launch audit (2026-08-30): without this, "Revoke portal access" revoked nothing --
        // the sliding cookie above outlived revocation, the agent's deactivation and erasure.
        o.EventsType = typeof(IPRO.Web.Infrastructure.ClientPortalCookieRevalidator);
    });
builder.Services.AddScoped<IPRO.Web.Infrastructure.AgentCookieRevalidator>();
builder.Services.AddScoped<IPRO.Web.Infrastructure.ClientPortalCookieRevalidator>();
builder.Services.AddAuthorization();
builder.Services.AddMemoryCache();
// 683 (W07-06): a public page's view is written after the page is served, by one background writer (PageViewWriter).
builder.Services.AddSingleton<IPRO.Web.Infrastructure.PageViewWriter>();
builder.Services.AddSingleton<IPRO.Web.Infrastructure.IPageViewQueue>(sp => sp.GetRequiredService<IPRO.Web.Infrastructure.PageViewWriter>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<IPRO.Web.Infrastructure.PageViewWriter>());
builder.Services.Configure<IpRateLimitOptions>(builder.Configuration.GetSection("IpRateLimiting"));
// AspNetCoreRateLimit's IpRateLimitOptions.RealIpHeader defaults to "X-Real-IP" INSIDE THE LIBRARY
// ITSELF - removing the appsettings.json key that used to override it does NOT clear this, since
// config binding only overwrites keys present in the JSON. With it still set, RegisterResolvers()
// adds a header-based IP resolver ahead of the connection-based one, and the client-supplied
// X-Real-IP header (not X-Forwarded-For, and never touched by UseForwardedHeaders) wins every time
// with zero trust/origin validation - a complete rate-limit bypass (H-1's original bug, security
// audit 2026-07-24). Forcing it null here makes RegisterResolvers() skip the header resolver
// entirely and fall through to the connection-based one, which the ForwardedHeaders configuration
// below has already made trustworthy.
builder.Services.PostConfigure<IpRateLimitOptions>(o => o.RealIpHeader = null);
// 561: that alone never worked. The library takes the header's name from IpRateLimitOptions OR,
// when that is null, from ClientRateLimitOptions, whose default is also "X-Real-IP" -- so the
// header resolver stayed, a malformed X-Real-IP answered 500 and a made-up one side-stepped the
// limits (seen live 2026-10-11). Both names are cleared, and the configuration registered below
// adds the connection resolver alone, whatever the options say.
builder.Services.PostConfigure<ClientRateLimitOptions>(o => { o.RealIpHeader = null; o.ClientIdHeader = null; });
builder.Services.AddSingleton<IIpPolicyStore, MemoryCacheIpPolicyStore>();
builder.Services.AddSingleton<IRateLimitCounterStore, MemoryCacheRateLimitCounterStore>();
builder.Services.AddSingleton<IRateLimitConfiguration, IPRO.Web.Infrastructure.ConnectionOnlyRateLimitConfiguration>();
builder.Services.AddSingleton<IProcessingStrategy, AsyncKeyLockProcessingStrategy>();
builder.Services.AddInMemoryRateLimiting();
// 582: the limits on sign-in, registration, password reset and the public forms sit on the actions
// themselves ([EnableRateLimiting]), counted after routing however the address is written. The library
// above keeps only the general per-address rule. See EndpointRateLimits.
builder.Services.AddEndpointRateLimits();
builder.Services.AddControllersWithViews()
    .AddMvcOptions(o =>
    {
        o.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true;
        // 683 (the sweeps of 2026-12-10, X02-06): every POST, PUT, PATCH and DELETE checks its antiforgery token unless
        // the action says otherwise ([IgnoreAntiforgeryToken], each listed with its reason in Batch24AccountTests). An
        // action that named no verb answered a POST from any site with no check, as SuperAdmin's did before A01-13.
        o.Filters.Add(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute());
    });
builder.Services.Configure<Microsoft.AspNetCore.Mvc.Razor.RazorViewEngineOptions>(o =>
    o.ViewLocationExpanders.Add(new IPRO.Web.Infrastructure.PublicWebsiteViewLocationExpander()));
builder.Services.AddSession(o =>
{
    o.IdleTimeout = TimeSpan.FromMinutes(30);
    o.Cookie.HttpOnly = true;
    o.Cookie.IsEssential = true;
    // 683 (audit 2026-11-26, W10-12): never sent over plain HTTP, as the two sign-in cookies. The session holds the
    // client portal's "choose account" list, written after a correct password.
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
});
// 683 (W10-12): the antiforgery cookie too. SameAsRequest, not Always: with Always the antiforgery system refuses
// to work on any request that is not HTTPS (an error page for the local http address and for a probe that reaches
// the container directly). Every real request is HTTPS (the redirect and HSTS below), so the cookie is always made
// with the Secure mark and never travels over plain HTTP.
builder.Services.AddAntiforgery(o => o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest);

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // Azure App Service's front-end always sits directly in front of this container -- the
    // platform does not allow a public request to reach Kestrel without passing through it --
    // so trusting X-Forwarded-For/-Proto from whatever connects directly to us is equivalent to
    // trusting Azure's own edge here, not "trust anyone." Azure's internal network presents as
    // IPv4-mapped IPv6 addresses on these private ranges, including the 169.254.0.0/16 link-local
    // range the front-end actually connects from - omitting it left every request untrusted and
    // silently falling back to that internal hop address instead of the real client IP (caught
    // 2026-07-28 via a RegistrationIpAddress showing 169.254.x.x instead of a real client IP).
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    foreach (var cidr in new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16" })
    {
        var (prefix, length) = ParseCidr(cidr);
        options.KnownIPNetworks.Add(new System.Net.IPNetwork(prefix, length));
        options.KnownIPNetworks.Add(new System.Net.IPNetwork(prefix.MapToIPv6(), length + 96));
    }
});

// 683 (audit 2026-11-26, W10-18): Bootstrap and Font Awesome are served from wwwroot/lib, not from two outside file
// hosts. A file there never changes under its address (the version is in the folder's name), so it goes out with a
// year's cache life; every other static file keeps what it had. app.UseStaticFiles() below reads these options.
builder.Services.Configure<StaticFileOptions>(IPRO.Utility.LocalLibraries.LongCacheLife);
// The same files go out compressed (Brotli or gzip) when the browser asks: Bootstrap's stylesheet is 233 KB as
// it sits on disk. Only /lib is compressed (see UseCompression below), never a page, so nothing a signed-in
// person sees is compressed over HTTPS.
builder.Services.AddResponseCompression(IPRO.Utility.LocalLibraries.Compression);

var app = builder.Build();
// 683 (audit 2026-11-26, A02-07): a setup-fee waiver's last day ends on the platform's clock (BillingRule.IsSetupFeeWaivedOn).
IPRO.Entities.BillingRule.WaiverZone = IPRO.DataAccess.AgentLocalTime.Zone(app.Configuration["Admin:TimeZone"]);

app.UseForwardedHeaders();

// 509: HEAD is answered like GET without the body, for the public addresses HeadRequests lists and
// no others (it says why). An [HttpGet] action answers HEAD with 405, which uptime monitors and link
// checkers read as a broken page. Kestrel never sends a body for HEAD; the null stream spares the
// work of writing one, and the method is put back so the request is logged as what it was.
// 554: and for a customer site's own pages -- the same addresses a GET is handed to the public site for
// (IsPublicWebsiteAddress), so nothing that acts on a request is ever answered this way.
app.Use((context, next) => IPRO.Web.Infrastructure.HeadRequests.AnswerAsync(
    context, next, candidate => IsPublicWebsiteAddress(candidate, app.Configuration)));

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error/500");
    app.UseHsts();
}

// 456 (2026-09-02): a branded page for any status that ends the pipeline with no body (a 404, the
// antiforgery 400, a 403). Only for browsers on page paths -- webhooks, health probes and Hangfire
// keep their bare status (StatusPagePolicy). Must sit before routing: the re-executed request has to
// travel the rest of the pipeline to reach ErrorController.
app.UseWhen(
    ctx => IPRO.Utility.StatusPagePolicy.ShouldRender(ctx.Request.Path.Value, ctx.Request.Headers.Accept.ToString()),
    branch => branch.UseStatusCodePagesWithReExecute("/error/{0}"));

// 585: nothing a staging copy serves is for search engines.
if (StagingGuard.IsStaging(app.Configuration))
{
    app.Use(async (context, next) =>
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            return Task.CompletedTask;
        });
        await next();
    });
}
app.UseSecurityHeaders();

// 477 / 484: the old public names and the brand domains, before routing, rate limiting and static
// files look at the request. A brand domain's own page is served under its name (the request is
// re-addressed to the platform host and its landing path); everything else on an alias name is a
// permanent redirect to the platform. Configured by App:AliasHosts; nothing is an alias until it is
// set. See PlatformAliasHosts.
// 632 D-2 (2026-11-24): placed after the security headers, so the redirects carry HSTS and the rest
// too (they ran first and went out bare: https://www.iproadvisers.com/Account/Login had none).
app.Use(async (context, next) =>
{
    if (IPRO.Web.Infrastructure.PlatformAliasHosts.TryHandle(app.Configuration, context))
    {
        SecurityHeadersMiddlewareExtensions.PinThisNameOnly(context);
        return;
    }
    await next();
});

// 553: a custom domain's short address (example.com) that points straight at this app goes to its
// www name, permanently, with the page path and the query kept -- the one thing a registrar's
// forwarding does not do. Nothing happens for any other host. See ShortAddressRedirect.
// 632 D-2: after the security headers too, for the same reason.
app.Use(async (context, next) =>
{
    if (await IPRO.Web.Infrastructure.ShortAddressRedirect.TryHandleAsync(context, app.Configuration))
    {
        SecurityHeadersMiddlewareExtensions.PinThisNameOnly(context);   // an adviser's own domain: its other names are not iPro's
        return;
    }
    await next();
});

app.UseIpRateLimiting();
app.UseHttpsRedirection();
IPRO.Utility.LocalLibraries.UseCompression(app);   // /lib only; must come before static files
app.UseStaticFiles();
// 649: scanners' addresses (.git/config, wp-login.php, proc/self/environ) end here, before the URL-space
// rule hands them to a customer site and its database. See ScannerProbes for the shapes and why.
app.Use(async (context, next) =>
{
    // 683 (audit 2026-11-26, W10-07): an email's own tracking link is not a probe, whatever its random token starts with.
    if (IPRO.Web.Infrastructure.ShellPaths.IsTrackingLink(context.Request.Path))
    {
        await next();
        return;
    }
    if (IPRO.Web.Infrastructure.ScannerProbes.IsProbe(context.Request.Path))
    {
        await IPRO.Web.Infrastructure.ScannerProbes.AnswerAsync(context);
        return;
    }
    await next();
});
app.Use(async (context, next) =>
{
    // THE URL-SPACE RULE. See DOCS/INVARIANTS.md -- this middleware is its only enforcement point.
    //
    //   On an agent's public host, a bare path is ALWAYS the public website.
    //   The agent portal lives ONLY under /portal.
    //   No exceptions -- not for signed-in agents, not for colliding slugs.
    //
    // The portal and every agent's public website are one application sharing one URL space, so
    // "which of the two owns /testimonials?" had to be answered somewhere. Answering it by reserving
    // controller names produced bugs in both directions: visitors on an agent's own firm website were
    // served the portal LOGIN FORM for /testimonials, and later a signed-in agent clicking their own
    // site's Testimonials link was thrown into the portal instead.
    //
    // /portal (7052444, 2026-08-07 09:25) made the question unnecessary. But the cookie- and
    // reserved-prefix machinery written 18 minutes earlier was left in place beside it and kept
    // winning, which is why the original bug survived three separate "fixes". Removed 2026-08-08:
    // one rule, one place, no second mechanism to fall out of sync with it.
    if (ShouldRouteToPublicWebsite(context, app.Configuration))
    {
        context.Items["IproPublicPath"] = context.Request.Path.Value is { Length: > 0 } rawPath ? rawPath : "/";
        var requestedPath = context.Request.Path.Value?.Trim('/') ?? string.Empty;
        var existingQuery = context.Request.QueryString;
        // 683 (audit 2026-11-26, W10-22): three branches for addresses that begin /PublicWebsite stood here and could
        // never run: "publicwebsite" is a never-shadowed prefix, so such an address is not handed to this rule at all
        // (it goes to routing as it is). Two cases are left: the front page, and a page by its address.
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            context.Request.Path = "/PublicWebsite";
        }
        else
        {
            context.Request.Path = "/PublicWebsite/Page";
            context.Request.QueryString = existingQuery.Add("slug", requestedPath);
        }
    }

    await next();
});
app.UseRouting();
app.UseRateLimiter();
// 683 (W10-05, the owner 2026-12-01): 300 pages a minute per visitor or signed-in account, whatever the address (OverallPageLimit).
app.UseOverallPageLimit();
app.UseSession();
app.UseAuthentication();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "";

    // The /portal alias must be exempt exactly like the unprefixed routes (review L-3). This is
    // not cosmetic: since the portal route registered ahead of default, generated form actions
    // prefer /portal/..., so a billing-locked agent's Subscribe POST goes to
    // /portal/Billing/Subscribe -- and without this normalization the gate 302'd that POST
    // straight back to /Billing, silently blocking the one action the lock exists to funnel
    // them into: paying. Caught live in the local environment during the step-5 sandbox test.
    if (path.StartsWith("/portal/", StringComparison.OrdinalIgnoreCase))
    {
        path = path["/portal".Length..];
    }

    // 683 (audit 2026-11-26, W10-08): the error and status pages run this pipeline again at /error/{code}; the rules
    // below redirected that too, so a gated adviser never saw the error page (ShellPaths says the rest).
    if (IPRO.Web.Infrastructure.ShellPaths.IsErrorPage(path))
    {
        await next();
        return;
    }

    var canChangePassword = path.StartsWith("/Account/ChangePassword", StringComparison.OrdinalIgnoreCase);
    var canLogout = path.StartsWith("/Account/Logout", StringComparison.OrdinalIgnoreCase);
    var isAuthenticated = context.User.Identity?.IsAuthenticated == true;
    var mustChangePassword = isAuthenticated
        && string.Equals(context.User.FindFirst("MustChangePassword")?.Value, "true", StringComparison.OrdinalIgnoreCase);

    if (mustChangePassword && !canChangePassword && !canLogout)
    {
        context.Response.Redirect("/Account/ChangePassword");
        return;
    }

    // 593: SuperAdmin requires two-step sign-in for this account and this person has none yet
    // (AgentCookieRevalidator marks the request): the two-step pages, Change Password and Sign out only,
    // until it is on. The two-step pages are the person's own account, open to a billing-gated one too.
    var canUseTwoStep = path.StartsWith("/TwoStep", StringComparison.OrdinalIgnoreCase);
    var twoStepSetupRequired = isAuthenticated && context.Items.ContainsKey(IPRO.Web.Infrastructure.TwoStepGate.SetupRequiredItem);
    if (twoStepSetupRequired && !canChangePassword && !canLogout && !canUseTwoStep)
    {
        context.Response.Redirect(IPRO.Web.Infrastructure.TwoStepGate.SetupPath);
        return;
    }

    // No active subscription and outside the trial + grace window (or never on a trial at all):
    // every tab except Billing (and Account, so they can still log out) is blocked until they
    // subscribe. Checked here rather than baked into the auth cookie because access needs to stop
    // working the moment the grace period lapses, not just at the next login.
    var canUseBilling = string.Equals(path, "/Billing", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/Billing/", StringComparison.OrdinalIgnoreCase);
    var canLoginOrLogout = path.StartsWith("/Account/Login", StringComparison.OrdinalIgnoreCase) || canLogout;

    // A gated agent keeps access to their OWN account: their profile, their password, and their
    // portal colour. Locking someone out of their own password change is hostile -- it is the one
    // thing you must always be able to do, especially if the reason they cannot pay is that they
    // cannot get in properly -- and editing their own contact details or accent colour grants no
    // product functionality. Requested 2026-08-08 after a real signup showed these bouncing silently
    // back to /Billing. SetPortalAccentColor is safe to expose here: it accepts only a colour from a
    // fixed allow-list and only redirects to a local URL.
    // UploadPhoto/RemovePhoto belong to the same own-account rule as Profile itself: the Photo card
    // renders on the (exempt) Profile page, but its forms post to these separate paths, so a gated
    // agent's photo change 302'd silently to /Billing (found by the #375 sweep, 2026-08-12).
    var canUseOwnAccount = path.StartsWith("/Account/Profile", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/Account/SetPortalAccentColor", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/Account/UploadPhoto", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/Account/RemovePhoto", StringComparison.OrdinalIgnoreCase)
        || canChangePassword
        || canUseTwoStep
        || IPRO.Web.Infrastructure.BillingGatePaths.IsOwnEmailChange(path)   // Review fix (batch 23): the link Profile sends must work for a lapsed adviser
        || IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataWithdrawal(path);   // 683 (audit 2026-11-26, W09-10)
    // 626: the Terms give 30 days after cancelling to "reactivate or export" and say data is never held as
    // leverage in a billing dispute. Export sat behind the same gate as everything else, so it needed the
    // reactivation. The three exports read the adviser's own records and change nothing.
    // 683 (W04-05): the list is BillingGatePaths, where a test can ask it.
    var canExportOwnData = IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataExport(path);
    var isAgentSession = context.User.Identity?.AuthenticationType == CookieAuthenticationDefaults.AuthenticationScheme;

    // Team members (#379) act as their agent everywhere EXCEPT the owner-only controls: Billing
    // (money) and Team (staffing -- otherwise an assistant could mint more logins). Everything
    // else, including their own ChangePassword, stays open. Owner decision 2026-08-12:
    // "everything except Billing".
    // 678 (audit 2026-11-24 A-1, the owner 2026-11-25): Payments, Google Calendar, Keep own website and the
    // domains joined them; the list is OwnerOnlyAreas.
    var isTeamMemberSession = context.User.FindFirst("TeamMemberId") != null;
    if (isAuthenticated && isAgentSession && isTeamMemberSession && IPRO.Web.Infrastructure.OwnerOnlyAreas.IsOwnerOnly(path))
    {
        context.Response.Redirect("/portal/Dashboard");
        return;
    }

    if (isAuthenticated && isAgentSession && !mustChangePassword && !canUseBilling && !canLoginOrLogout && !canUseOwnAccount && !canExportOwnData)
    {
        var idClaim = context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (int.TryParse(idClaim, out var gateAgentId))
        {
            var entitlements = context.RequestServices.GetRequiredService<IPackageEntitlementService>();
            if (await entitlements.IsAccessGatedAsync(gateAgentId))
            {
                // 683 (W10-02): a team member cannot open Billing (the owner-only rule above sends them to the
                // Dashboard), and the Dashboard is gated: the two rules sent a lapsed account's staff round and
                // round until the browser gave up. They land on a page they may open, with the reason.
                if (isTeamMemberSession)
                {
                    var notices = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataDictionaryFactory>().GetTempData(context);
                    notices["Error"] = IPRO.Web.Infrastructure.BillingGatePaths.TeamMemberNotice;
                    notices.Save();
                }
                context.Response.Redirect(IPRO.Web.Infrastructure.BillingGatePaths.GatedLanding(isTeamMemberSession));
                return;
            }
            context.Items[IPRO.Web.Infrastructure.BillingGatePaths.GateAnswerItem] = false;   // 683 (W10-04)
        }
    }

    await next();
});

app.MapControllerRoute(
    "legacy-register",
    "pub/register.aspx",
    new { controller = "Account", action = "Register" });

// PORTAL ROUTES LIVE UNDER /portal (added 2026-08-07)
//
// The portal and every agent's public website share one application and one URL space, so a portal
// controller name and an agent's page slug are the same string. That collision has now produced two
// production bugs in two days, in opposite directions: an agent's /testimonials page showed visitors
// a login form (fixed 9fa27c8), and then the fix for that served a signed-in agent their own public
// page instead of the portal screen (fixed cb12b1d).
//
// Both are symptoms of the namespace, not of either fix. Under /portal the rule needs no heuristics:
// anything beginning /portal is the portal, everything else belongs to the agent's site. No database
// lookup, no cookie sniffing, no reserved-prefix list.
//
// ADDITIVE ON PURPOSE. The unprefixed routes below still work, because password-reset links, invoice
// links and client-portal invitations already sitting in people's inboxes point at them. Portal
// navigation moves to the prefixed form now; retiring the unprefixed routes and deleting the whole
// override mechanism is a separate, later change once nothing in the wild depends on them.
app.MapHealthChecks("/health");

// Which BUILD is serving -- not whether the app is up, which is what /health answers.
//
// The two are not the same, and assuming they were cost real time: with WEBSITE_RUN_FROM_PACKAGE=1
// the worker serves an already-mounted package, so a deploy can finish, report success, and leave
// production on the previous build until something restarts the site. /health said Healthy
// throughout. The deploy workflow now polls this and fails if the commit it just pushed is not the
// commit answering here.
//
// The value comes from AssemblyInformationalVersion, which the workflow stamps via
// -p:SourceRevisionId=<git sha> at publish time; locally it is just the base version.
// Under /health, which is already a never-shadowed prefix, so no routing change is needed.
app.MapGet("/health/version", () =>
{
    var informational = (System.Reflection.Assembly.GetEntryAssembly()
        ?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)
        ?.InformationalVersion ?? "unknown";

    // "1.0.0+abc123..." -> "abc123..."
    var plus = informational.IndexOf('+');
    return Results.Text(plus >= 0 ? informational[(plus + 1)..] : informational);
});

// 535: whether this server can resize gallery photos. The image library (SkiaSharp) is native code, so a
// server that cannot load it only shows up as galleries keeping originals; this says so outright, and
// the deploy check reads it. Resizes a 64 x 48 test image in memory; nothing is stored.
app.MapGet("/health/imaging", () =>
{
    var problem = IPRO.Web.Infrastructure.GalleryImages.SelfCheck();
    return problem == null ? Results.Text("ok") : Results.Text("failed: " + problem, statusCode: 503);
});

app.MapControllerRoute("portal", "portal/{controller=Dashboard}/{action=Index}/{id?}");

app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
app.MapHangfireDashboard("/hangfire", new DashboardOptions
{
    IsReadOnlyFunc = _ => false,
    Authorization = new[] { new WebDashboardAuthorizationFilter(app.Environment.IsDevelopment()) }
});

if (recurringJobsDisabled)
{
    app.Logger.LogWarning("Jobs__RecurringDisabled=true: this instance runs NO Hangfire server and registers NO recurring jobs. It is a bystander to the schedule.");
}
else
{
app.Logger.LogInformation("This instance owns the recurring schedule: Hangfire server active, {Count} recurring jobs registered.", 31);
RecurringJob.AddOrUpdate<NewsLetterDispatchJob>("dispatch-newsletters", job => job.RunAsync(), Cron.Minutely);
RecurringJob.AddOrUpdate<PollDispatchJob>("dispatch-polls", job => job.RunAsync(), Cron.Minutely);
RecurringJob.AddOrUpdate<DidYouKnowEmailDispatchJob>("dispatch-did-you-know-emails", job => job.RunAsync(), Cron.Minutely);
RecurringJob.AddOrUpdate<DripCampaignJob>("drip-campaigns", job => job.RunAsync(), Cron.Hourly);
// 462(b) (2026-09-09): CalendarReminderJob is gone -- it read CalendarEvents, which no page ever
// wrote. Drop the definition Hangfire still holds so the Job Scheduler dashboard stops showing an
// hourly job whose type no longer exists.
RecurringJob.RemoveIfExists("calendar-reminders");
RecurringJob.AddOrUpdate<SubscriptionBillingJob>("subscription-billing", job => job.RunAsync(), Cron.Hourly);
RecurringJob.AddOrUpdate<DomainAutomationJob>("domain-automation", job => job.RunAsync(), "*/5 * * * *");
// 641: hourly, so a schedule is made soon after the ADVISER's midnight (the job judges each adviser's own date).
RecurringJob.AddOrUpdate<RecurringClientInvoiceJob>("recurring-client-invoices", job => job.RunAsync(), Cron.Hourly);
RecurringJob.AddOrUpdate<GoogleCalendarSyncJob>("google-calendar-sync", job => job.RunAsync(), "*/15 * * * *");
RecurringJob.AddOrUpdate<ClientLifeEventReminderJob>("client-life-event-reminders", job => job.RunAsync(), Cron.Daily);
// 523 (slice 3): 13:00 UTC is 9:00 a.m. Eastern. The adviser's schedule has "due today" and "N days
// before" stages, and those are morning words, not midnight-UTC (8 p.m. Eastern) ones.
RecurringJob.AddOrUpdate<OverdueInvoiceReminderJob>("overdue-invoice-reminders", job => job.RunAsync(), "0 13 * * *");
// 498 (2026-09-18): the morning follow-ups email. Hourly because "morning" is a different UTC hour
// in each time zone and because the next pass is the retry when the send gate defers; at five past,
// clear of the jobs that start on the hour.
RecurringJob.AddOrUpdate<FollowUpReminderJob>("follow-up-reminders", job => job.RunAsync(), "5 * * * *");
// 532 (2026-10-05): Refer a Friend's ledger -- joined, the same-payer block, the referrer's emails, earned, and each
// earned reward's refund worked out for SuperAdmin -> Refunds. Hourly at twenty past, clear of the jobs on the hour.
RecurringJob.AddOrUpdate<ReferralJob>("refer-a-friend", job => job.RunAsync(), "20 * * * *");
// 472 (2026-09-10): recycle-bin snapshots past their 30 days are removed, then their files.
RecurringJob.AddOrUpdate<ClientRecycleBinPurgeJob>("client-recycle-bin-purge", job => job.RunAsync(), Cron.Daily);
RecurringJob.AddOrUpdate<AiDailyDigestJob>("ai-daily-digest", job => job.RunAsync(), Cron.Daily);
RecurringJob.AddOrUpdate<TrialReminderJob>("trial-reminders", job => job.RunAsync(), Cron.Daily);
RecurringJob.AddOrUpdate<ECardDispatchJob>("dispatch-ecards", job => job.RunAsync(), Cron.Minutely);
RecurringJob.AddOrUpdate<ELetterDispatchJob>("dispatch-eletters", job => job.RunAsync(), Cron.Minutely);
// 07:00 UTC so a due certificate is a red row on the Job Scheduler dashboard at the start of the
// day rather than overnight. Deliberately fails when renewal is due -- see CertificateExpiryJob.
RecurringJob.AddOrUpdate<CertificateExpiryJob>("certificate-expiry", job => job.RunAsync(), "0 7 * * *");
// 675 (2026-11-23): 06:30 UTC, half an hour before that check, renews the free-address wildcard certificate from
// Let's Encrypt when it is within 30 days of expiry. Does nothing unless FreeAddressCertificate__Mode is Test or On.
RecurringJob.AddOrUpdate<FreeAddressCertificateJob>("free-address-certificate", job => job.RunAsync(), "30 6 * * *");
// 683 (W07-06, the owner 2026-12-01): page views older than 13 months are removed, a little at a time.
RecurringJob.AddOrUpdate<PageViewRetentionJob>("page-view-retention", job => job.RunAsync(), "45 7 * * *");
// Decision 48 (2026-12-06, W07-15): blocked spam attempts (their IP addresses) older than 90 days are removed, a little
// at a time. 08:15 UTC is 3:15 a.m. Eastern, after the database dump of 06:15.
RecurringJob.AddOrUpdate<WebsiteSpamAttemptPurgeJob>("website-spam-attempt-purge", job => job.RunAsync(), "15 8 * * *");
// Decision 50 (2026-12-07, W09-06): the stored copy of a builder package dropped or withdrawn over 90 days ago, and of
// a closed look, is emptied, a little at a time; the row that says who and when stays. 08:30 UTC is 3:30 a.m. Eastern.
RecurringJob.AddOrUpdate<BuilderImportCopyPurgeJob>("builder-import-copy-purge", job => job.RunAsync(), "30 8 * * *");
// 474 (2026-09-11): a gzipped SQL dump of the whole database to the private db-backups container,
// 30-day retention. 06:15 UTC is 02:15 Eastern, the quietest hour.
RecurringJob.AddOrUpdate<DatabaseDumpJob>("database-dump", job => job.RunAsync(), "15 6 * * *");
// 599 (2026-10-24): a suspended account's yearly data review -- one email to iPro's mailbox when due.
RecurringJob.AddOrUpdate<SuspendedAccountReviewJob>("suspended-account-review", job => job.RunAsync(), "30 13 * * *");
// 585: the new builder (Beta): erasures owed to it, looks whose hour is over, spent passes.
RecurringJob.AddOrUpdate<BuilderBetaJob>("builder-beta", job => job.RunAsync(), "*/10 * * * *");
// 632 H-2 (2026-11-24): lead notifications held by the hourly limits go out once there is room, for a day.
RecurringJob.AddOrUpdate<HeldLeadNotificationJob>("held-lead-notifications", job => job.RunAsync(), "*/5 * * * *");
// 632 B-1 (2026-11-24): a scheduled send that has sent nothing for an hour -- one email to iPro's mailbox,
// then one a day while it stays stuck, and a red row here.
RecurringJob.AddOrUpdate<StuckSendWatchJob>("stuck-send-watch", job => job.RunAsync(), "25 * * * *");
// 683 (audit 2026-11-26, W06-04): once an hour, ONE email per adviser listing the clients whose email has stopped
// since the last one (unsubscribed, bounced, reported spam). At 35 past, away from the jobs on the hour.
RecurringJob.AddOrUpdate<UnsubscribeNoticeJob>("unsubscribe-notices", job => job.RunAsync(), "35 * * * *");
// 683 (audit 2026-11-26, D01-02): a deleted adviser's Stripe connection is ended at Stripe too; asked again every
// half hour until Stripe confirms (StripeDeauthorizationJob).
RecurringJob.AddOrUpdate<StripeDeauthorizationJob>("stripe-deauthorizations", job => job.RunAsync(), "10,40 * * * *");
// TODO 689 (2026-12-01): sign-ups that never paid are removed after 30 days, at most 20 a day. 08:45 UTC is
// 3:45 a.m. Eastern, after the database dump of 06:15, so the day's backup holds what is removed.
RecurringJob.AddOrUpdate<UnpaidSignupRemovalJob>("unpaid-signup-removal", job => job.RunAsync(), "45 8 * * *");
// 683 (audit 2026-11-26, O02-07; the owner's decision 25): once a night, ONE email to iPro's mailbox naming the accounts
// newly more than 30 days past the date they were paid up to (SuperAdmin -> Agents, "Cancelled more than 30 days ago").
// Nothing is deleted. 09:50 UTC is 4:50 a.m. Eastern, an hour no other daily job uses.
RecurringJob.AddOrUpdate<CancelledAccountsDueJob>("cancelled-accounts-due", job => job.RunAsync(), "50 9 * * *");
}

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<IPRODbContext>();
    await using var startupLease = await StartupGuard.EnterAsync(db, app.Logger);

    // Migrations FIRST, then the repair functions. This ordering was inverted until 2026-08-15, and
    // on an empty database that made the whole startup unrunnable: the repairs ALTER tables that only
    // migrations create, so the very first one raised 1146 and killed the process before a single
    // table existed. Nobody noticed because no database has been created from scratch since.
    //
    // On an established database this move changes nothing at all -- every migration EF can see is
    // already recorded in __EFMigrationsHistory, so MigrateAsync is a no-op wherever it sits. On a
    // fresh one it is the difference between booting and crash-looping.
    //
    // NOTE: MigrateAsync only applies the 15 migrations that carry [DbContext]; the 28 added since
    // 2026-07-11 are invisible to EF and never run (TODO item 425). The repair functions below are
    // what actually build most of this schema -- do not "simplify" them away.
    await db.Database.MigrateAsync();
    // Silence here is not success (TODO 425): the 28 migrations written between 2026-07-11 and
    // 2026-08-14 lacked [DbContext], EF never discovered them, and MigrateAsync reported success
    // while applying nothing -- for a month. The attribute is fixed now, and this check makes that
    // failure mode impossible to reintroduce quietly: any discoverable-but-unapplied migration
    // screams on every boot. Not fatal -- the schema repairs still hold the schema together -- but
    // it must never be silent again.
    var pendingMigrations = (await db.Database.GetPendingMigrationsAsync()).ToList();
    if (pendingMigrations.Count > 0)
    {
        Console.Error.WriteLine(
            $"[Migrations] {pendingMigrations.Count} migration(s) are discoverable but NOT applied -- " +
            "MigrateAsync did not run them. This is the silent-no-op failure of TODO 425: " +
            string.Join(", ", pendingMigrations));
    }
    // Immediately after MigrateAsync, never before: the migrations create the ON DELETE CASCADE
    // constraints on the financial ledger, so the guard must run once they exist to strip them.
    // Running it earlier (as it did until 2026-08-14) is a no-op on a fresh/restored database and
    // leaves the first boot serving with the cascade live.
    await StartupGuard.ArmRepairTimeoutsAsync(db, app.Logger);
    await StartupGuard.RunStepAsync("FinancialLedgerSchemaGuard.EnsureAsync", () => IPRO.DataAccess.FinancialLedgerSchemaGuard.EnsureAsync(db), db, app.Logger);

    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureWebsiteTemplateSchemaAsync", () => StartupSchemaRepair.EnsureWebsiteTemplateSchemaAsync(db), db, app.Logger);
    // 583: the sign-in lock columns and SignInNameLocks, right after TeamMembers is created and before any
    // later step can load an account row (EF reads every mapped column).
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureSignInLockoutSchemaAsync", () => StartupSchemaRepair.EnsureSignInLockoutSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureAccountSuspensionSchemaAsync", () => StartupSchemaRepair.EnsureAccountSuspensionSchemaAsync(db), db, app.Logger);
    // 593: two-step sign-in's tables. Every portal sign-in and signed-in request reads them, so if the step
    // failed AND they are not there, the app does not start (the deploy check then fails where it is seen);
    // a step that failed on tables already there (a lock wait) costs nothing, as for any other step.
    if (!await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureTwoStepSignInSchemaAsync", () => StartupSchemaRepair.EnsureTwoStepSignInSchemaAsync(db), db, app.Logger)
        && !await StartupSchemaRepair.TwoStepSignInTablesExistAsync(db))
        throw new InvalidOperationException("The two-step sign-in tables are missing and could not be made; the portal cannot sign anyone in without them.");
    await StartupGuard.RunStepAsync("WebsiteContentSchema.EnsureAsync", () => WebsiteContentSchema.EnsureAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureWebsiteLeadSchemaAsync", () => StartupSchemaRepair.EnsureWebsiteLeadSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureWebsiteContentBlockSchemaAsync", () => StartupSchemaRepair.EnsureWebsiteContentBlockSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureDripCampaignEnrollmentSchemaAsync", () => StartupSchemaRepair.EnsureDripCampaignEnrollmentSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureArticleSchemaAsync", () => StartupSchemaRepair.EnsureArticleSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsurePrepaidValueSchemaAsync", () => StartupSchemaRepair.EnsurePrepaidValueSchemaAsync(db), db, app.Logger);
    // 600: the refund credit-note columns on SubscriptionChanges, right after the refund columns themselves.
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureRefundCreditNoteSchemaAsync", () => StartupSchemaRepair.EnsureRefundCreditNoteSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureNewsLetterTemplateSchemaAsync", () => StartupSchemaRepair.EnsureNewsLetterTemplateSchemaAsync(db), db, app.Logger);

    // Starter content is optional: an agent can work without a card design or a letter template,
    // so a failure here must never stop the app from booting. This is the same isolation the
    // background jobs already use, applied to startup -- learned the hard way, when a seeding
    // failure took both sites down with an unhandled exception during startup.
    //
    // Structural seeders above (entitlements, tax rates, website templates) are deliberately NOT
    // wrapped: an agent genuinely cannot function without those, so failing loudly is correct.
    var seedLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>()
        .CreateLogger("StarterContentSeeding");
    // Must run BEFORE the starter-content seeders below: ECardDesignSeeder and
    // ELetterTemplateSeeder read the tables this creates. On an existing database the order never
    // mattered, which is how it went unnoticed; on a fresh database (the local environment,
    // 2026-08-07) the first boot failed both seeders and only healed on the second.
    try
    {
        await StartupSchemaRepair.EnsureECardDesignSchemaAsync(db);
        // EmailDeliverySchema also runs later, after the E-Card/E-Letter/Poll CREATE TABLEs, because
        // it adds columns to the recipient tables those create. But it ALSO adds
        // ECardDesigns.SendAfterUnsubscribe, which ECardDesignSeeder writes -- so on a fresh database
        // the seeder was inserting a column that did not exist yet and failing with 1054. It is a
        // plain idempotent (table, column, definition) list, so calling it twice costs two cheap
        // INFORMATION_SCHEMA passes and removes the ordering trap entirely. The later call handles
        // the recipient tables; this one handles the design table before anything seeds into it.
        await EmailDeliverySchema.EnsureAsync(db);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("[ECardDesignSchema] FAILED: " + ex);
        db.ChangeTracker.Clear();
    }

    try
    {
        await NewsLetterTemplateSeeder.SeedAsync(db, seedLogger);
        await ECardDesignSeeder.SeedAsync(db, seedLogger);
        await ELetterTemplateSeeder.SeedAsync(db, seedLogger);
        // 546: the 2026 collection, added to the library once; never touches an existing design.
        await ECardCollectionSeeder.SeedAsync(db, seedLogger);
    }
    catch (Exception ex)
    {
        seedLogger.LogError(ex, "Starter content seeding failed. The app is starting anyway; " +
                                "newsletter templates, e-card designs or e-letter templates may be missing.");
        // Also to stderr: the container log is readable even when telemetry never flushes.
        Console.Error.WriteLine("[StarterContentSeeding] FAILED: " + ex);
        // A swallowed seeding failure leaves the failed entities TRACKED on this shared DbContext.
        // The next SaveChangesAsync anywhere in this startup scope re-attempts them and dies on
        // someone else's behalf -- that is how a missing ECardDesigns column crashed the ADMIN USER
        // seeder on a fresh database (2026-08-15). Dropping the tracked state keeps the failure
        // local to the seeder that caused it.
        db.ChangeTracker.Clear();
    }

    try
    {
        await StartupSchemaRepair.EnsureWebsiteStarterArticleSchemaAsync(db);
        await WebsiteStarterArticleSeeder.SeedAsync(db, seedLogger);
    }
    catch (Exception ex)
    {
        seedLogger.LogError(ex, "Website starter article seeding failed. The app is starting anyway; " +
                                "the Resources starter article library may be missing.");
        Console.Error.WriteLine("[WebsiteStarterArticleSeeding] FAILED: " + ex);
        // A swallowed seeding failure leaves the failed entities TRACKED on this shared DbContext.
        // The next SaveChangesAsync anywhere in this startup scope re-attempts them and dies on
        // someone else's behalf -- that is how a missing ECardDesigns column crashed the ADMIN USER
        // seeder on a fresh database (2026-08-15). Dropping the tracked state keeps the failure
        // local to the seeder that caused it.
        db.ChangeTracker.Clear();
    }

    try
    {
        await StartupSchemaRepair.EnsureWebsiteStarterFormSchemaAsync(db);
        await WebsiteStarterFormSeeder.SeedAsync(db, seedLogger);
    }
    catch (Exception ex)
    {
        seedLogger.LogError(ex, "Website starter form seeding failed. The app is starting anyway; " +
                                "the Starter Forms template library may be missing.");
        Console.Error.WriteLine("[WebsiteStarterFormSeeding] FAILED: " + ex);
        // A swallowed seeding failure leaves the failed entities TRACKED on this shared DbContext.
        // The next SaveChangesAsync anywhere in this startup scope re-attempts them and dies on
        // someone else's behalf -- that is how a missing ECardDesigns column crashed the ADMIN USER
        // seeder on a fresh database (2026-08-15). Dropping the tracked state keeps the failure
        // local to the seeder that caused it.
        db.ChangeTracker.Clear();
    }

    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureDripCampaignStepSendSchemaAsync", () => StartupSchemaRepair.EnsureDripCampaignStepSendSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureDidYouKnowEmailQueueSchemaAsync", () => StartupSchemaRepair.EnsureDidYouKnowEmailQueueSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureBillingCancellationClaimSchemaAsync", () => StartupSchemaRepair.EnsureBillingCancellationClaimSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureNewsLetterClickTrackingSchemaAsync", () => StartupSchemaRepair.EnsureNewsLetterClickTrackingSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureSupportTicketSchemaAsync", () => StartupSchemaRepair.EnsureSupportTicketSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsurePromotionCodeSchemaAsync", () => StartupSchemaRepair.EnsurePromotionCodeSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureClientInvoiceSchemaAsync", () => StartupSchemaRepair.EnsureClientInvoiceSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureClientPortalSchemaAsync", () => StartupSchemaRepair.EnsureClientPortalSchemaAsync(db), db, app.Logger);
    // 683 (D03-04): reset and invitation tokens stored before this release become their SHA-256 (the portal only; never SuperAdmin).
    await StartupGuard.RunStepAsync("StartupSchemaRepair.HashStoredAccountLinkTokensAsync", () => StartupSchemaRepair.HashStoredAccountLinkTokensAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureClientLifeEventSchemaAsync", () => StartupSchemaRepair.EnsureClientLifeEventSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureAgentDocumentSchemaAsync", () => StartupSchemaRepair.EnsureAgentDocumentSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureSocialPostSchemaAsync", () => StartupSchemaRepair.EnsureSocialPostSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureTestimonialSubmissionSchemaAsync", () => StartupSchemaRepair.EnsureTestimonialSubmissionSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsurePollSchemaAsync", () => StartupSchemaRepair.EnsurePollSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsurePollWebsiteVoteSchemaAsync", () => StartupSchemaRepair.EnsurePollWebsiteVoteSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureNumberSequenceSchemaAsync", () => StartupSchemaRepair.EnsureNumberSequenceSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureClientRecycleBinSchemaAsync", () => StartupSchemaRepair.EnsureClientRecycleBinSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureRevocationAndOptOutSchemaAsync", () => StartupSchemaRepair.EnsureRevocationAndOptOutSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureWebsiteFormSchemaAsync", () => StartupSchemaRepair.EnsureWebsiteFormSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureWebsiteBuilderImportSchemaAsync", () => StartupSchemaRepair.EnsureWebsiteBuilderImportSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureAgentDailyInsightSchemaAsync", () => StartupSchemaRepair.EnsureAgentDailyInsightSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureAiUsageSchemaAsync", () => StartupSchemaRepair.EnsureAiUsageSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureTrialFeatureSchemaAsync", () => StartupSchemaRepair.EnsureTrialFeatureSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureECardSchemaAsync", () => StartupSchemaRepair.EnsureECardSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureELetterSchemaAsync", () => StartupSchemaRepair.EnsureELetterSchemaAsync(db), db, app.Logger);
    // 498: the morning follow-ups email's own small table (AgentFollowUpReminder).
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureFollowUpReminderSchemaAsync", () => StartupSchemaRepair.EnsureFollowUpReminderSchemaAsync(db), db, app.Logger);
    // 661: Google review requests -- the link and switch, and each request sent (their own tables).
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureGoogleReviewSchemaAsync", () => StartupSchemaRepair.EnsureGoogleReviewSchemaAsync(db), db, app.Logger);
    // 646: keep my own website (its own table).
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureOwnWebsiteSchemaAsync", () => StartupSchemaRepair.EnsureOwnWebsiteSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureEmailSignupConfirmationSchemaAsync", () => StartupSchemaRepair.EnsureEmailSignupConfirmationSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureAiAdviserDailyUsageSchemaAsync", () => StartupSchemaRepair.EnsureAiAdviserDailyUsageSchemaAsync(db), db, app.Logger);
    // 683 (W01-02, W03-01): emails of one kind per adviser's account (its own table).
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureAdviserSendAllowanceSchemaAsync", () => StartupSchemaRepair.EnsureAdviserSendAllowanceSchemaAsync(db), db, app.Logger);
    // 683 (W12-04): the websites that have a Resources section today are marked as having had it built.
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureResourcesProvisionedOnceAsync", () => StartupSchemaRepair.EnsureResourcesProvisionedOnceAsync(db), db, app.Logger);
    // 683 (W01-03): the welcome email a sign-up is owed until its subscription starts (its own table).
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsurePendingSignupWelcomeSchemaAsync", () => StartupSchemaRepair.EnsurePendingSignupWelcomeSchemaAsync(db), db, app.Logger);
    // 508: the one billing period a promotion code works with (PromotionCodePeriodLimit); after the
    // promotion code tables it points at.
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsurePromotionCodePeriodLimitSchemaAsync", () => StartupSchemaRepair.EnsurePromotionCodePeriodLimitSchemaAsync(db), db, app.Logger);
    // 512: visits to the platform's own public pages and sign-up origins (PlatformPageView, PlatformSignupOrigin).
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsurePlatformVisitorSchemaAsync", () => StartupSchemaRepair.EnsurePlatformVisitorSchemaAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureBillingCompanyProfileSchemaAsync", () => StartupSchemaRepair.EnsureBillingCompanyProfileSchemaAsync(db), db, app.Logger);
    // 523 (slice 3): the adviser's invoice-reminder schedule and the stages sent (ClientInvoiceReminderSettings,
    // ClientInvoiceReminderSends); after the client invoice tables they point at.
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureClientInvoiceReminderSchemaAsync", () => StartupSchemaRepair.EnsureClientInvoiceReminderSchemaAsync(db), db, app.Logger);
    // 527: the adviser's payment processors and the payments they report (AgentPaymentConnections,
    // ClientInvoicePayments); after the client invoice tables they point at.
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsurePaymentConnectionSchemaAsync", () => StartupSchemaRepair.EnsurePaymentConnectionSchemaAsync(db), db, app.Logger);
    // 532: Refer a Friend (ReferralProgramSettings, ReferralCodes, Referrals, ReferralPayPalPlans).
    await StartupGuard.RunStepAsync("StartupSchemaRepair.EnsureReferralSchemaAsync", () => StartupSchemaRepair.EnsureReferralSchemaAsync(db), db, app.Logger);
    // 683 (L01-03, the owner 2026-12-01): stored client countries that clearly mean Canada ("CAN", "CDN", "canada.") become "Canada"; "CA" and "Ontario, Canada" stay as typed.
    await StartupGuard.RunStepAsync("StartupSchemaRepair.CorrectClientCountriesThatMeanCanadaAsync", () => StartupSchemaRepair.CorrectClientCountriesThatMeanCanadaAsync(db), db, app.Logger);
    // 481: after both send tables exist -- marks recipient rows left Queued under a finished letter or card.
    await StartupGuard.RunStepAsync("StartupSchemaRepair.RepairRecipientsStrandedUnderFinishedSendsAsync", () => StartupSchemaRepair.RepairRecipientsStrandedUnderFinishedSendsAsync(db), db, app.Logger);
    // 683 (D03-15, batch 28): four tables nothing uses are dropped, each only while it holds no row.
    await StartupGuard.RunStepAsync("StartupSchemaRepair.DropUnusedEmptyTablesAsync", () => StartupSchemaRepair.DropUnusedEmptyTablesAsync(db), db, app.Logger);
    // Must run AFTER the three CREATE TABLE passes above (E-Card, E-Letter, Poll) -- it adds the
    // delivery-tracking columns to tables those create. Shared with IPRO.Admin/Program.cs so the
    // column list cannot drift between the two apps; see INVARIANTS.md rule 4.
    await StartupGuard.RunStepAsync("EmailDeliverySchema.EnsureAsync", () => EmailDeliverySchema.EnsureAsync(db), db, app.Logger);
    // MigrateAsync + FinancialLedgerSchemaGuard used to sit here. They moved to the TOP of this block
    // on 2026-08-15 so that migration-created tables exist before the repairs try to ALTER them --
    // see the comment there. The guard runs a second time below, after the repair CREATE TABLEs, in
    // case any of them recreated a cascade path into the ledger.
    await StartupGuard.RunStepAsync("FinancialLedgerSchemaGuard.EnsureAsync", () => IPRO.DataAccess.FinancialLedgerSchemaGuard.EnsureAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("PackageEntitlementSeeder.SeedAsync", () => PackageEntitlementSeeder.SeedAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("TaxRateSeeder.SeedAsync", () => TaxRateSeeder.SeedAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("WebsiteTemplateSeeder.SeedAsync", () => WebsiteTemplateSeeder.SeedAsync(db), db, app.Logger);
    await StartupGuard.RunStepAsync("WebsiteStarterContentSeeder.SeedAsync", () => WebsiteStarterContentSeeder.SeedAsync(db, seedLogger), db, app.Logger);
    await StartupGuard.RunStepAsync("WebsiteStarterContentSeeder.SeedNavV2AdditionsAsync", () => WebsiteStarterContentSeeder.SeedNavV2AdditionsAsync(db, seedLogger), db, app.Logger);
    // 495: the Generic edition's own six starter pages (one-time, its own guard).
    await StartupGuard.RunStepAsync("WebsiteStarterContentSeeder.SeedGenericEditionAsync", () => WebsiteStarterContentSeeder.SeedGenericEditionAsync(db, seedLogger), db, app.Logger);

    // QA-only, sandbox-gated (see QaDailyBillingPackageSeeder). Involves live PayPal API calls, so
    // isolated the same way as starter-content seeding above -- a PayPal outage at boot must never
    // take the app down.
    try
    {
        var billingForSeed = scope.ServiceProvider.GetRequiredService<IBillingService>();
        var payPalSettings = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<PayPalSettings>>().Value;
        await QaDailyBillingPackageSeeder.SeedAsync(db, billingForSeed, payPalSettings.IsSandbox, seedLogger);
    }
    catch (Exception ex)
    {
        seedLogger.LogError(ex, "QA daily-billing test package seeding failed. The app is starting anyway.");
        Console.Error.WriteLine("[QaDailyBillingPackageSeeding] FAILED: " + ex);
    }

    var blob = scope.ServiceProvider.GetRequiredService<IBlobStorageService>();
    await StartupGuard.RunStepAsync("blob.EnsureContainerAccessAsync", () => blob.EnsureContainerAccessAsync("portal-documents", isPrivate: true), db, app.Logger);
    await StartupGuard.RunStepAsync("blob.EnsureContainerAccessAsync", () => blob.EnsureContainerAccessAsync("agent-documents", isPrivate: true), db, app.Logger);

    // LAST, after every schema repair and seeder: report any model relationship whose foreign key
    // the database does not enforce and that is not in the known baseline (auditor 5, F14). Never
    // fatal -- see SchemaIntegrityReporter.
    await IPRO.DataAccess.SchemaIntegrityReporter.ReportAsync(db, "IPRO.Web");
}

app.Run();

// REMOVED 2026-08-08 along with MarkPublicSlugOverrideAsync and HasPortalSessionCookie.
//
// BuildPortalRoutePrefixes() reflected over every controller and reserved its name as a portal
// prefix on all hosts, so an agent page slugged "testimonials" was swallowed by
// TestimonialsController and the visitor got a login form. Patching that produced a published-page
// lookup, then a cookie exemption, then an exemption to the exemption -- four mechanisms deciding
// one question, none of them agreeing.
//
// /portal answers the question by itself. Nothing needs to know which controller names exist.

// Reserved no matter what an agent names a page. Losing any of these on an agent's own domain would
// lock them (or their clients) out rather than merely hiding content.
static bool IsNeverShadowedPrefix(string segment) => segment.ToLowerInvariant() switch
{
    "account" or "billing" or "publicwebsite" or "media" or "hangfire" or "health" => true,

    // 456: the branded status pages. On an agent host /error/404 must reach ErrorController, not
    // the public site's slug lookup (which would answer with a second, bare 404).
    "error" => true,

    // The CLIENT-facing surfaces. These are not agent-portal pages and must NOT move under /portal:
    // an agent's client reaches them on the AGENT'S domain, by following a link in an email we sent
    // them (portal invitation, invoice, poll, testimonial request). Those links are already in
    // people's inboxes and cannot be rewritten.
    //
    // Only "clientportal" and "clientportalaccount" were listed until 2026-08-08, so
    // /ClientPortalMessages, /ClientPortalDocuments and /ClientPortalAppointments 404'd on every
    // agent domain -- a client signed into the portal hit the agent's public 404 on Messages,
    // Documents or Appointments. Found while fixing the agent-facing half of the same problem.
    "clientportal" or "clientportalaccount" or "clientportalappointments"
        or "clientportaldocuments" or "clientportalmessages" or "clientportalpreferences"
        or "clientportalprofile" => true,

    // Attribute-routed client-facing endpoints: ClientDocumentController [Route("invoice")],
    // PollVoteController [Route("Poll/[action]")], TestimonialRequestController [Route("testimonial")].
    "invoice" or "poll" or "testimonial" => true,

    // EmailPreferencesController [Route("email-preferences")] -- the unsubscribe link carried by
    // every email we send. This one matters more than the rest of the list: an unsubscribe that
    // 404s is not a broken page, it is a spam complaint, and these links stay in inboxes for years.
    "email-preferences" => true,

    // 488: EmailTrackingController [Route("t")] -- the open pixel (/t/o/...gif; an extension, so it
    // never reached the slug lookup anyway) and the click redirect (/t/c/..., no extension, so it
    // would have). Every tracked link in every adviser's mail points here, for years.
    "t" => true,

    _ => false
};

static string NormalizeHostForLookup(string host) => host.Trim().Trim('.').ToLowerInvariant();

// IsPublicAgentHost was deleted here on 2026-08-08. It was a near-copy of the host checks inside
// ShouldRouteToPublicWebsite -- same question, two answers, and they had already drifted (only the
// one below knows about App:BaseUrl and App:TemporarySiteRootDomain). Two predicates for "is this an
// agent's public host" is the same failure that let the slug collision survive three fixes.
static bool ShouldRouteToPublicWebsite(HttpContext context, IConfiguration configuration) =>
    HttpMethods.IsGet(context.Request.Method) && IsPublicWebsiteAddress(context, configuration);

// 554: the address half of the rule, on its own. Whether this host and path belong to a customer's
// public site says nothing about the method: a HEAD for such an address is answered as the GET would
// be (HeadRequests), and it is this test that decides which addresses those are.
static bool IsPublicWebsiteAddress(HttpContext context, IConfiguration configuration)
{
    // 553: an old-style page address (/about.html, /services.php) is the one kind of path with an
    // extension that belongs to the public site. This app serves no file of those kinds (static files
    // have already had their turn), and on an adviser's own domain it is an address of their previous
    // website: the public site knows where it went (OldAddresses) or answers with its own 404.
    if (context.Request.Path.HasValue && Path.HasExtension(context.Request.Path.Value) &&
        !IPRO.Web.Infrastructure.PlatformAliasHosts.IsLegacyPage(context.Request.Path)) return false;

    // /portal belongs to the portal on every host, unconditionally. This is the whole point of the
    // prefix: no slug lookup, no cookie check, no reserved list -- one segment decides it. An agent
    // cannot reach it by naming a page "portal" either, because this returns before any of that.
    if (context.Request.Path.StartsWithSegments("/portal", StringComparison.OrdinalIgnoreCase))
    {
        return false;
    }

    var requestPath = context.Request.Path.Value?.Trim('/') ?? string.Empty;
    var firstSegment = requestPath.Split('/', 2)[0];

    // The only paths an agent host does NOT surrender to the public site. These are not "portal
    // features" -- they are the ways in and the ways to recover. Losing them on an agent's own domain
    // would lock the agent or their clients out rather than merely hiding a page, and /health has to
    // answer for the load-balancer probe on every hostname it might arrive under.
    if (firstSegment.Length > 0 && IsNeverShadowedPrefix(firstSegment)) return false;

    // NOTE: there is deliberately no portal-controller-name check here, and no auth-cookie check.
    // Adding either one back re-creates the collision this file spent three days fixing. If a portal
    // route needs to be reachable on an agent's domain, it is reachable at /portal/<that route>.

    var host = NormalizeHostForLookup(context.Request.Host.Host);
    if (string.IsNullOrWhiteSpace(host)) return false;
    if (host is "localhost" or "127.0.0.1" or "::1") return false;
    if (host.EndsWith(".azurewebsites.net", StringComparison.OrdinalIgnoreCase)) return false;

    var adminDomain = configuration["App:AdminDomain"]?.Trim().Trim('.').ToLowerInvariant();
    if (!string.IsNullOrWhiteSpace(adminDomain) && host == adminDomain) return false;
    if (host.StartsWith("admin.", StringComparison.OrdinalIgnoreCase)) return false;

    var platformDomains = (configuration["App:PlatformDomains"] ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(d => d.Trim().Trim('.').ToLowerInvariant())
        .Where(d => !string.IsNullOrWhiteSpace(d))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (platformDomains.Contains(host)) return false;

    // 683 (audit 2026-11-26, W12-12): through WebAppUrlHelper, which knows the placeholder value and the second key.
    var baseUrl = IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(configuration);
    if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
        string.Equals(host, uri.Host, StringComparison.OrdinalIgnoreCase))
    {
        return false;
    }

    // 683 (audit 2026-11-26, W10-22): this read "a free address, or not a platform domain", and a platform domain has
    // already returned above: it was always true. Every host that reaches this line is an adviser's.
    return true;
}

static string EnsureMySqlMigrationOptions(string connectionString)
{
    return connectionString.Contains("Allow User Variables", StringComparison.OrdinalIgnoreCase)
        ? connectionString
        : connectionString.TrimEnd(';') + ";Allow User Variables=True";
}

static (System.Net.IPAddress prefix, int length) ParseCidr(string cidr)
{
    var parts = cidr.Split('/');
    return (System.Net.IPAddress.Parse(parts[0]), int.Parse(parts[1]));
}

class WebDashboardAuthorizationFilter : IDashboardAuthorizationFilter
{
    private readonly bool _isDevelopment;

    public WebDashboardAuthorizationFilter(bool isDevelopment) => _isDevelopment = isDevelopment;

    // IPRO.Web has no operator/staff role of its own -- IPRO.Admin already exposes
    // this same underlying Hangfire storage to authenticated SuperAdmins. Only allow
    // the dashboard here during local development.
    public bool Authorize(DashboardContext context) => _isDevelopment;
}
