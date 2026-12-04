using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: batch 19, group B (My Website settings, menu, analytics, leads, page addresses).
//   W08-12  adding a domain the adviser already has says so instead of an error page
//   W08-13  Enter in a menu label saves it (the move arrows are no longer the row form's buttons)
//   W08-16  analytics days are the adviser's days, and a day with no views has a bar
//   W08-17  the leads date filter uses the adviser's days
//   W08-23  the leads export starts with a UTF-8 byte order mark
//   W12-14  a page address the scanner filter blocks (wp-...) is refused when the page is made
public class Batch19WebsiteTests
{
    private const string Pacific = "(GMT-08:00) Pacific Time (US & Canada)";
    private const string Eastern = "(GMT-05:00) Eastern Time (US & Canada)";

    // ---------------------------------------------------------------- W08-12

    [Fact]
    public async Task Adding_a_domain_the_adviser_already_has_says_so_and_opens_its_guide()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await AdviserAsync(db, Eastern);
        var root = ($"f19{Guid.NewGuid():N}")[..12] + ".test";
        var existing = new AgentDomain
        {
            AgentUserId = agentId, AgentWebsiteId = websiteId, DomainName = "www." + root, WwwDomain = "www." + root, RootDomain = root,
            DnsTarget = "ipro-prod-web.azurewebsites.net", IsPrimary = true, VerificationToken = "ipro-0123456789abcdef0123456789abcdef",
            DnsStatus = AgentDomainStatus.PendingDns, AzureBindingStatus = AgentDomainStatus.BindingPending, SslStatus = AgentDomainStatus.BindingPending,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5), UpdatedAt = DateTime.UtcNow.AddMinutes(-5),
        };
        db.Add(existing);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // "firm.ca" is saved as www.firm.ca, the row already there: before the fix the insert hit the unique index.
        var controller = Website(db, agentId);
        var result = await controller.AddDomain(root);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Contains("is already on your account", controller.TempData["Error"] as string);
        Assert.Equal(existing.Id, controller.TempData["OpenDomainGuide"]);
        Assert.Equal(1, await db.AgentDomains.CountAsync(d => d.AgentUserId == agentId));
    }

    // ---------------------------------------------------------------- W08-13

    [Fact]
    public async Task Save_is_the_only_submit_button_of_each_menu_row_so_Enter_saves_the_label()
    {
        var html = await RenderNavigationAsync();
        var rows = Regex.Matches(html, "<form method=\"post\" action=\"/portal/WebsitePages/SaveNavigationItem\"(.*?)</form>", RegexOptions.Singleline);
        Assert.Equal(2, rows.Count);
        foreach (Match row in rows)
        {
            Assert.DoesNotContain("formaction=", row.Value);
            // The arrows sit in the row but belong to the row's own move form; the first button of the row form is Save.
            var ownButtons = Regex.Matches(row.Value, "<button\\b([^>]*)>(.*?)</button>", RegexOptions.Singleline)
                .Where(b => !b.Groups[1].Value.Contains("form=\"", StringComparison.Ordinal))
                .ToList();
            Assert.Single(ownButtons);
            Assert.Contains("Save", ownButtons[0].Groups[2].Value);
        }

        foreach (var id in new[] { 7, 8 })
        {
            Assert.Contains($"form=\"nav-move-{id}\" name=\"direction\" value=\"up\"", html);
            Assert.Contains($"form=\"nav-move-{id}\" name=\"direction\" value=\"down\"", html);
            var move = Regex.Match(html, $"<form id=\"nav-move-{id}\" method=\"post\" action=\"/portal/WebsitePages/MoveNavigationItem/{id}\" hidden>(.*?)</form>", RegexOptions.Singleline);
            Assert.True(move.Success, $"no move form for page {id}");
            Assert.Contains("__RequestVerificationToken", move.Groups[1].Value);
        }
    }

    // ---------------------------------------------------------------- W08-16

    [Fact]
    public async Task Analytics_counts_a_view_on_the_advisers_own_day_and_gives_every_day_a_bar()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await AdviserAsync(db, Pacific);

        var today = AgentLocalTime.FromUtc(DateTime.UtcNow, Pacific).Date;
        var evening = today.AddDays(-3);
        // 8 p.m. in Vancouver is 3 or 4 a.m. UTC the next day.
        db.Add(new WebsitePageView
        {
            AgentWebsiteId = websiteId, SourceDomain = "site.example.test", Path = "/about", VisitorHash = "visitor-one",
            CreatedAt = AgentLocalTime.ToUtc(evening.AddHours(20), Pacific),
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await Analytics(db, agentId).Index(7);
        var model = Assert.IsType<WebsiteAnalyticsViewModel>(Assert.IsType<ViewResult>(result).Model);

        var points = model.DailyViews.ToList();
        Assert.Equal(7, points.Count);
        Assert.Equal(today.AddDays(-6), points[0].Date);
        Assert.Equal(today, points[^1].Date);
        Assert.Equal(1, points.Single(p => p.Date == evening).Views);
        Assert.Equal(1, points.Single(p => p.Date == evening).Visitors);
        Assert.Equal(0, points.Single(p => p.Date == evening.AddDays(1)).Views);
        Assert.Equal(1, model.TotalViews);
    }

    [Fact]
    public async Task Vs_prior_period_compares_a_window_as_long_as_this_one_so_far()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await AdviserAsync(db, Pacific);

        var today = AgentLocalTime.FromUtc(DateTime.UtcNow, Pacific).Date;
        var cutoff = AgentLocalTime.ToUtc(today.AddDays(-6), Pacific);
        WebsitePageView View(DateTime atUtc, string who) => new()
        {
            AgentWebsiteId = websiteId, SourceDomain = "site.example.test", Path = "/", VisitorHash = who, CreatedAt = atUtc,
        };
        db.AddRange(
            View(DateTime.UtcNow.AddMinutes(-1), "now"),          // this period
            View(cutoff.AddHours(-1), "late-prior"),               // the prior period, either way it is counted
            View(cutoff.AddDays(-7).AddMinutes(5), "early-prior")); // 7 whole days back: longer than this period so far
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var model = Assert.IsType<WebsiteAnalyticsViewModel>(Assert.IsType<ViewResult>(await Analytics(db, agentId).Index(7)).Model);
        Assert.Equal(1, model.TotalViews);
        Assert.Equal(0m, model.ViewChangePercent);   // one against one, not one against two (-50%)
        var view = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Views", "WebsiteAnalytics", "Index.cshtml"));
        Assert.Contains("point.Views == 0 ? 0m :", view);
        Assert.Contains(".analytics-bar.zero{min-height:0}", view);
    }

    // ---------------------------------------------------------------- W08-17

    [Fact]
    public async Task The_leads_date_filter_uses_the_advisers_days()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await AdviserAsync(db, Eastern);
        var fifth = new DateTime(2026, 11, 5);
        // 8 p.m. Toronto time on the 5th is 1 a.m. UTC on the 6th.
        var createdAt = AgentLocalTime.ToUtc(fifth.AddHours(20), Eastern);
        Assert.Equal(6, createdAt.Day);
        db.Add(new WebsiteLead
        {
            AgentUserId = agentId, AgentWebsiteId = websiteId, FirstName = "Evening", LastName = "Lead",
            Email = "evening.lead@example.com", Message = "Please call", CreatedAt = createdAt, UpdatedAt = createdAt,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var upToTheFifth = await Leads(db, agentId).Index(toDate: fifth);
        Assert.Single(Assert.IsAssignableFrom<IEnumerable<WebsiteLead>>(Assert.IsType<ViewResult>(upToTheFifth).Model));

        var fromTheSixth = await Leads(db, agentId).Index(fromDate: fifth.AddDays(1));
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<WebsiteLead>>(Assert.IsType<ViewResult>(fromTheSixth).Model));

        var export = Assert.IsType<FileContentResult>(await Leads(db, agentId).Export(fromDate: fifth, toDate: fifth));
        Assert.Contains("evening.lead@example.com", Encoding.UTF8.GetString(export.FileContents));
    }

    // ---------------------------------------------------------------- W08-23

    [Fact]
    public async Task The_leads_export_starts_with_a_byte_order_mark_and_keeps_accents()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await AdviserAsync(db, Eastern);
        var first = "St" + (char)0xE9 + "phane";
        var last = "C" + (char)0xF4 + "t" + (char)0xE9;
        db.Add(new WebsiteLead
        {
            AgentUserId = agentId, AgentWebsiteId = websiteId, FirstName = first, LastName = last,
            Email = "stephane@example.com", Message = "Bonjour",
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var export = Assert.IsType<FileContentResult>(await Leads(db, agentId).Export());
        var bytes = export.FileContents;
        Assert.True(bytes.Length > 3);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.StartsWith("Date,First Name", text);
        Assert.Contains(first, text);
        Assert.Contains(last, text);
    }

    // ---------------------------------------------------------------- W12-14

    [Theory]
    [InlineData("wp-financial-planning")]
    [InlineData("WP-Planning")]
    [InlineData("wp_notes")]
    [InlineData("cgi-bin")]
    [InlineData("phpmyadmin")]
    [InlineData("/wp-admin/")]
    public void An_address_the_scanner_filter_blocks_is_reserved_with_its_own_reason(string slug)
    {
        Assert.True(ReservedPageAddresses.IsReserved(slug), slug);
        Assert.True(ReservedPageAddresses.IsBlockedForScanners(slug), slug);
        Assert.Contains("WordPress", ReservedPageAddresses.Refusal(slug));
        Assert.Contains("WordPress", ReservedPageAddresses.StillThere(slug));
    }

    // The two lists must agree: every address ScannerProbes answers "Not found." is refused for a page, and nothing more.
    [Theory]
    [InlineData("wp-login.php")]
    [InlineData("wp-admin")]
    [InlineData("wp-financial-planning")]
    [InlineData("wp_blog_footer.php")]
    [InlineData("blog/wp-admin/setup-config.php")]
    [InlineData("xmlrpc.php")]
    [InlineData("cgi-bin")]
    [InlineData("phpmyadmin")]
    [InlineData(".env")]
    [InlineData(".git/config")]
    [InlineData("proc/self/environ")]
    [InlineData("etc/passwd")]
    [InlineData("vendor/phpunit/phpunit")]
    [InlineData("wp")]
    [InlineData("wordpress")]
    [InlineData("wpforms-guide")]
    [InlineData("financial-planning-wp")]
    [InlineData("procedures")]
    [InlineData("etcetera")]
    [InlineData(".well-known")]
    [InlineData("about")]
    [InlineData("services.php")]
    public void The_page_rule_agrees_with_the_scanner_filter(string slug) =>
        Assert.Equal(ScannerProbes.IsProbe(new PathString("/" + slug)), ReservedPageAddresses.IsBlockedForScanners(slug));

    [Fact]
    public async Task The_page_editor_refuses_a_page_titled_WP_Financial_Planning()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await AdviserAsync(db, Eastern);

        var create = Pages(db, agentId);
        await create.SavePage(0, "WP Financial Planning", "", "WP Financial Planning", "", "", null, true, true, false);

        Assert.Equal(ReservedPageAddresses.Refusal("wp-financial-planning"), create.TempData["Error"]);
        Assert.False(await db.WebsitePages.AnyAsync(p => p.AgentWebsiteId == websiteId && p.Slug == "wp-financial-planning"));
    }

    [Fact]
    public async Task A_former_home_page_titled_WP_Planning_gets_an_address_visitors_can_reach()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await AdviserAsync(db, Eastern);
        var home = new WebsitePage { AgentWebsiteId = websiteId, Title = "WP Planning", Slug = "home", NavigationLabel = "WP Planning", IsHomePage = true, IsPublished = true, SortOrder = 1 };
        var about = new WebsitePage { AgentWebsiteId = websiteId, Title = "About", Slug = "about", NavigationLabel = "About", IsPublished = true, SortOrder = 2 };
        db.AddRange(home, about);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Pages(db, agentId).SavePage(about.Id, "About", "about", "About", "", "", null, true, true, true);

        db.ChangeTracker.Clear();
        var former = await db.WebsitePages.AsNoTracking().SingleAsync(p => p.Id == home.Id);
        Assert.False(former.IsHomePage);
        Assert.Equal("page-wp-planning-page", former.Slug);
        Assert.False(ScannerProbes.IsProbe(new PathString("/" + former.Slug)));
    }

    // ---- harness --------------------------------------------------------------------------------------

    private static async Task<(int AgentId, int WebsiteId)> AdviserAsync(IPRODbContext db, string timeZone)
    {
        var rule = new BillingRule { PackageName = ($"B19-{Guid.NewGuid():N}")[..20], MonthlyPrice = 60m, AnnualPrice = 600m };
        var template = new WebsiteTemplate { Name = "Modern", TemplateKey = ($"b19-{Guid.NewGuid():N}")[..16], BusinessType = "All", IsActive = true };
        db.AddRange(rule, template);
        await db.SaveChangesAsync();
        db.Add(new PackageFeature { BillingRuleId = rule.Id, FeatureCode = PackageFeatureCodes.InstantWebsite, FeatureName = "Website", IsIncluded = true });
        db.Add(new PackageFeature { BillingRuleId = rule.Id, FeatureCode = PackageFeatureCodes.MultiDomainSupport, FeatureName = "Domains", IsIncluded = true, LimitValue = -1 });
        db.Add(new PackageFeature { BillingRuleId = rule.Id, FeatureCode = PackageFeatureCodes.VisitorTracking, FeatureName = "Visitor tracking", IsIncluded = true });
        var agent = new AgentUser
        {
            UserName = ($"b19-{Guid.NewGuid():N}")[..20], Email = ($"b19-{Guid.NewGuid():N}")[..14] + "@example.com",
            FirstName = "Riley", LastName = "Example", CompanyName = "Example Planning",
            DomainName = ($"b19-{Guid.NewGuid():N}")[..24] + ".247advisers.com", Country = "Canada", Province = "Ontario",
            PackageId = rule.Id, TrialEndsAt = null, TimeZone = timeZone,
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.Add(new IPRO.Entities.Billing
        {
            AgentUserId = agent.Id, BillingRuleId = rule.Id, Amount = 60m, Status = BillingStatus.Active,
            Period = BillingPeriod.Monthly, StartDate = DateTime.UtcNow.AddDays(-40), NextBillingDate = DateTime.UtcNow.AddDays(20),
        });
        var website = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, SiteTitle = "Example Planning", IsPublished = true };
        db.Add(website);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (agent.Id, website.Id);
    }

    private static WebsiteController Website(IPRODbContext db, int agentId)
    {
        var controller = new WebsiteController(
            new WebsiteService(new UnitOfWork(db)), new NullBlob(), new PackageEntitlementService(new UnitOfWork(db), db),
            new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:WebsiteDnsTarget"] = "ipro-prod-web.azurewebsites.net",
            }).Build(), db, new NoDomainCheck(), new NoAzure(), NullLogger<WebsiteController>.Instance, new MemoryCache(new MemoryCacheOptions()));
        Sign(controller, agentId);
        return controller;
    }

    private static WebsiteAnalyticsController Analytics(IPRODbContext db, int agentId)
    {
        var controller = new WebsiteAnalyticsController(db, new PackageEntitlementService(new UnitOfWork(db), db));
        Sign(controller, agentId);
        return controller;
    }

    private static WebsiteLeadsController Leads(IPRODbContext db, int agentId)
    {
        var controller = new WebsiteLeadsController(db);
        Sign(controller, agentId);
        return controller;
    }

    private static WebsitePagesController Pages(IPRODbContext db, int agentId)
    {
        var controller = new WebsitePagesController(db, new PackageEntitlementService(new UnitOfWork(db), db), new NullBlob());
        Sign(controller, agentId);
        return controller;
    }

    private static void Sign(Controller controller, int agentId)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString(CultureInfo.InvariantCulture)) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new TempDataDictionary(context, new NullTempData());
    }

    // The Header & Menu page from its compiled view, without the layout (as PromotionalPopup529Tests renders it).
    private static async Task<string> RenderNavigationAsync()
    {
        var model = new WebsiteNavigationViewModel
        {
            Website = new AgentWebsite(),
            Header = new WebsiteHeaderSettings(),
            Pages = new List<WebsitePage>
            {
                new() { Id = 7, Title = "Home", Slug = "home", NavigationLabel = "Home", IsHomePage = true, SortOrder = 1, ShowInNavigation = true },
                new() { Id = 8, Title = "About", Slug = "about", NavigationLabel = "About", SortOrder = 2, ShowInNavigation = true },
            },
            AnnouncementAccess = new PackageFeatureAccess { IsIncluded = true },
            PopupAccess = new PackageFeatureAccess { IsIncluded = true }
        };
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new Microsoft.AspNetCore.Builder.WebApplicationOptions
        {
            ApplicationName = typeof(WebsitePagesController).Assembly.GetName().Name,
            ContentRootPath = Path.Combine(RepoRoot(), "src", "IPRO.Web"),
            EnvironmentName = "Production"
        });
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(WebsitePagesController).Assembly);
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Items["CspNonce"] = "n19";
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "render"));
        var actionContext = new ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
        var engine = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Mvc.Razor.IRazorViewEngine>();
        var found = engine.GetView(executingFilePath: null, viewPath: "~/Views/WebsitePages/Navigation.cshtml", isMainPage: false);
        Assert.True(found.Success, "Navigation.cshtml was not found among the portal's compiled views");
        var viewData = new ViewDataDictionary<WebsiteNavigationViewModel>(
            new Microsoft.AspNetCore.Mvc.ModelBinding.EmptyModelMetadataProvider(), new Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary()) { Model = model };
        await using var writer = new StringWriter();
        await found.View!.RenderAsync(new Microsoft.AspNetCore.Mvc.Rendering.ViewContext(actionContext, found.View, viewData,
            new TempDataDictionary(http, new NullTempData()), writer, new HtmlHelperOptions()));
        return writer.ToString();
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    private sealed class NoDomainCheck : IDomainCheckService
    {
        public Task<bool> CheckAsync(AgentDomain domain, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class NoAzure : IAzureDomainAutomationService
    {
        public bool IsConfigured => false;
        public Task<AzureDomainAutomationResult> EnsureDomainAsync(string hostName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AzureDomainAutomationResult { Success = false, Message = "not in tests" });
        public Task<AzureDomainAutomationResult> EnsureRootDomainAsync(string hostName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AzureDomainAutomationResult { Success = false, Message = "not in tests" });
        public Task<AzureDomainAutomationResult> RemoveDomainAsync(string hostName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AzureDomainAutomationResult { Success = false, Message = "not in tests" });
    }

    private sealed class NullBlob : IBlobStorageService
    {
        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) => Task.FromResult("https://blob.example.test/x");
        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(true);
        public Task<Stream?> DownloadAsync(string blobUrl) => Task.FromResult<Stream?>(null);
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://blob.example.test/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    private sealed class NullTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
