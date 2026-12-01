using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Admin.Models;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 12, group C: the owner's decisions of 2026-12-01 on the
// website builder and the packages screen.
//   W08-07 (decision 12)  "Use as home page" on another page was refused; it works now, the old home page steps
//                         aside to an address from its title, and the chosen page's own address forwards through
//                         the 553 "Old addresses" field
//   W08-09 (decision 13)  deleting a gallery section, or the page holding one, left its photos in public storage
//   A02-08 (decision 17)  renaming one of the four packages iPro ships made the next start create it again
// (The starter library, decision 18, is in TwelfthBatch683CDataTests.)
public class TwelfthBatch683CTests
{
    // ---------------------------------------------------------------- W08-07: moving the home page

    [Fact]
    public async Task Another_page_can_be_made_the_home_page_and_the_old_one_steps_aside()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await SiteAsync(db, HomeAboutContact());
        var about = await PageAsync(db, websiteId, "about");

        var controller = NewPagesController(db, agentId);
        var result = await controller.SavePage(about.Id, "About", "about", "About", "", "", null, true, true, true);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Null(controller.TempData["Error"]);
        db.ChangeTracker.Clear();
        var pages = await db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == websiteId).ToListAsync();
        // Exactly one home page, and it is the chosen one, at the home address.
        var home = Assert.Single(pages, p => p.IsHomePage);
        Assert.Equal("About", home.Title);
        Assert.Equal("home", home.Slug);
        // Its own address went onto its list of old addresses (553), so the public site forwards it.
        Assert.Equal("about", home.OldAddresses);
        // The page that was the home page is an ordinary page at an address from its title.
        var former = pages.Single(p => p.Title == "Home");
        Assert.False(former.IsHomePage);
        Assert.Equal("home-2", former.Slug);
        var said = Assert.IsType<string>(controller.TempData["Success"]);
        Assert.Contains("Your previous home page, Home, is now an ordinary page at /home-2.", said);
        Assert.Contains("This page's old address, /about, now forwards to your home page", said);
        Assert.Contains("Old addresses", said);
    }

    [Fact]
    public async Task The_chosen_pages_old_address_forwards_to_the_front_page_on_the_public_site()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (host, agentId, websiteId) = await LiveSiteAsync(db, HomeAboutContact());
        var about = await PageAsync(db, websiteId, "about");
        await NewPagesController(db, agentId).SavePage(about.Id, "About", "about", "About", "", "", null, true, true, true);
        db.ChangeTracker.Clear();

        // Through the 553 path the public site already had: permanent, to "/", with 553's lifetime.
        var moved = NewPublicController(db, host);
        var redirect = Assert.IsType<LocalRedirectResult>(await moved.Page("about"));
        Assert.True(redirect.Permanent);
        Assert.Equal("/", redirect.Url);
        Assert.Equal(PlatformAliasHosts.RedirectLifetime, moved.Response.Headers.CacheControl.ToString());

        // The old home page answers at its new address, and an address nothing has is still "not found".
        var former = NewPublicController(db, host);
        var formerView = Assert.IsType<ViewResult>(await former.Page("home-2"));
        Assert.Equal("Home", Assert.IsType<IPRO.Web.Models.PublicWebsiteViewModel>(formerView.Model).CurrentPage?.Title);
        var missing = NewPublicController(db, host);
        var notFound = Assert.IsType<ViewResult>(await missing.Page("no-such-page"));
        Assert.Equal(StatusCodes.Status404NotFound, missing.Response.StatusCode);
        Assert.True(Assert.IsType<IPRO.Web.Models.PublicWebsiteViewModel>(notFound.Model).PageNotFound);
        // Only the address itself forwards (553 compares the whole path): a longer one is "not found".
        var deeper = NewPublicController(db, host);
        Assert.IsType<ViewResult>(await deeper.Page("about/team"));
        Assert.Equal(StatusCodes.Status404NotFound, deeper.Response.StatusCode);
    }

    [Fact]
    public async Task Old_addresses_the_adviser_typed_are_kept_beside_the_one_that_is_added()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await SiteAsync(db, HomeAboutContact());
        var about = await PageAsync(db, websiteId, "about");

        await NewPagesController(db, agentId).SavePage(about.Id, "About", "about", "About", "", "", null, true, true, true,
            oldAddresses: "about-us");

        db.ChangeTracker.Clear();
        Assert.Equal("about-us\nabout", (await PageByIdAsync(db, about.Id)).OldAddresses);
    }

    [Fact]
    public async Task At_twelve_old_addresses_the_address_is_not_kept_and_the_adviser_is_told()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await SiteAsync(db, HomeAboutContact());
        var about = await PageAsync(db, websiteId, "about");
        var twelve = Enumerable.Range(1, OldAddresses.MaxEntries).Select(i => $"old-{i}").ToList();
        Assert.Equal(12, twelve.Count);

        var controller = NewPagesController(db, agentId);
        await controller.SavePage(about.Id, "About", "about", "About", "", "", null, true, true, true,
            oldAddresses: string.Join("\n", twelve));

        db.ChangeTracker.Clear();
        var saved = await PageByIdAsync(db, about.Id);
        // The move itself went through; the twelve typed addresses are all still there, none dropped to make room.
        Assert.True(saved.IsHomePage);
        Assert.Equal(twelve, OldAddresses.Parse(saved.OldAddresses));
        var said = Assert.IsType<string>(controller.TempData["Success"]);
        Assert.Contains("This page's old address, /about, could not be kept as a forward", said);
        Assert.Contains("this page already lists 12 old addresses", said);
        Assert.DoesNotContain("now forwards to your home page", said);
    }

    [Fact]
    public async Task An_address_another_page_already_lists_is_not_added_and_the_adviser_is_told_which_page()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var pages = HomeAboutContact();
        // Written straight to the table (the editor refuses it while About lives there): the first listing wins.
        pages.Single(p => p.Slug == "contact").OldAddresses = "about";
        var (agentId, websiteId) = await SiteAsync(db, pages);
        var about = await PageAsync(db, websiteId, "about");

        var controller = NewPagesController(db, agentId);
        await controller.SavePage(about.Id, "About", "about", "About", "", "", null, true, true, true);

        db.ChangeTracker.Clear();
        var saved = await PageByIdAsync(db, about.Id);
        Assert.True(saved.IsHomePage);
        Assert.Equal(string.Empty, saved.OldAddresses);
        var said = Assert.IsType<string>(controller.TempData["Success"]);
        Assert.Contains("could not be kept as a forward: it is already listed as an old address of your Contact page", said);
    }

    [Fact]
    public async Task A_page_later_given_that_address_is_shown_and_the_entry_goes_at_the_home_pages_next_save()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (host, agentId, websiteId) = await LiveSiteAsync(db, HomeAboutContact());
        var about = await PageAsync(db, websiteId, "about");
        await NewPagesController(db, agentId).SavePage(about.Id, "About", "about", "About", "", "", null, true, true, true);
        db.ChangeTracker.Clear();

        // A new page takes the address the home page gave up.
        var create = NewPagesController(db, agentId);
        Assert.IsType<RedirectToActionResult>(await create.SavePage(0, "About us", "about", "About us", "", "", null, true, true, false));
        Assert.Null(create.TempData["Error"]);
        db.ChangeTracker.Clear();

        // The page wins on the public site (553: a page that lives at the address is looked for first).
        var live = NewPublicController(db, host);
        var view = Assert.IsType<ViewResult>(await live.Page("about"));
        Assert.Equal("About us", Assert.IsType<IPRO.Web.Models.PublicWebsiteViewModel>(view.Model).CurrentPage?.Title);

        // The home page's entry is stale now; the next save of its settings drops it and says why (553).
        var again = NewPagesController(db, agentId);
        await again.SavePage(about.Id, "About", "home", "About", "", "", null, true, true, true, oldAddresses: "about");
        db.ChangeTracker.Clear();
        Assert.Equal(string.Empty, (await PageByIdAsync(db, about.Id)).OldAddresses);
        Assert.Contains("/about is where your About us page lives now", again.TempData["Warning"] as string);
    }

    [Fact]
    public async Task The_old_home_pages_address_is_made_from_its_title_and_always_fits()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        async Task<string> SlugAfterMoveAsync(string homeTitle)
        {
            var pages = HomeAboutContact();
            pages.Single(p => p.IsHomePage).Title = homeTitle;
            var (agentId, websiteId) = await SiteAsync(db, pages);
            var about = await PageAsync(db, websiteId, "about");
            await NewPagesController(db, agentId).SavePage(about.Id, "About", "about", "About", "", "", null, true, true, true);
            db.ChangeTracker.Clear();
            return await db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == websiteId && p.Title == homeTitle).Select(p => p.Slug).SingleAsync();
        }

        Assert.Equal("welcome", await SlugAfterMoveAsync("Welcome"));
        // An address iPro keeps for itself is never given to a page.
        Assert.Equal("portal-page", await SlugAfterMoveAsync("Portal"));
        // A title may be longer than an address: the address is cut, not refused by the database.
        var longTitle = string.Join(" ", Enumerable.Repeat("Long", 32));
        Assert.Equal(159, longTitle.Length);
        var longSlug = await SlugAfterMoveAsync(longTitle);
        Assert.StartsWith("long-long-long", longSlug);
        Assert.True(longSlug.Length <= 120, $"the address has {longSlug.Length} characters");
        Assert.False(longSlug.EndsWith("-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Moving_the_home_page_back_gives_each_page_its_address_and_no_page_lists_its_own()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (host, agentId, websiteId) = await LiveSiteAsync(db, HomeAboutContact());
        var home = await PageAsync(db, websiteId, "home");
        var about = await PageAsync(db, websiteId, "about");
        await NewPagesController(db, agentId).SavePage(about.Id, "About", "about", "About", "", "", null, true, true, true);
        db.ChangeTracker.Clear();

        // The first home page is chosen again (its form posts the address it has now; the home page takes "home").
        var back = NewPagesController(db, agentId);
        Assert.IsType<RedirectToActionResult>(await back.SavePage(home.Id, "Home", "home-2", "Home", "", "", null, true, true, true));
        Assert.Null(back.TempData["Error"]);
        db.ChangeTracker.Clear();

        var homeNow = await PageByIdAsync(db, home.Id);
        var aboutNow = await PageByIdAsync(db, about.Id);
        Assert.True(homeNow.IsHomePage);
        Assert.Equal("home", homeNow.Slug);
        Assert.Equal("home-2", homeNow.OldAddresses);
        Assert.False(aboutNow.IsHomePage);
        // About is back at /about (from its title) and no longer lists that address as an old one.
        Assert.Equal("about", aboutNow.Slug);
        Assert.Equal(string.Empty, aboutNow.OldAddresses);

        var forwarded = Assert.IsType<LocalRedirectResult>(await NewPublicController(db, host).Page("home-2"));
        Assert.Equal("/", forwarded.Url);
        var aboutView = Assert.IsType<ViewResult>(await NewPublicController(db, host).Page("about"));
        Assert.Equal("About", Assert.IsType<IPRO.Web.Models.PublicWebsiteViewModel>(aboutView.Model).CurrentPage?.Title);
    }

    [Fact]
    public async Task The_forward_follows_the_page_when_the_home_page_moves_on()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var pages = HomeAboutContact();
        pages.Add(new WebsitePage { Title = "What We Do", Slug = "services", NavigationLabel = "What We Do", SortOrder = 3 });
        var (host, agentId, websiteId) = await LiveSiteAsync(db, pages);
        var services = await PageAsync(db, websiteId, "services");
        var contact = await PageAsync(db, websiteId, "contact");

        await NewPagesController(db, agentId).SavePage(services.Id, "What We Do", "services", "What We Do", "", "", null, true, true, true);
        db.ChangeTracker.Clear();
        // The home page moves on to a third page; the page that was home keeps the address it lists.
        await NewPagesController(db, agentId).SavePage(contact.Id, "Contact", "contact", "Contact", "", "", null, true, true, true);
        db.ChangeTracker.Clear();

        var servicesNow = await PageByIdAsync(db, services.Id);
        Assert.False(servicesNow.IsHomePage);
        Assert.Equal("what-we-do", servicesNow.Slug);
        Assert.Equal("services", servicesNow.OldAddresses);
        var redirect = Assert.IsType<LocalRedirectResult>(await NewPublicController(db, host).Page("services"));
        Assert.True(redirect.Permanent);
        Assert.Equal("/what-we-do", redirect.Url);
        Assert.Equal("/", Assert.IsType<LocalRedirectResult>(await NewPublicController(db, host).Page("contact")).Url);
    }

    [Fact]
    public async Task A_new_page_made_the_home_page_moves_the_old_one_aside_and_forwards_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await SiteAsync(db, HomeAboutContact());

        var controller = NewPagesController(db, agentId);
        Assert.IsType<RedirectToActionResult>(await controller.SavePage(0, "Landing", "", "Landing", "", "", null, true, true, true));

        Assert.Null(controller.TempData["Error"]);
        db.ChangeTracker.Clear();
        var pages = await db.WebsitePages.AsNoTracking().Where(p => p.AgentWebsiteId == websiteId).ToListAsync();
        var home = Assert.Single(pages, p => p.IsHomePage);
        Assert.Equal("Landing", home.Title);
        Assert.Equal("home", home.Slug);
        Assert.Equal(string.Empty, home.OldAddresses);
        Assert.Equal("home-2", pages.Single(p => p.Title == "Home").Slug);
        Assert.DoesNotContain("forward", Assert.IsType<string>(controller.TempData["Success"]));
    }

    [Fact]
    public async Task The_home_page_cannot_be_deleted_until_another_page_is_home_and_then_it_can()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, websiteId) = await SiteAsync(db, HomeAboutContact());
        var home = await PageAsync(db, websiteId, "home");
        var about = await PageAsync(db, websiteId, "about");

        var refused = NewPagesController(db, agentId);
        await refused.Delete(home.Id);
        Assert.Equal("Choose another home page before deleting this one.", refused.TempData["Error"]);
        Assert.True(await db.WebsitePages.AnyAsync(p => p.Id == home.Id));

        // The step that message points at used to be refused too; it works now, and the old home page can go.
        db.ChangeTracker.Clear();
        await NewPagesController(db, agentId).SavePage(about.Id, "About", "about", "About", "", "", null, true, true, true);
        db.ChangeTracker.Clear();
        var deleted = NewPagesController(db, agentId);
        await deleted.Delete(home.Id);
        Assert.Null(deleted.TempData["Error"]);
        db.ChangeTracker.Clear();
        Assert.False(await db.WebsitePages.AnyAsync(p => p.Id == home.Id));
        Assert.Equal("Page deleted.", deleted.TempData["Success"]);
    }

    // ---------------------------------------------------------------- W08-09: deleting a gallery

    [Fact]
    public async Task Removing_a_gallery_section_deletes_its_photos_and_their_tiles()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await Gallery535Tests.SeedGalleryAsync(db);
        var blob = new Gallery535Tests.MemoryBlob();
        var files = await FillGalleryAsync(db, site.BlockId, blob);
        Assert.Equal(4, files.Count);

        var controller = NewPagesController(db, site.AgentId, blob);
        Assert.IsType<RedirectToActionResult>(await controller.DeleteBlock(site.BlockId));

        db.ChangeTracker.Clear();
        Assert.False(await db.WebsiteContentBlocks.AnyAsync(b => b.Id == site.BlockId));
        Assert.Equal(files.OrderBy(f => f, StringComparer.Ordinal), blob.Deleted.OrderBy(f => f, StringComparer.Ordinal));
        Assert.Empty(blob.Files);
        Assert.Equal("Content block removed. The gallery's photos were deleted too.", controller.TempData["Success"]);
    }

    [Fact]
    public async Task Photos_a_copy_of_the_gallery_still_shows_are_kept_until_the_copy_goes_too()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await Gallery535Tests.SeedGalleryAsync(db);
        var blob = new Gallery535Tests.MemoryBlob();
        var files = await FillGalleryAsync(db, site.BlockId, blob);

        // A duplicated page shows the same files.
        var copied = Assert.IsType<RedirectToActionResult>(await NewPagesController(db, site.AgentId, blob).Duplicate(site.PageId));
        var copyId = Assert.IsType<int>(copied.RouteValues!["id"]);
        db.ChangeTracker.Clear();

        var first = NewPagesController(db, site.AgentId, blob);
        await first.DeleteBlock(site.BlockId);
        Assert.Empty(blob.Deleted);
        Assert.Equal(4, blob.Files.Count);
        Assert.Equal("Content block removed. The gallery's photos were kept: they are still used elsewhere in your account.", first.TempData["Success"]);

        // Deleting the copy (a page that holds a gallery) takes the files with it.
        db.ChangeTracker.Clear();
        var second = NewPagesController(db, site.AgentId, blob);
        Assert.IsType<RedirectToActionResult>(await second.Delete(copyId));
        db.ChangeTracker.Clear();
        Assert.False(await db.WebsitePages.AnyAsync(p => p.Id == copyId));
        Assert.Equal(files.OrderBy(f => f, StringComparer.Ordinal), blob.Deleted.OrderBy(f => f, StringComparer.Ordinal));
        Assert.Equal("Page deleted. The gallery's photos were deleted too.", second.TempData["Success"]);
    }

    [Fact]
    public async Task Deleting_a_page_that_holds_a_gallery_deletes_its_photos()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await Gallery535Tests.SeedGalleryAsync(db);
        var blob = new Gallery535Tests.MemoryBlob();
        // The home page's own gallery (it cannot be deleted) keeps its photos.
        var homeFiles = await FillGalleryAsync(db, site.BlockId, blob, photos: 1);
        var (pageId, blockId) = await SecondGalleryPageAsync(db, site.PageId);
        var files = await FillGalleryAsync(db, blockId, blob, photos: 3);
        Assert.Equal(6, files.Count);

        var controller = NewPagesController(db, site.AgentId, blob);
        Assert.IsType<RedirectToActionResult>(await controller.Delete(pageId));

        db.ChangeTracker.Clear();
        Assert.False(await db.WebsitePages.AnyAsync(p => p.Id == pageId));
        Assert.False(await db.WebsiteContentBlocks.AnyAsync(b => b.Id == blockId));
        Assert.Equal(files.OrderBy(f => f, StringComparer.Ordinal), blob.Deleted.OrderBy(f => f, StringComparer.Ordinal));
        Assert.All(homeFiles, file => Assert.True(blob.Files.ContainsKey(file)));
        Assert.Equal("Page deleted. The gallery's photos were deleted too.", controller.TempData["Success"]);
    }

    [Fact]
    public async Task A_storage_service_that_throws_does_not_undo_the_delete_and_the_adviser_is_told()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await Gallery535Tests.SeedGalleryAsync(db);
        await FillGalleryAsync(db, site.BlockId, new Gallery535Tests.MemoryBlob());
        var storage = new ScriptedDelete { Throws = true };

        var controller = NewPagesController(db, site.AgentId, storage);
        var result = await controller.DeleteBlock(site.BlockId);

        Assert.IsType<RedirectToActionResult>(result);
        db.ChangeTracker.Clear();
        Assert.False(await db.WebsiteContentBlocks.AnyAsync(b => b.Id == site.BlockId));
        Assert.Equal(4, storage.Asked.Count);   // every file was tried; one failure did not stop the rest
        Assert.Equal("Content block removed. Some of the gallery's photos could not be deleted from storage just now; iPro support can remove them.", controller.TempData["Success"]);
    }

    [Fact]
    public async Task A_storage_service_that_answers_no_is_never_reported_as_deleted()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await Gallery535Tests.SeedGalleryAsync(db);
        var files = await FillGalleryAsync(db, site.BlockId, new Gallery535Tests.MemoryBlob());
        // The real service catches its own errors and answers false (as it does for a file that was already gone):
        // the photos may still be in public storage, so the adviser must not read that they were deleted.
        var storage = new ScriptedDelete { Throws = false };

        var controller = NewPagesController(db, site.AgentId, storage);
        Assert.IsType<RedirectToActionResult>(await controller.DeleteBlock(site.BlockId));

        db.ChangeTracker.Clear();
        Assert.False(await db.WebsiteContentBlocks.AnyAsync(b => b.Id == site.BlockId));
        Assert.Equal(files.OrderBy(f => f, StringComparer.Ordinal), storage.Asked.OrderBy(f => f, StringComparer.Ordinal));
        var said = Assert.IsType<string>(controller.TempData["Success"]);
        Assert.Equal("Content block removed. Some of the gallery's photos could not be confirmed as deleted from storage; iPro support can check them.", said);
        Assert.DoesNotContain("deleted too", said);
    }

    [Fact]
    public async Task Removing_any_other_section_deletes_no_file_and_says_what_it_always_said()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await Gallery535Tests.SeedGalleryAsync(db);
        var blob = new Gallery535Tests.MemoryBlob();
        await FillGalleryAsync(db, site.BlockId, blob);
        var text = new WebsiteContentBlock { WebsitePageId = site.PageId, BlockType = WebsiteBlockTypes.Text, Heading = "About the work", SortOrder = 1, IsVisible = true, SettingsJson = "{}" };
        db.Add(text);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = NewPagesController(db, site.AgentId, blob);
        await controller.DeleteBlock(text.Id);

        Assert.Empty(blob.Deleted);
        Assert.Equal("Content block removed.", controller.TempData["Success"]);
        Assert.True(await db.WebsiteContentBlocks.AnyAsync(b => b.Id == site.BlockId));
    }

    // Review of batch 12: a section's own picture and text were not looked at when asking "is this file still used?".

    [Fact]
    public async Task A_gallery_photo_another_section_shows_as_its_picture_is_kept_when_the_gallery_goes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await Gallery535Tests.SeedGalleryAsync(db);
        var blob = new Gallery535Tests.MemoryBlob();
        var files = await FillGalleryAsync(db, site.BlockId, blob);
        // The adviser pasted the first photo's address in as another section's picture.
        db.Add(new WebsiteContentBlock { WebsitePageId = site.PageId, BlockType = WebsiteBlockTypes.Text, Heading = "About the work", ImageUrl = files[0], SortOrder = 1, IsVisible = true, SettingsJson = "{}" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Contains(("WebsiteContentBlocks", "ImageUrl"), BlobReferences.UrlColumns);

        var controller = NewPagesController(db, site.AgentId, blob);
        await controller.DeleteBlock(site.BlockId);

        Assert.True(blob.Files.ContainsKey(files[0]), "the picture another section shows was deleted with the gallery");
        Assert.Equal(new[] { files[1], files[2], files[3] }.OrderBy(f => f, StringComparer.Ordinal), blob.Deleted.OrderBy(f => f, StringComparer.Ordinal));
        Assert.Equal("Content block removed. The gallery's photos were deleted too, except those still used elsewhere in your account.", controller.TempData["Success"]);
    }

    [Fact]
    public async Task A_gallery_photo_named_in_another_sections_text_is_kept_when_the_gallery_goes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await Gallery535Tests.SeedGalleryAsync(db);
        var blob = new Gallery535Tests.MemoryBlob();
        var files = await FillGalleryAsync(db, site.BlockId, blob);
        // The second photo's address sits in another section's text.
        db.Add(new WebsiteContentBlock { WebsitePageId = site.PageId, BlockType = WebsiteBlockTypes.Text, Heading = "About the work", Body = "Our best job so far: " + files[2], SortOrder = 1, IsVisible = true, SettingsJson = "{}" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Contains(("WebsiteContentBlocks", "Body"), BlobReferences.ContentColumns);

        var controller = NewPagesController(db, site.AgentId, blob);
        await controller.DeleteBlock(site.BlockId);

        Assert.True(blob.Files.ContainsKey(files[2]), "the picture another section's text names was deleted with the gallery");
        Assert.Equal(new[] { files[0], files[1], files[3] }.OrderBy(f => f, StringComparer.Ordinal), blob.Deleted.OrderBy(f => f, StringComparer.Ordinal));
        Assert.Equal("Content block removed. The gallery's photos were deleted too, except those still used elsewhere in your account.", controller.TempData["Success"]);
    }

    // ---------------------------------------------------------------- A02-08: the four package names

    [Fact]
    public async Task One_of_the_four_shipped_packages_cannot_be_renamed_and_the_page_says_why()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await PackageEntitlementSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        var silver = await db.BillingRules.AsNoTracking().SingleAsync(r => r.PackageName == "IPro Silver");

        foreach (var attempt in new[] { "Silver", "iPro Silver" })
        {
            db.ChangeTracker.Clear();
            var controller = Packages(db);
            var result = await controller.Edit(PackageForm(silver, attempt, silver.MonthlyPrice + 5m));

            Assert.IsType<ViewResult>(result);
            Assert.False(controller.ModelState.IsValid);
            var error = Assert.Single(controller.ModelState[nameof(PackageEditViewModel.PackageName)]!.Errors).ErrorMessage;
            Assert.Contains("The name \"IPro Silver\" cannot be changed.", error);
            Assert.Contains("the description, prices, limits and features can all be changed", error);
            Assert.Equal("IPro Silver", controller.ViewData["FixedPackageName"]);
            // Nothing was saved: not the name, and not the price posted with it.
            db.ChangeTracker.Clear();
            var stored = await db.BillingRules.AsNoTracking().SingleAsync(r => r.Id == silver.Id);
            Assert.Equal("IPro Silver", stored.PackageName);
            Assert.Equal(silver.MonthlyPrice, stored.MonthlyPrice);
        }

        // So the next start of either app finds its four packages and makes no fifth.
        db.ChangeTracker.Clear();
        await PackageEntitlementSeeder.SeedAsync(db);
        Assert.Equal(4, await db.BillingRules.CountAsync());
    }

    [Fact]
    public async Task Everything_else_about_a_shipped_package_is_saved_and_its_name_is_stored_without_spaces()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await PackageEntitlementSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        var silver = await db.BillingRules.AsNoTracking().SingleAsync(r => r.PackageName == "IPro Silver");

        var controller = Packages(db);
        var form = PackageForm(silver, "  IPro Silver ", silver.MonthlyPrice + 5m);
        form.Description = "A new description.";
        var result = Assert.IsType<RedirectToActionResult>(await controller.Edit(form));

        Assert.Equal("Index", result.ActionName);
        Assert.Equal("Package updated.", controller.TempData["Success"]);
        db.ChangeTracker.Clear();
        var stored = await db.BillingRules.AsNoTracking().SingleAsync(r => r.Id == silver.Id);
        Assert.Equal("IPro Silver", stored.PackageName);
        Assert.Equal(silver.MonthlyPrice + 5m, stored.MonthlyPrice);
        Assert.Equal("A new description.", stored.Description);
    }

    [Fact]
    public async Task A_package_the_owner_made_is_renamed_as_before_and_stored_without_spaces()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var own = new BillingRule { PackageName = "T12C Own Plan", MonthlyPrice = 25m, AnnualPrice = 250m, IsActive = true };
        db.Add(own);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = Packages(db);
        var result = Assert.IsType<RedirectToActionResult>(await controller.Edit(PackageForm(own, "  T12C Renamed Plan ", 25m)));

        Assert.Equal("Index", result.ActionName);
        db.ChangeTracker.Clear();
        Assert.Equal("T12C Renamed Plan", (await db.BillingRules.AsNoTracking().SingleAsync(r => r.Id == own.Id)).PackageName);

        // And a new package made on the screen is stored without the spaces typed around its name.
        db.ChangeTracker.Clear();
        var create = Packages(db);
        Assert.IsType<RedirectToActionResult>(await create.Create(new PackageEditViewModel { PackageName = " T12C Made Here  ", MonthlyPrice = 30m, AnnualPrice = 300m, IsActive = true }));
        db.ChangeTracker.Clear();
        Assert.Equal(1, (await db.BillingRules.AsNoTracking().Select(r => r.PackageName).ToListAsync()).Count(name => name == "T12C Made Here"));
    }

    // Review of batch 12: a shipped package whose row holds other capitals must not be locked out of every save.
    [Fact]
    public async Task A_shipped_package_stored_with_other_capitals_can_still_be_saved_and_can_be_put_right()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await PackageEntitlementSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        var silver = await db.BillingRules.AsNoTracking().SingleAsync(r => r.PackageName == "IPro Silver");
        // The row as a database could hold it from before the rule: the same package, other capitals.
        await db.BillingRules.Where(r => r.Id == silver.Id).ExecuteUpdateAsync(u => u.SetProperty(r => r.PackageName, "iPro Silver"));
        db.ChangeTracker.Clear();
        async Task<BillingRule> StoredAsync()
        {
            db.ChangeTracker.Clear();
            return await db.BillingRules.AsNoTracking().SingleAsync(r => r.Id == silver.Id);
        }

        // The name left as the page shows it: the new price is saved and the name is untouched.
        var priced = Packages(db);
        var saved = Assert.IsType<RedirectToActionResult>(await priced.Edit(PackageForm(silver, "iPro Silver", silver.MonthlyPrice + 5m)));
        Assert.Equal("Index", saved.ActionName);
        Assert.True(priced.ModelState.IsValid);
        var afterPrice = await StoredAsync();
        Assert.Equal("iPro Silver", afterPrice.PackageName);
        Assert.Equal(silver.MonthlyPrice + 5m, afterPrice.MonthlyPrice);

        // Any other name is still a rename, and is refused; the message names both spellings.
        var renamed = Packages(db);
        Assert.IsType<ViewResult>(await renamed.Edit(PackageForm(silver, "Silver", silver.MonthlyPrice + 9m)));
        var error = Assert.Single(renamed.ModelState[nameof(PackageEditViewModel.PackageName)]!.Errors).ErrorMessage;
        Assert.Contains("The name \"IPro Silver\" cannot be changed.", error);
        Assert.Contains("Leave the name as it is (iPro Silver), or put it right as IPro Silver", error);
        var afterRefusal = await StoredAsync();
        Assert.Equal("iPro Silver", afterRefusal.PackageName);
        Assert.Equal(silver.MonthlyPrice + 5m, afterRefusal.MonthlyPrice);

        // And it can be put right as the shipped spelling.
        var corrected = Packages(db);
        Assert.IsType<RedirectToActionResult>(await corrected.Edit(PackageForm(silver, "IPro Silver", silver.MonthlyPrice + 5m)));
        Assert.Equal("IPro Silver", (await StoredAsync()).PackageName);
    }

    [Fact]
    public async Task The_fixed_names_are_the_ones_the_start_up_step_makes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await PackageEntitlementSeeder.SeedAsync(db);

        var made = (await db.BillingRules.AsNoTracking().Select(r => r.PackageName).ToListAsync()).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "Broker Package", "IPro Gold", "IPro Platinum", "IPro Silver" }, made);
        Assert.Equal(made, PackageEntitlementSeeder.ShippedPackageNames.OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    // ---------------------------------------------------------------- helpers

    private const string Target = "ipro-prod-web.azurewebsites.net";

    private static List<WebsitePage> HomeAboutContact() => new()
    {
        new WebsitePage { Title = "Home", Slug = "home", NavigationLabel = "Home", IsHomePage = true, SortOrder = 0 },
        new WebsitePage { Title = "About", Slug = "about", NavigationLabel = "About", SortOrder = 1 },
        new WebsitePage { Title = "Contact", Slug = "contact", NavigationLabel = "Contact", SortOrder = 2 },
    };

    private static Task<WebsitePage> PageAsync(IPRODbContext db, int websiteId, string slug) =>
        db.WebsitePages.AsNoTracking().SingleAsync(p => p.AgentWebsiteId == websiteId && p.Slug == slug);

    private static Task<WebsitePage> PageByIdAsync(IPRODbContext db, int pageId) =>
        db.WebsitePages.AsNoTracking().SingleAsync(p => p.Id == pageId);

    // An adviser with a paid plan and a published website holding these pages (ShortAddress553Tests' set-up).
    private static async Task<(int AgentId, int WebsiteId)> SiteAsync(IPRODbContext db, List<WebsitePage> pages, string? host = null)
    {
        var rule = new BillingRule { PackageName = ($"T12C-{Guid.NewGuid():N}")[..20], MonthlyPrice = 60m, AnnualPrice = 600m };
        var template = new WebsiteTemplate { Name = "Modern", TemplateKey = ($"t12c-{Guid.NewGuid():N}")[..16], BusinessType = "All" };
        db.AddRange(rule, template);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t12c-{Guid.NewGuid():N}")[..20], Email = ($"t12c-{Guid.NewGuid():N}")[..14] + "@example.test",
            FirstName = "Lena", LastName = "Baker", CompanyName = "Baker Advisory",
            DomainName = ($"t12c-{Guid.NewGuid():N}")[..24], Country = "Canada", Province = "Ontario",
            PackageId = rule.Id, TrialEndsAt = null,
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.Add(new IPRO.Entities.Billing
        {
            AgentUserId = agent.Id, BillingRuleId = rule.Id, Amount = 60m, Status = BillingStatus.Active,
            Period = BillingPeriod.Monthly, StartDate = DateTime.UtcNow.AddDays(-40), NextBillingDate = DateTime.UtcNow.AddDays(20),
        });
        var website = new AgentWebsite
        {
            AgentUserId = agent.Id, TemplateId = template.Id, IsPublished = true,
            CustomDomain = host ?? ($"t12c-{Guid.NewGuid():N}")[..14] + ".example.test"
        };
        db.Add(website);
        await db.SaveChangesAsync();
        foreach (var page in pages)
        {
            page.AgentWebsiteId = website.Id;
            page.IsPublished = true;
            db.Add(page);
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (agent.Id, website.Id);
    }

    // The same site, answering on its own proven domain, so the public controller serves it.
    private static async Task<(string Host, int AgentId, int WebsiteId)> LiveSiteAsync(IPRODbContext db, List<WebsitePage> pages)
    {
        var host = ($"www.live12c-{Guid.NewGuid():N}")[..24] + ".example.test";
        var (agentId, websiteId) = await SiteAsync(db, pages, host);
        // 592: a custom domain is served through its proven domain row, not the website's own field.
        db.Add(new AgentDomain
        {
            AgentUserId = agentId, AgentWebsiteId = websiteId, DomainName = host, WwwDomain = host, RootDomain = host[4..],
            DnsTarget = Target, IsPrimary = true, OwnershipVerifiedAt = DateTime.UtcNow,
            DnsStatus = AgentDomainStatus.Bound, AzureBindingStatus = AgentDomainStatus.Bound, SslStatus = AgentDomainStatus.Bound,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (host, agentId, websiteId);
    }

    private static PublicWebsiteController NewPublicController(IPRODbContext db, string host)
    {
        var controller = new PublicWebsiteController(
            db, new PackageEntitlementService(new UnitOfWork(db), db), new NullEmail(),
            NullLogger<PublicWebsiteController>.Instance, new ConfigurationBuilder().Build(),
            DataProtectionProvider.Create($"t12c-{Guid.NewGuid():N}"), new NullBlob(),
            new MemoryCache(new MemoryCacheOptions()), new NullConsent());
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString(host);
        context.Request.Headers.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(context, new NullTempData());
        return controller;
    }

    private static WebsitePagesController NewPagesController(IPRODbContext db, int agentId, IBlobStorageService? blob = null)
    {
        var controller = new WebsitePagesController(db, new PackageEntitlementService(new UnitOfWork(db), db), blob ?? new NullBlob());
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(context, new NullTempData());
        return controller;
    }

    // Photos in a gallery as an upload leaves them: a full view and a tile each, named in the section's settings.
    // Returns every stored file's address.
    private static async Task<List<string>> FillGalleryAsync(IPRODbContext db, int blockId, Gallery535Tests.MemoryBlob blob, int photos = 2)
    {
        var settings = new WebsiteGallerySettings();
        var files = new List<string>();
        for (var i = 1; i <= photos; i++)
        {
            var full = blob.Put("website-gallery", $"photo{i}.jpg", new byte[] { 1, 2, 3 }, "image/jpeg");
            var tile = blob.Put("website-gallery", $"photo{i}-tile.jpg", new byte[] { 1 }, "image/jpeg");
            settings.Images.Add(new WebsiteGalleryImage { Url = full, ThumbUrl = tile, Width = 1600, Height = 1067, FileSizeBytes = 4 });
            files.Add(full);
            files.Add(tile);
        }
        var json = settings.ToJson();
        await db.WebsiteContentBlocks.Where(b => b.Id == blockId).ExecuteUpdateAsync(u => u.SetProperty(b => b.SettingsJson, json));
        db.ChangeTracker.Clear();
        return files;
    }

    // A second page of the same site, not the home page, holding an empty gallery.
    private static async Task<(int PageId, int BlockId)> SecondGalleryPageAsync(IPRODbContext db, int firstPageId)
    {
        var websiteId = await db.WebsitePages.AsNoTracking().Where(p => p.Id == firstPageId).Select(p => p.AgentWebsiteId).SingleAsync();
        var page = new WebsitePage { AgentWebsiteId = websiteId, Title = "Portfolio", Slug = "portfolio", NavigationLabel = "Portfolio", IsPublished = true, SortOrder = 1 };
        db.Add(page);
        await db.SaveChangesAsync();
        var block = new WebsiteContentBlock { WebsitePageId = page.Id, BlockType = WebsiteBlockTypes.Gallery, Heading = "Portfolio", SortOrder = 0, IsVisible = true, SettingsJson = "{}" };
        db.Add(block);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (page.Id, block.Id);
    }

    private static PackagesController Packages(IPRODbContext db) =>
        Lock583.Prepare(new PackagesController(new UnitOfWork(db), null!, new AdminAuditLogService(new UnitOfWork(db))),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", "SuperAdmin")));

    // The Edit form as the page posts it for this package, with another name and monthly price.
    private static PackageEditViewModel PackageForm(BillingRule rule, string name, decimal monthly) => new()
    {
        Id = rule.Id, PackageName = name, Description = rule.Description, MonthlyPrice = monthly,
        AnnualPrice = rule.AnnualPrice, SetupFee = rule.SetupFee, MaxClients = rule.MaxClients, IsActive = true
    };

    // A storage service whose delete either throws or answers false; it remembers what it was asked to delete.
    private sealed class ScriptedDelete : IBlobStorageService
    {
        public bool Throws { get; init; }
        public List<string> Asked { get; } = new();

        public Task<bool> DeleteAsync(string blobUrl)
        {
            Asked.Add(blobUrl);
            if (Throws) throw new InvalidOperationException("storage is not answering");
            return Task.FromResult(false);
        }

        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) => Task.FromResult("https://blob.example.test/x");
        public Task<Stream?> DownloadAsync(string blobUrl) => Task.FromResult<Stream?>(null);
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://blob.example.test/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    private sealed class NullEmail : IPRO.Email.IEmailService
    {
        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) => Task.FromResult(true);
        public Task<IPRO.Email.EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) => Task.FromResult(IPRO.Email.EmailSendResult.Sent());
        public Task<bool> SendBulkAsync(IEnumerable<IPRO.Email.EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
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

    private sealed class NullConsent : IEmailConsentService
    {
        public bool IsSuppressed(Client client, EmailChannel channel, bool designSurvivesOptOut = false) => false;
        public Task<SuppressionResult> SuppressAllAsync(Client client, string source) => throw new NotSupportedException();
        public Task ResubscribeAsync(Client client) => throw new NotSupportedException();
        public bool LiftBounceSuppression(Client client) => throw new NotSupportedException();
        public Task<int> CancelSuppressedDripEnrollmentsAsync(int batchLimit = 500) => Task.FromResult(0);
        public Task<string> GetOrCreateTokenAsync(Client client) => Task.FromResult("tok");
        public string BuildPreferencesUrl(string token) => $"https://example.test/prefs/{token}";
    }

    private sealed class NullTempData : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
