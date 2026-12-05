using System.Security.Claims;
using System.Text.RegularExpressions;
using IPRO.Admin.Infrastructure;
using IPRO.Admin.Models;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Admin.Controllers;

// A5-M-STARTER (2026-08-20): SuperAdmin-only, matching the template and e-card libraries --
// content written here lands on EVERY agent's public site, which is not day-to-day support work.
[Authorize(Policy = "SuperAdmin")]
public class StarterContentController : Controller
{
    // Shared with the starter ARTICLE artwork: both are the same library of stock imagery reused
    // across every agent's provisioned site, so keeping them in one container means an image
    // uploaded for a block can be picked for an article and vice versa.
    private const string StarterImageContainer = "starter-content";

    private readonly IPRODbContext _db;
    private readonly IAdminAuditLogService _auditLog;
    private readonly IServiceProvider _services;
    public StarterContentController(IPRODbContext db, IAdminAuditLogService auditLog, IServiceProvider services)
    {
        _db = db;
        _auditLog = auditLog;
        _services = services;
    }

    private int CurrentAdminId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
    private string CurrentAdminUsername => User.Identity?.Name ?? "unknown";

    public async Task<IActionResult> Index()
    {
        var pages = await _db.WebsiteStarterPages.AsNoTracking().Include(p => p.BillingRule).Include(p => p.Blocks)
            .OrderBy(p => p.BusinessType).ThenBy(p => p.BillingRuleId).ThenBy(p => p.SortOrder).ToListAsync();
        return View(pages);
    }

    public async Task<IActionResult> Create()
    {
        ViewBag.BusinessTypes = await StarterBusinessTypes.ListAsync(_db);
        return View("Edit", new StarterPageEditViewModel
        {
            Page = new WebsiteStarterPage { BusinessType = "All", ShowInNavigation = true, IsActive = true },
            Packages = await PackagesAsync()
        });
    }

    public async Task<IActionResult> Edit(int id)
    {
        var page = await _db.WebsiteStarterPages.Include(p => p.Blocks).FirstOrDefaultAsync(p => p.Id == id);
        if (page == null) return NotFound();
        page.Blocks = page.Blocks.OrderBy(b => b.SortOrder).ToList();
        ViewBag.ImagePool = await StarterImagePoolAsync();
        ViewBag.BusinessTypes = await StarterBusinessTypes.ListAsync(_db);
        return View(new StarterPageEditViewModel
        {
            Page = page, Packages = await PackagesAsync(), StarterArticles = await StarterArticlesForAsync(page.BusinessType)
        });
    }

    // 470 (2026-09-09): the starter articles a Did You Know block on this page may show -- the
    // page's own business type plus "All", active only, in their Resources order.
    private async Task<List<WebsiteStarterArticle>> StarterArticlesForAsync(string businessType) =>
        await _db.WebsiteStarterArticles.AsNoTracking()
            .Where(a => a.IsActive && (a.BusinessType == businessType || a.BusinessType == "All"))
            .OrderBy(a => a.BusinessType == "All").ThenBy(a => a.SortOrder).ThenBy(a => a.Title)
            .ToListAsync();

    // Every image already in use anywhere in starter content -- blocks and articles both, since they
    // draw on the same library. This is what the Image URL field's picker offers, so an admin can
    // reuse existing artwork instead of hand-typing a path and hoping it resolves.
    private async Task<List<string>> StarterImagePoolAsync()
    {
        var fromBlocks = await _db.WebsiteStarterBlocks
            .Where(b => b.ImageUrl != null && b.ImageUrl != "")
            .Select(b => b.ImageUrl!)
            .ToListAsync();

        var fromArticles = await _db.WebsiteStarterArticles
            .Where(a => a.ImageUrl != null && a.ImageUrl != "")
            .Select(a => a.ImageUrl!)
            .ToListAsync();

        return fromBlocks.Concat(fromArticles)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(url => url, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Upload replaces the bare text box: the admin picks a file, it is validated and stored, and the
    // resulting URL is written straight onto the block. Previously the only way to set a block image
    // was to already know a working URL and type it in (owner report, 2026-08-15).
    [HttpPost, ValidateAntiForgeryToken]
    [RequestSizeLimit(AdminImageUpload.MaxBytes + 1024 * 1024)]
    public async Task<IActionResult> UploadBlockImage(int id, IFormFile? image)
    {
        var block = await _db.WebsiteStarterBlocks.FirstOrDefaultAsync(b => b.Id == id);
        if (block == null) return NotFound();

        var result = await AdminImageUpload.TryUploadAsync(image!, _services, StarterImageContainer, "starter");
        if (!result.Ok)
        {
            TempData["Error"] = result.Error;
            return RedirectToAction(nameof(Edit), new { id = block.WebsiteStarterPageId });
        }

        block.ImageUrl = result.Url ?? string.Empty;
        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "StarterBlockImageUpload",
            $"Uploaded image for starter block id {id} on page id {block.WebsiteStarterPageId}");
        TempData["Success"] = "Image uploaded and applied to the block.";
        return RedirectToAction(nameof(Edit), new { id = block.WebsiteStarterPageId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SavePage(int id, string businessType, int? billingRuleId, string title, string slug,
        string navigationLabel, string metaTitle, string metaDescription, bool isHomePage, bool showInNavigation, bool isActive)
    {
        businessType = string.IsNullOrWhiteSpace(businessType) ? "All" : businessType.Trim();
        title = title?.Trim() ?? string.Empty;
        slug = NormalizeSlug(string.IsNullOrWhiteSpace(slug) ? title : slug);
        if (isHomePage) slug = "home";
        if (string.IsNullOrWhiteSpace(title))
        {
            TempData["Error"] = "Page title is required.";
            return id == 0 ? RedirectToAction(nameof(Create)) : RedirectToAction(nameof(Edit), new { id });
        }
        // 683 (audit 2026-11-26, A03-12): a title with no letters a to z or numbers (and an empty Page Address box)
        // gave an empty address, which was saved: every new site got a page its menu link could not open.
        if (string.IsNullOrEmpty(slug))
        {
            TempData["Error"] = "This page would have no address: the title has no letters a to z or numbers. Type an address in the Page Address box, for example temoignages.";
            return id == 0 ? RedirectToAction(nameof(Create)) : RedirectToAction(nameof(Edit), new { id });
        }
        // 683 (audit 2026-11-26, A03-15): a value longer than its column failed the save with an error page.
        var tooLong = ContentFieldLimits.Problems(
            ("Business Type", businessType, 80), ("Page Title", title, 160), ("Page Address", slug, 120),
            ("Navigation Label (the Page Title when left empty)", string.IsNullOrWhiteSpace(navigationLabel) ? title : navigationLabel.Trim(), 100),
            ("SEO Title", metaTitle?.Trim(), 180), ("SEO Description", metaDescription?.Trim(), 320));
        if (tooLong.Count > 0)
        {
            TempData["Error"] = string.Join(" ", tooLong);
            return id == 0 ? RedirectToAction(nameof(Create)) : RedirectToAction(nameof(Edit), new { id });
        }
        // 632 L-7: a starter page is copied to every new adviser's site under this address; one that
        // iPro keeps for itself (/health, /media, /t ...) would be a page no visitor could reach.
        if (IPRO.DataAccess.ReservedPageAddresses.IsReserved(slug))
        {
            TempData["Error"] = IPRO.DataAccess.ReservedPageAddresses.Refusal(slug);
            return id == 0 ? RedirectToAction(nameof(Create)) : RedirectToAction(nameof(Edit), new { id });
        }
        if (await _db.WebsiteStarterPages.AnyAsync(p => p.Id != id && p.BusinessType == businessType && p.BillingRuleId == billingRuleId && p.Slug == slug))
        {
            TempData["Error"] = "That business type and package already has a starter page with this URL slug.";
            return id == 0 ? RedirectToAction(nameof(Create)) : RedirectToAction(nameof(Edit), new { id });
        }

        var page = id == 0 ? null : await _db.WebsiteStarterPages.FirstOrDefaultAsync(p => p.Id == id);
        if (id != 0 && page == null) return NotFound();
        if (page == null)
        {
            page = new WebsiteStarterPage { SortOrder = await _db.WebsiteStarterPages.CountAsync(p => p.BusinessType == businessType && p.BillingRuleId == billingRuleId) };
            _db.WebsiteStarterPages.Add(page);
        }
        page.BusinessType = businessType;
        page.BillingRuleId = billingRuleId;
        page.Title = title;
        page.Slug = slug;
        page.NavigationLabel = string.IsNullOrWhiteSpace(navigationLabel) ? title : navigationLabel.Trim();
        page.MetaTitle = metaTitle?.Trim() ?? string.Empty;
        page.MetaDescription = metaDescription?.Trim() ?? string.Empty;
        page.IsHomePage = isHomePage;
        page.ShowInNavigation = showInNavigation;
        page.IsActive = isActive;
        page.UpdatedAt = DateTime.UtcNow;
        if (isHomePage)
        {
            var others = await _db.WebsiteStarterPages.Where(p => p.Id != page.Id && p.BusinessType == businessType && p.BillingRuleId == billingRuleId && p.IsHomePage).ToListAsync();
            foreach (var other in others) other.IsHomePage = false;
        }
        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "StarterPageSave", $"Starter page '{page.Title}' ({businessType}) saved");
        TempData["Success"] = "Starter page saved. It will be copied to agents who have not created website pages yet.";
        return RedirectToAction(nameof(Edit), new { id = page.Id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddBlock(int pageId, string blockType)
    {
        if (!await _db.WebsiteStarterPages.AnyAsync(p => p.Id == pageId)) return NotFound();
        if (!WebsiteBlockTypes.All.Contains(blockType)) blockType = WebsiteBlockTypes.Text;
        _db.WebsiteStarterBlocks.Add(new WebsiteStarterBlock
        {
            WebsiteStarterPageId = pageId, BlockType = blockType, Heading = DefaultHeading(blockType),
            Body = blockType == WebsiteBlockTypes.Services ? "Service one\nService two\nService three" : "Add starter content here.",
            SortOrder = await _db.WebsiteStarterBlocks.CountAsync(b => b.WebsiteStarterPageId == pageId), IsVisible = true
        });
        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "StarterBlockAdd", $"Added a '{blockType}' block to starter page id {pageId}");
        TempData["Success"] = "Starter content block added.";
        return RedirectToAction(nameof(Edit), new { id = pageId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateBlock(int id, string heading, string subheading, string body,
        string imageUrl, string buttonText, string buttonUrl, bool isVisible, int[]? starterArticleIds = null, string? layoutStyle = null)
    {
        var block = await _db.WebsiteStarterBlocks.FirstOrDefaultAsync(b => b.Id == id);
        if (block == null) return NotFound();
        // 683 (audit 2026-11-26, A03-15): a value longer than its column failed the save with an error page (block).
        var tooLong = ContentFieldLimits.Problems(
            ("Heading", heading?.Trim(), 220), ("Supporting Line", subheading?.Trim(), 500), ("Button Text", buttonText?.Trim(), 100),
            ("Image", imageUrl?.Trim(), 1000), ("Button Link", buttonUrl?.Trim(), 1000));
        if (tooLong.Count > 0)
        {
            TempData["Error"] = string.Join(" ", tooLong);
            return RedirectToAction(nameof(Edit), new { id = block.WebsiteStarterPageId });
        }
        block.Heading = heading?.Trim() ?? string.Empty;
        block.Subheading = subheading?.Trim() ?? string.Empty;
        block.Body = body?.Trim() ?? string.Empty;
        // 683 (audit 2026-11-26, A03-11): an image or link that was not an absolute http(s) address was emptied and the
        // block still "saved": a library picture stored as /images/..., a mailto: or a tel: button vanished. Those are
        // kept now; a value that is still refused leaves the block's previous one in place, and the screen names it.
        var notKept = new List<string>();
        var typedImage = imageUrl?.Trim() ?? string.Empty;
        var keptImage = StarterImage(typedImage);
        if (keptImage != null) block.ImageUrl = keptImage;
        else notKept.Add($"the image \"{typedImage}\"");
        block.ButtonText = buttonText?.Trim() ?? string.Empty;
        var typedLink = buttonUrl?.Trim() ?? string.Empty;
        var keptLink = StarterLink(typedLink);
        if (keptLink != null) block.ButtonUrl = keptLink;
        else notKept.Add($"the button link \"{typedLink}\"");
        block.IsVisible = isVisible;
        if (block.BlockType == WebsiteBlockTypes.DidYouKnow)
        {
            // 470 (2026-09-09): the block names STARTER articles (this page's business type or "All",
            // active); provisioning turns them into each new agent's own articles. The order is the
            // list's order, which is the Resources order.
            var page = await _db.WebsiteStarterPages.AsNoTracking().FirstAsync(p => p.Id == block.WebsiteStarterPageId);
            var requested = (starterArticleIds ?? Array.Empty<int>()).Where(x => x > 0).Distinct().ToList();
            var allowed = requested.Count == 0
                ? new List<int>()
                : await _db.WebsiteStarterArticles
                    .Where(a => requested.Contains(a.Id) && a.IsActive && (a.BusinessType == page.BusinessType || a.BusinessType == "All"))
                    .Select(a => a.Id)
                    .ToListAsync();
            block.SettingsJson = new WebsiteStarterDidYouKnowSettings
            {
                StarterArticleIds = requested.Where(allowed.Contains).ToList(),
                LayoutStyle = layoutStyle == "grid-2x3" ? "grid-2x3" : "auto"
            }.ToJson();
        }
        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "StarterBlockUpdate", $"Updated starter block id {id} on page id {block.WebsiteStarterPageId}");
        if (notKept.Count > 0)
            TempData["Error"] = $"Starter block saved, but {string.Join(" and ", notKept)} was not kept, so the block keeps what it had. " +
                                "An image can be uploaded, chosen from the library, a picture of the site (/images/...) or a web address (https://...). " +
                                "A button link can be a page (/contact), a web address (https://...), a phone number (tel:416-555-0199) or an email (mailto:you@example.com).";
        else
            TempData["Success"] = "Starter block saved.";
        return RedirectToAction(nameof(Edit), new { id = block.WebsiteStarterPageId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteBlock(int id)
    {
        var block = await _db.WebsiteStarterBlocks.FirstOrDefaultAsync(b => b.Id == id);
        if (block == null) return NotFound();
        var pageId = block.WebsiteStarterPageId;
        _db.WebsiteStarterBlocks.Remove(block);
        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "StarterBlockDelete", $"Deleted starter block id {id} from page id {pageId}");
        return RedirectToAction(nameof(Edit), new { id = pageId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var page = await _db.WebsiteStarterPages.FirstOrDefaultAsync(p => p.Id == id);
        if (page == null) return NotFound();
        _db.WebsiteStarterPages.Remove(page);
        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "StarterPageDelete", $"Deleted starter page '{page.Title}' (id {id})");
        TempData["Success"] = "Starter page deleted. Existing agent pages were not changed.";
        return RedirectToAction(nameof(Index));
    }

    private Task<List<BillingRule>> PackagesAsync() => _db.BillingRules.AsNoTracking().OrderBy(p => p.PackageName).ToListAsync();
    private static string NormalizeSlug(string value) => Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
    private static string DefaultHeading(string type) => type switch { WebsiteBlockTypes.Hero => "Main headline", WebsiteBlockTypes.Services => "Services", WebsiteBlockTypes.CallToAction => "Ready to connect?", WebsiteBlockTypes.ContactForm => "Contact us", WebsiteBlockTypes.TestimonialForm => "Client testimonials", WebsiteBlockTypes.DidYouKnow => "Did you know?", _ => "Content heading" };

    // 683 (audit 2026-11-26, A03-11): what a starter block may keep, or null when the value is refused. A path of the
    // site follows the one rule every link of a site uses (SitePaths, 665: never "//other-site" or "/\other-site");
    // a phone number or an email follows the portal's button rule (IPRO.Web ButtonLinks, which this app cannot use).
    private static readonly Regex PhoneLink = new(@"^tel:\+?\(?[0-9][0-9 ().-]{2,30}$", RegexOptions.IgnoreCase);
    private static readonly Regex MailLink = new(@"^mailto:[^\s@<>""'()]+@[^\s@<>""'()]+\.[^\s@<>""'()]+$", RegexOptions.IgnoreCase);

    private static string? StarterImage(string value) =>
        value.Length == 0 ? string.Empty
        : value.StartsWith('/') ? (SitePaths.IsOwnPage(value) ? value : null)
        : WebAddress(value);

    private static string? StarterLink(string value)
    {
        if (value.Length == 0) return string.Empty;
        if (value.StartsWith('/')) return SitePaths.IsOwnPage(value) ? value : null;
        if (PhoneLink.IsMatch(value) || MailLink.IsMatch(value)) return value;
        return WebAddress(value);
    }

    private static string? WebAddress(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.ToString() : null;
}
