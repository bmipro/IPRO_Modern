using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 776: the Book a Meeting block of the page editor. It is on the site only while a visitor could book.
public class BookingBlock776Tests
{
    [Fact]
    public void It_is_a_block_of_the_page_editor_and_comes_with_the_client_portal()
    {
        Assert.Contains(WebsiteBlockTypes.Booking, WebsiteBlockTypes.All);
        Assert.Equal("Book a Meeting", WebsiteBlockTypes.DisplayName(WebsiteBlockTypes.Booking));
        Assert.Equal(PackageFeatureCodes.ClientPortal, WebsitePagesController.BlockFeature(WebsiteBlockTypes.Booking));
    }

    [Fact]
    public async Task It_is_on_the_page_only_while_a_visitor_could_book()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await Lock583.SeedAgentAsync(testDb, "a776", "a776@example.test");
        var otherId = await Lock583.SeedAgentAsync(testDb, "b776", "b776@example.test");
        var page = Page(visible: true);

        // Never set up.
        Assert.Null(await BookingBlockBuilder.BuildAsync(db, new Plan(true), agentId, page));

        db.BookingSettings.Add(new BookingSettings { AgentUserId = agentId, IsOn = true, PublicKey = "0123456789abcdef01234567" });
        db.BookingSettings.Add(new BookingSettings { AgentUserId = otherId, IsOn = true, PublicKey = "fedcba9876543210fedcba98" });
        db.MeetingTypes.Add(new MeetingType { AgentUserId = otherId, Name = "Not yours", Minutes = 15, Place = "Elsewhere" });
        await db.SaveChangesAsync();
        // Switched on, with no kind of meeting.
        Assert.Null(await BookingBlockBuilder.BuildAsync(db, new Plan(true), agentId, page));

        db.MeetingTypes.AddRange(
            new MeetingType { AgentUserId = agentId, Name = "Office visit", Minutes = 60, Place = "12 Main St, Toronto", SortOrder = 2 },
            new MeetingType { AgentUserId = agentId, Name = "Phone call", Minutes = 30, Place = "416-555-0100", SortOrder = 1 });
        await db.SaveChangesAsync();

        var shown = (await BookingBlockBuilder.BuildAsync(db, new Plan(true), agentId, page))!;
        Assert.Equal("/PublicWebsite/Book/0123456789abcdef01234567", shown.Address);
        Assert.Equal(new[] { "Phone call|30", "Office visit|60" }, shown.Kinds.Select(k => $"{k.Name}|{k.Minutes}"));

        // A page without the block, or with the block hidden, asks for nothing.
        Assert.Null(await BookingBlockBuilder.BuildAsync(db, new Plan(true), agentId, Page(visible: false)));
        Assert.Null(await BookingBlockBuilder.BuildAsync(db, new Plan(true), agentId, new WebsitePage()));
        Assert.Null(await BookingBlockBuilder.BuildAsync(db, new Plan(true), agentId, null));
        // A plan without the client portal, and a look that has no plan to ask.
        Assert.Null(await BookingBlockBuilder.BuildAsync(db, new Plan(false), agentId, page));
        Assert.Null(await BookingBlockBuilder.BuildAsync(db, null, agentId, page));

        // Switched off.
        await db.BookingSettings.Where(s => s.AgentUserId == agentId).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsOn, false));
        Assert.Null(await BookingBlockBuilder.BuildAsync(db, new Plan(true), agentId, page));
        await db.BookingSettings.Where(s => s.AgentUserId == agentId).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsOn, true));
        Assert.NotNull(await BookingBlockBuilder.BuildAsync(db, new Plan(true), agentId, page));

        // A closed account.
        await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false));
        Assert.Null(await BookingBlockBuilder.BuildAsync(db, new Plan(true), agentId, page));
    }

    [Fact]
    public void Every_design_draws_it_only_with_something_to_book_and_never_holds_an_address_of_its_own()
    {
        foreach (var design in new[] { "Modern", "Classic", "Editorial" })
        {
            var view = Read($@"src\IPRO.Web\Views\PublicWebsite\_{design}ManagedPage.cshtml");
            var at = view.IndexOf("WebsiteBlockTypes.Booking)", StringComparison.Ordinal);
            Assert.True(at > 0, design);
            var part = view.Substring(at, view.IndexOf("WebsiteBlockTypes.PollVote)", at, StringComparison.Ordinal) - at);
            Assert.Contains("if (Model.Booking != null)", part);
            Assert.Contains("href=\"@Model.Booking.Address\"", part);
            Assert.Contains("Html.PartialAsync(\"_PublicBookingBlock\", Model.Booking)", part);
            Assert.DoesNotContain("block.ButtonUrl", part);
        }
        // The place of a meeting can be a home address or a private number: it stays on the booking page.
        var kinds = Read(@"src\IPRO.Web\Views\PublicWebsite\_PublicBookingBlock.cshtml");
        Assert.Contains("@kind.Name", kinds);
        Assert.DoesNotContain("Place", kinds);
        Assert.Null(typeof(IPRO.Web.Models.BookingBlockKind).GetProperty("Place"));
    }

    [Fact]
    public void The_editor_asks_the_plan_before_adding_it_and_says_when_it_is_not_on_the_site()
    {
        var controller = Read(@"src\IPRO.Web\Controllers\WebsitePagesController.cs");
        var add = controller.Substring(controller.IndexOf("public async Task<IActionResult> AddBlock(", StringComparison.Ordinal));
        add = add.Substring(0, add.IndexOf("NewBlock(pageId, blockType, order)", StringComparison.Ordinal));
        Assert.Contains("if (blockType == WebsiteBlockTypes.Booking)", add);
        Assert.Contains("GetAccessAsync(AgentId, PackageFeatureCodes.ClientPortal)", add);

        var editor = Read(@"src\IPRO.Web\Views\WebsitePages\Edit.cshtml");
        var at = editor.IndexOf("@if (block.BlockType == IPRO.Entities.WebsiteBlockTypes.Booking)", StringComparison.Ordinal);
        Assert.True(at > 0);
        var card = editor.Substring(at, editor.IndexOf("@if (block.BlockType == IPRO.Entities.WebsiteBlockTypes.Video)", at, StringComparison.Ordinal) - at);
        Assert.Contains("@if (Model.BookingOpen)", card);
        Assert.Contains("This section is not on your website yet.", card);
        Assert.Contains("href=\"/portal/Booking\"", card);
        Assert.Contains("name=\"buttonText\"", card);
        Assert.DoesNotContain("name=\"buttonUrl\"", card);
    }

    // ---- set-up ------------------------------------------------------------------------------------

    private static WebsitePage Page(bool visible) => new()
    {
        Blocks = new List<WebsiteContentBlock> { new() { BlockType = WebsiteBlockTypes.Booking, IsVisible = visible } }
    };

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "IPRO.sln"))) dir = System.IO.Path.GetDirectoryName(dir);
        return System.IO.File.ReadAllText(System.IO.Path.Combine(dir!, relative.Replace('\\', System.IO.Path.DirectorySeparatorChar))).Replace("\r\n", "\n");
    }

    // Every feature, with or without the client portal.
    private sealed class Plan : IPackageEntitlementService
    {
        private readonly bool _portal;
        public Plan(bool portal) => _portal = portal;

        public Task<PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) => Task.FromResult(new PackageFeatureAccess
        {
            FeatureCode = featureCode,
            IsIncluded = featureCode != PackageFeatureCodes.ClientPortal || _portal
        });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(featureCode != PackageFeatureCodes.ClientPortal || _portal);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) => Task.FromResult(agentIds.ToDictionary(a => a, _ => _portal));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }
}
