using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 811 (2026-12-29), the door between My Website and the builder, after an independent read of it:
//  - "has the website changed since the builder work was started" is read by what each page SAYS, so a page or a
//    section deleted or moved in the page editor counts (a publish from the stale copy brought the page back), and a
//    change a package never carries (hidden from the menu, search title) does not;
//  - "Put my previous site back" sets the design back only when that publish changed it;
//  - decision 86: one setting gives the builder to everyone who has no switch of their own.
public class Door811Tests
{
    private static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray()));
    }

    private static Task<List<WebsitePage>> PagesAsync(IPRODbContext db, int websiteId) =>
        db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == websiteId).Include(p => p.Blocks).OrderBy(p => p.SortOrder).ThenBy(p => p.Title).ToListAsync();

    // A site with three pages of two sections each, and the builder's record of it as it stands.
    private static async Task<(int AgentId, int WebsiteId, WebsiteBuilderHandover Draft)> SiteWithDraftAsync(IPRODbContext db)
    {
        var (agentId, websiteId) = await Batch21WebsiteTests.AdviserAsync(db);
        db.WebsitePages.RemoveRange(await db.WebsitePages.Where(p => p.AgentWebsiteId == websiteId).ToListAsync());
        await db.SaveChangesAsync();
        var made = DateTime.UtcNow.AddDays(-3);
        var order = 0;
        foreach (var (title, slug, home) in new[] { ("Home", "home", true), ("Services", "services", false), ("Contact", "contact", false) })
        {
            db.WebsitePages.Add(new WebsitePage
            {
                AgentWebsiteId = websiteId, Title = title, Slug = slug, NavigationLabel = title, IsHomePage = home, SortOrder = order++,
                CreatedAt = made, UpdatedAt = made,
                Blocks = new List<WebsiteContentBlock>
                {
                    new() { BlockType = WebsiteBlockTypes.Hero, Heading = title + " banner", SortOrder = 0, IsVisible = true, CreatedAt = made, UpdatedAt = made },
                    new() { BlockType = WebsiteBlockTypes.Text, Heading = title + " words", Body = "As it was.", SortOrder = 1, IsVisible = true, CreatedAt = made, UpdatedAt = made }
                }
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var pages = await PagesAsync(db, websiteId);
        var prints = SiteFingerprint.OfPages(pages);
        var started = DateTime.UtcNow.AddHours(-2);
        var draft = new WebsiteBuilderHandover
        {
            AgentUserId = agentId, AgentWebsiteId = websiteId, HandoverId = "h_811811811811811a", IssuedAt = started,
            IssuedBy = BuilderBeta.CustomerIssuer, SessionExpiresAt = started.AddHours(1), LogoUrl = string.Empty,
            PagesJson = JsonSerializer.Serialize(pages.Select(p => new HandoverPage(p.Id, p.Slug, prints[p.Id])).ToList())
        };
        db.WebsiteBuilderHandovers.Add(draft);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (agentId, websiteId, draft);
    }

    private static async Task<string[]> ChangedAsync(IPRODbContext db, int websiteId, WebsiteBuilderHandover draft)
    {
        db.ChangeTracker.Clear();
        var site = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId);
        return (await BuilderBeta.ChangedSinceDraftAsync(db, site, draft)).ToArray();
    }

    [Fact]
    public async Task A_page_or_a_section_deleted_or_moved_in_the_page_editor_counts_as_a_change_and_what_a_package_never_carries_does_not()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (_, websiteId, draft) = await SiteWithDraftAsync(db);
        Assert.Empty(await ChangedAsync(db, websiteId, draft));

        // What a package never carries: hidden from the menu, the search title and description, unpublished. No time
        // stamp is looked at any more, so a stamp alone is no change either.
        var contact = await db.WebsitePages.SingleAsync(p => p.AgentWebsiteId == websiteId && p.Slug == "contact");
        contact.ShowInNavigation = false;
        contact.MetaTitle = "Call us";
        contact.MetaDescription = "How to reach us.";
        contact.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Assert.Empty(await ChangedAsync(db, websiteId, draft));

        // A section moved: the page editor stamps nothing (the two sections of Home change places, times untouched).
        var home = await db.WebsitePages.Include(p => p.Blocks).SingleAsync(p => p.AgentWebsiteId == websiteId && p.IsHomePage);
        foreach (var block in home.Blocks) block.SortOrder = 1 - block.SortOrder;
        await db.SaveChangesAsync();
        Assert.Equal(new[] { "Home" }, await ChangedAsync(db, websiteId, draft));

        // A section deleted: nothing is stamped either.
        var words = await db.WebsiteContentBlocks.SingleAsync(b => b.Heading == "Contact words" && b.WebsitePageId == contact.Id);
        db.WebsiteContentBlocks.Remove(words);
        await db.SaveChangesAsync();
        Assert.Equal(new[] { "Home", "Contact" }, await ChangedAsync(db, websiteId, draft));

        // A page deleted (the review's case: the builder's older copy still had it, and a publish brought it back).
        db.WebsitePages.Remove(await db.WebsitePages.SingleAsync(p => p.AgentWebsiteId == websiteId && p.Slug == "services"));
        await db.SaveChangesAsync();
        Assert.Equal(new[] { "Home", "Contact", "a page you deleted" }, await ChangedAsync(db, websiteId, draft));

        // A page made since.
        db.WebsitePages.Add(new WebsitePage { AgentWebsiteId = websiteId, Title = "Prices", Slug = "prices", NavigationLabel = "Prices", SortOrder = 9 });
        await db.SaveChangesAsync();
        Assert.Equal(new[] { "Home", "Contact", "Prices", "a page you deleted" }, await ChangedAsync(db, websiteId, draft));

        // The logo, as before.
        (await db.AgentWebsites.SingleAsync(w => w.Id == websiteId)).LogoUrl = "https://blob.example.test/agent-logos/new.png";
        await db.SaveChangesAsync();
        Assert.Equal("your logo", (await ChangedAsync(db, websiteId, draft))[0]);
    }

    [Fact]
    public async Task After_a_put_back_wrote_the_pages_again_under_new_rows_an_unchanged_site_still_reads_as_unchanged()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (_, websiteId, draft) = await SiteWithDraftAsync(db);

        // The same pages, saying the same, as new rows (what "Put my previous site back" leaves).
        var old = await db.WebsitePages.Include(p => p.Blocks).Where(p => p.AgentWebsiteId == websiteId).ToListAsync();
        foreach (var page in old)
        {
            db.WebsitePages.Add(new WebsitePage
            {
                AgentWebsiteId = websiteId, Title = page.Title, Slug = page.Slug, NavigationLabel = page.NavigationLabel, IsHomePage = page.IsHomePage,
                SortOrder = page.SortOrder, CreatedAt = page.CreatedAt, UpdatedAt = DateTime.UtcNow,
                Blocks = page.Blocks.Select(b => new WebsiteContentBlock
                {
                    BlockType = b.BlockType, Heading = b.Heading, Body = b.Body, SortOrder = b.SortOrder, IsVisible = b.IsVisible, CreatedAt = b.CreatedAt, UpdatedAt = DateTime.UtcNow
                }).ToList()
            });
        }
        db.WebsitePages.RemoveRange(old);
        await db.SaveChangesAsync();
        Assert.Empty(await ChangedAsync(db, websiteId, draft));
    }

    // "Put my previous site back": the copy says whether the publish it was made for changed the design.
    [Theory]
    [InlineData(false, false)]   // a pages-only publish (the normal case since 810): a design chosen since stays, whole
    [InlineData(true, true)]     // a publish that changed the design: the design and its colours go back together
    [InlineData(null, true)]     // a copy made before 811 does not say: put back as it always was
    public async Task Putting_the_previous_site_back_sets_the_design_back_only_when_that_publish_changed_it(bool? designChanged, bool goesBack)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId, _) = await SiteWithDraftAsync(db);
        var site = await db.AgentWebsites.SingleAsync(w => w.Id == websiteId);
        var before = site.TemplateId;
        site.ThemeColor = "#112233";
        await db.SaveChangesAsync();

        // The copy kept when the changes went on.
        var rows = await db.WebsitePages.Where(p => p.AgentWebsiteId == websiteId).Include(p => p.Blocks).ToListAsync();
        var copy = SiteSnapshot.Capture(site, rows);
        copy.DesignChanged = designChanged;
        if (designChanged == true) copy.Look = SiteSnapshot.LookSnapshot.Of(site);
        var import = new WebsiteBuilderImport
        {
            AgentUserId = agentId, AgentWebsiteId = websiteId, Status = WebsiteBuilderImportStatus.Applied, Source = WebsiteBuilderImportSources.Customer,
            FileName = "package.zip", PackageSha256 = new string('a', 64), TemplateName = "Mine", Theme = "modern", PageCount = 3, BlockCount = 6,
            TemplateJson = "{}", AssetMapJson = "{}", UploadedBy = "the customer", CreatedAt = DateTime.UtcNow.AddHours(-1), AppliedAt = DateTime.UtcNow.AddHours(-1),
            AppliedBy = "the customer", SnapshotJson = copy.ToJson()
        };
        db.WebsiteBuilderImports.Add(import);

        // Since then the adviser chose another design on My Website, with its own colour.
        var other = new WebsiteTemplate { Name = "Another", TemplateKey = ("d811-" + Guid.NewGuid().ToString("N"))[..16], BusinessType = "All", IsActive = true };
        db.WebsiteTemplates.Add(other);
        await db.SaveChangesAsync();
        site.TemplateId = other.Id;
        site.ThemeColor = "#c2410c";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await BuilderImportService.RestoreAsync(db, await db.WebsiteBuilderImports.SingleAsync(i => i.Id == import.Id));
        Assert.True(result.Ok, string.Join(" ", result.Problems));
        db.ChangeTracker.Clear();
        var after = await db.AgentWebsites.AsNoTracking().SingleAsync(w => w.Id == websiteId);
        Assert.Equal(goesBack ? before : other.Id, after.TemplateId);
        // Never the older design wearing the newer colour: the colour goes back with the design, or both stay.
        if (designChanged == true) Assert.Equal("#112233", after.ThemeColor);
        if (designChanged == false) Assert.Equal("#c2410c", after.ThemeColor);
    }

    [Fact]
    public void A_publish_records_whether_it_changed_the_design_and_the_card_says_what_goes_back()
    {
        var service = Read("src", "IPRO.Business", "SiteImport", "BuilderImportService.cs");
        Assert.Contains("before.DesignChanged = chosen != null || (templateId.HasValue && templateId.Value != site.TemplateId);", service);
        Assert.Contains("if (before.DesignChanged == true) before.Look = SiteSnapshot.LookSnapshot.Of(site);", service);
        Assert.Contains("if (snapshot.DesignChanged != false)", service);

        var card = Read("src", "IPRO.Web", "Views", "Website", "_BuilderBetaCard.cshtml");
        // The card promises the design only when the kept copy says it goes back (BuilderBeta.State.PutBackDesign).
        Assert.Contains("@(state.PutBackDesign ? \"its pages, its logo and its design.\" : \"its pages and its logo. A design you have chosen since stays.\")", card);
        Assert.Contains("putBackDesign = copy is { StartedAgain: null } && copy.DesignChanged != false;", Read("src", "IPRO.Business", "SiteImport", "BuilderBeta.cs"));
        // What waits for publishing was made from an older copy: the card says so.
        Assert.Contains("@if (waiting != null && Model.ChangedSinceDraft.Count > 0)", card);
        Assert.Contains("data-waiting-older", card);
        Assert.Contains("press Start over from my website as it is now: what you sent is then withdrawn.", card);
    }

    // ---------------------------------------------------------------- decision 86: the builder for everyone

    [Fact]
    public async Task One_setting_gives_the_builder_to_everyone_who_has_no_switch_of_their_own()
    {
        Assert.True(BuilderBeta.ForEveryone("true"));
        Assert.True(BuilderBeta.ForEveryone(" True "));
        Assert.False(BuilderBeta.ForEveryone(null));
        Assert.False(BuilderBeta.ForEveryone(""));
        Assert.False(BuilderBeta.ForEveryone("false"));
        Assert.False(BuilderBeta.ForEveryone("yes"));
        Assert.Equal("Builder:ForEveryone", BuilderBeta.ForEveryoneSetting);

        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (newcomer, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (switchedOff, _) = await Batch21WebsiteTests.AdviserAsync(db);
        var (staffReviewed, _) = await Batch21WebsiteTests.AdviserAsync(db);
        await BuilderBeta.SetAsync(db, switchedOff, enabled: false, adviserPublishes: false, changedBy: "an admin");
        await BuilderBeta.SetAsync(db, staffReviewed, enabled: true, adviserPublishes: false, changedBy: "an admin");
        db.ChangeTracker.Clear();
        Assert.False(await BuilderBeta.IsOnAsync(db, newcomer));

        // One adviser (a new account, at sign-up): given once.
        Assert.True(await BuilderBeta.GiveAsync(db, newcomer));
        Assert.False(await BuilderBeta.GiveAsync(db, newcomer));
        db.ChangeTracker.Clear();
        var row = await db.AgentBuilderBetas.AsNoTracking().SingleAsync(b => b.AgentUserId == newcomer);
        Assert.True(row.Enabled);
        Assert.True(row.AdviserPublishes);   // with everyone in, each adviser publishes what they send; the put-back stays
        Assert.Equal(BuilderBeta.ForEveryoneBy, row.ChangedBy);
        Assert.StartsWith("t_", row.Tenant);
        Assert.Equal(34, row.Tenant.Length);
        Assert.True(await BuilderBeta.IsOnAsync(db, newcomer));

        // Everyone else (the housekeeping job): only those with a website and no row. A SuperAdmin's own switch stands.
        var (later, _) = await Batch21WebsiteTests.AdviserAsync(db);
        db.ChangeTracker.Clear();
        Assert.Equal(1, await BuilderBeta.GiveToEveryoneAsync(db));
        Assert.Equal(0, await BuilderBeta.GiveToEveryoneAsync(db));
        db.ChangeTracker.Clear();
        Assert.True(await BuilderBeta.IsOnAsync(db, later));
        Assert.False(await BuilderBeta.IsOnAsync(db, switchedOff));
        var reviewed = await db.AgentBuilderBetas.AsNoTracking().SingleAsync(b => b.AgentUserId == staffReviewed);
        Assert.True(reviewed.Enabled);
        Assert.False(reviewed.AdviserPublishes);
        Assert.Equal("an admin", reviewed.ChangedBy);

        // Where it is asked: at sign-up and in the ten-minute job, and only while the setting says "true".
        var job = Read("src", "IPRO.Scheduler", "BuilderBetaJob.cs");
        Assert.Contains("if (BuilderBeta.ForEveryone(_configuration[BuilderBeta.ForEveryoneSetting]))", job);
        Assert.Contains("await BuilderBeta.GiveToEveryoneAsync(_db);", job);
        var signUp = Read("src", "IPRO.Web", "Controllers", "AccountController.cs");
        Assert.Contains("if (IPRO.Business.SiteImport.BuilderBeta.ForEveryone(_configuration[IPRO.Business.SiteImport.BuilderBeta.ForEveryoneSetting]))", signUp);
        // Off unless a server says otherwise: no settings file of the repository turns it on.
        foreach (var file in new[] { "appsettings.json", "appsettings.Production.json", "appsettings.Staging.json" })
        {
            var path = Path.Combine("src", "IPRO.Web", file);
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IPRO.sln"))) dir = dir.Parent;
            var full = Path.Combine(dir!.FullName, path);
            if (File.Exists(full)) Assert.DoesNotContain("ForEveryone", File.ReadAllText(full));
        }
    }
}
