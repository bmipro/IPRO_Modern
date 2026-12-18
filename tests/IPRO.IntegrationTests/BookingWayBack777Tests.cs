using System.Collections.Generic;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 777: a booking screen was a dead end. "Please check your email" had no link anywhere (the owner, on staging, 2026-12-18).
// Every booking screen now ends with a way back to the adviser's website.
public class BookingWayBack777Tests
{
    [Fact]
    public async Task On_an_advisers_own_address_every_booking_screen_leads_back_to_the_home_page()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var onTheSite = Page(db, cache, "www.adviser.test");
        Assert.IsType<ViewResult>(await onTheSite.Manage("nothing"));
        Assert.Equal("/", onTheSite.ViewData[PublicBookingController.WayBackKey]);

        var onTheBookingPage = Page(db, cache, "www.adviser.test");
        Assert.IsType<ViewResult>(await onTheBookingPage.Book(new string('a', 24), null, null, null));
        Assert.Equal("/", onTheBookingPage.ViewData[PublicBookingController.WayBackKey]);
    }

    // The home page of iPro's shared address is iPro's, not the adviser's: no link is better than that one.
    [Fact]
    public async Task On_the_shared_address_a_screen_with_no_adviser_has_no_link()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var shared = Page(db, cache, "app.example.test");
        Assert.IsType<ViewResult>(await shared.Manage("nothing"));
        Assert.False(shared.ViewData.ContainsKey(PublicBookingController.WayBackKey));
    }

    // The owner's question (2026-12-18): an adviser who keeps their own website and only uses the tools.
    [Fact]
    public async Task An_adviser_who_keeps_their_own_website_is_sent_back_to_it_and_to_nothing_when_no_address_is_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "k777", "k777@example.test");
        await using var db = testDb.CreateContext();
        var settings = new IPRO.Entities.BookingSettings { AgentUserId = agentId, IsOn = true, PublicKey = BookingDesk.NewPublicKey(), GapMinutes = 0 };
        db.AddRange(new IPRO.Entities.MeetingType { AgentUserId = agentId, Name = "Call", Minutes = 30 }, settings);
        await db.SaveChangesAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());

        await OwnWebsitePreference.ChooseAsync(db, agentId, "www.own-777.example.test");
        foreach (var host in new[] { "app.example.test", "k777.free.test" })
        {
            var page = Page(db, cache, host);
            Assert.Equal("~/Views/PublicBooking/Book.cshtml", Assert.IsType<ViewResult>(await page.Book(settings.PublicKey, null, null, null)).ViewName);
            Assert.Equal("https://www.own-777.example.test/", page.ViewData[PublicBookingController.WayBackKey]);
        }

        await OwnWebsitePreference.ChooseAsync(db, agentId, null);
        var noAddress = Page(db, cache, "k777.free.test");
        Assert.IsType<ViewResult>(await noAddress.Book(settings.PublicKey, null, null, null));
        Assert.False(noAddress.ViewData.ContainsKey(PublicBookingController.WayBackKey));
    }

    [Fact]
    public void The_plain_page_around_a_booking_shows_the_link_and_the_shared_address_asks_for_the_advisers_own_domain()
    {
        var shell = Lock583.Read(@"src\IPRO.Web\Views\PublicBooking\_PublicShell.cshtml");
        Assert.Contains("@if (ViewData[IPRO.Web.Controllers.PublicBookingController.WayBackKey] is string wayBack)", shell);
        Assert.Contains("<a href=\"@wayBack\">Back to the website</a>", shell);

        var controller = Lock583.Read(@"src\IPRO.Web\Controllers\PublicBookingController.cs");
        Assert.Contains("if (!PlatformSeoFiles.IsPlatformOrAlias(configuration, Request.Host.Host)) { ViewData[WayBackKey] = \"/\"; return; }", controller);
        Assert.Contains("var home = (await ClientPortalUrls.GetBaseUrlAsync(_db, id, configuration)).TrimEnd('/');", controller);
        Assert.Equal(5, System.Text.RegularExpressions.Regex.Matches(controller, @"await WayBackAsync\(").Count);
        Assert.DoesNotContain("return Closed();", controller);
        // 646: an adviser who keeps their own website is sent back to it, from any address
        Assert.Contains("if (agentId is { } keeper && await OwnWebsitePreference.GetAsync(_db, keeper) is { } own)", controller);
        Assert.Contains("if (AgentOwnWebsite.NormalizeUrl(own.WebsiteUrl) is { } theirs) ViewData[WayBackKey] = theirs;", controller);
        Assert.True(controller.IndexOf("OwnWebsitePreference.GetAsync", System.StringComparison.Ordinal) < controller.IndexOf("PlatformSeoFiles.IsPlatformOrAlias", System.StringComparison.Ordinal));
    }

    private static PublicBookingController Page(IPRODbContext db, IMemoryCache cache, string host)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "https://app.example.test" }).Build();
        var desk = new BookingDesk(db, new PortalBatch598Tests.Plan(true), new TestEmailRecorder(), configuration, null!,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), NullLogger<BookingDesk>.Instance);
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(configuration).BuildServiceProvider() };
        context.Request.Host = new HostString(host);
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.77");
        return new PublicBookingController(db, desk, cache)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(context, new NoTempData())
        };
    }

    private sealed class NoTempData : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
