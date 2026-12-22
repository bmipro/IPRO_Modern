using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
using Xunit;

namespace IPRO.IntegrationTests;

// The focused audit of 2026-12-18 (TODO 779), second fix batch (2026-12-22).
public partial class SelfBooking658FlowTests
{
    // 779-13: a time that has begun is not booked by a late press of the email's button; the person is told why.
    [Fact]
    public async Task A_time_that_has_already_started_cannot_be_confirmed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _, kindId) = await SeedAsync(testDb, "s779");
        var email = new TestEmailRecorder();
        var desk = Desk(db, email);
        var page = (await desk.OpenAsync(agentId))!;

        var held = (await desk.BookAsync(page, kindId, Ten, Visitor("late@example.test"), null, Now)).Booking!;
        Assert.Equal(BookingStatus.Held, held.Status);

        var afterItBegan = AgentLocalTime.ToUtc(Ten, page.Adviser.TimeZone).AddMinutes(1);
        var outcome = await desk.ConfirmAsync(held, afterItBegan);
        Assert.Equal(BookingDesk.Started, outcome.Problem);
        Assert.Equal(BookingStatus.Held, held.Status);
    }
}

public class Audit779SecondBatchTests
{
    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }

    // 779-18, 779-19: the page that asks Google on every load and the calendar feed each have an allowance of their own.
    [Fact]
    public void The_move_page_and_the_calendar_feed_are_limited()
    {
        var booking = Read(Path.Combine("src", "IPRO.Web", "Controllers", "PublicBookingController.cs")).Replace("\r\n", "\n");
        Assert.Contains("[EnableRateLimiting(EndpointRateLimits.BookingMovePage)]   // 779-18\n    [HttpGet(\"/PublicWebsite/Booking/{link}/Move\")]", booking);
        var feed = Read(Path.Combine("src", "IPRO.Web", "Controllers", "CalendarLinkController.cs")).Replace("\r\n", "\n");
        Assert.Contains("[EnableRateLimiting(EndpointRateLimits.CalendarFeed)]   // 779-19\n    [HttpGet(CalendarLinks.Path + \"/{link}/ipro.ics\")]", feed);
        Assert.Equal((20, TimeSpan.FromMinutes(1)), EndpointRateLimits.Policies[EndpointRateLimits.BookingMovePage]);
        Assert.Equal((60, TimeSpan.FromMinutes(5)), EndpointRateLimits.Policies[EndpointRateLimits.CalendarFeed]);
    }

    // 779-21: the name a person gave a file is not written to the log; the stored id still finds the file.
    [Theory]
    [InlineData("https://acct.blob.core.windows.net/portal-documents/0123456789abcdef0123456789abcdef_2026 tax return - J Smith.pdf",
        "https://acct.blob.core.windows.net/portal-documents/0123456789abcdef0123456789abcdef_(name left out)")]
    [InlineData("https://acct.blob.core.windows.net/portal-documents/0123456789abcdef0123456789abcdef_a.pdf?sv=1&sig=x",
        "https://acct.blob.core.windows.net/portal-documents/0123456789abcdef0123456789abcdef_(name left out)")]
    [InlineData("https://elsewhere.example/files/J Smith passport.jpg", "https://elsewhere.example/files/(name left out)")]
    [InlineData("", "(name left out)")]
    [InlineData(null, "(name left out)")]
    public void A_file_address_in_the_log_leaves_out_the_persons_own_name_for_it(string? address, string logged) =>
        Assert.Equal(logged, IPRO.Utility.AzureBlobStorageService.ForLog(address));

    [Fact]
    public void The_storage_service_logs_no_whole_file_address()
    {
        var source = Read(Path.Combine("src", "IPRO.Utility", "BlobStorageService.cs"));
        Assert.DoesNotContain("\", blobUrl);", string.Join("\n", source.Split('\n').Where(line => line.Contains("_logger.Log"))));
    }

    // 779-25: a name longer than its column is shortened before the file is stored, and keeps its ending.
    [Fact]
    public void A_file_name_longer_than_its_column_is_shortened_and_keeps_its_ending()
    {
        Assert.Equal("Return.pdf", KeptFileName.Clip("  Return.pdf "));
        Assert.Equal(string.Empty, KeptFileName.Clip(null));
        var kept = KeptFileName.Clip(new string('a', 400) + ".pdf");
        Assert.Equal(255, kept.Length);
        Assert.EndsWith(".pdf", kept);
        Assert.Equal(255, KeptFileName.Clip(new string('b', 300)).Length);                              // no ending to keep
        Assert.Equal(255, KeptFileName.Clip("x." + new string('c', 300)).Length);                       // a "." that is no ending
        Assert.Equal(new string('d', 251) + ".pdf", KeptFileName.Clip(new string('d', 251) + ".pdf"));  // exactly 255: untouched

        foreach (var file in new[] { "ClientPortalDocumentsController.cs", "DocumentsController.cs", "ClientsController.cs" })
            Assert.Contains("KeptFileName.Clip(", Read(Path.Combine("src", "IPRO.Web", "Controllers", file)));
    }
    // 792 (the owner's choice, 2026-12-22): drafted services are names only, so a taken Services block is drawn as the
    // compact check list, not as tall cards holding one name each. A layout the adviser picked is left alone.
    [Theory]
    [InlineData(WebsiteBlockTypes.Services, null, "list")]
    [InlineData(WebsiteBlockTypes.Services, "", "list")]
    [InlineData(WebsiteBlockTypes.Services, "cards", "list")]
    [InlineData(WebsiteBlockTypes.Services, "icons", "icons")]
    [InlineData(WebsiteBlockTypes.Services, "list", "list")]
    [InlineData(WebsiteBlockTypes.Hero, "split", "split")]
    [InlineData(WebsiteBlockTypes.CallToAction, null, "")]
    public void Taken_services_are_drawn_as_the_check_list(string blockType, string? layout, string after) =>
        Assert.Equal(after, IPRO.Web.Controllers.FirstPagesController.LayoutAfterUse(blockType, layout));
}
