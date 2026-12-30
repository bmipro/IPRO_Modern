using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// "Resources" is not a new navigation mechanism -- it is a real WebsitePage (parent) with one real
// child WebsitePage per starter article (or per Category, see below), using the same
// ParentPageId/ChildPages two-level dropdown _PublicNavigation.cshtml already renders for any page.
// Each ArticleContent block points at a real, per-agent Article row rather than a plain
// starter-block copy (the way EnsureStarterPagesAsync works for Home/About/etc.), because the whole
// point of these being Articles is that the same content can also be sent as a newsletter later --
// that only works against a real Article.
// 584 (2026-10-16): moved here from IPRO.Web, unchanged, so SuperAdmin's "Start the website again"
// (IPRO.Admin) builds Resources with the very code sign-up uses.
public static class WebsiteStarterResourcesHelper
{
    private const string ResourcesSlug = "resources";

    public static async Task EnsureResourcesAsync(IPRODbContext db, AgentWebsite website, int agentId)
    {
        // Deliberately not gated on "agent has zero pages" like EnsureStarterPagesAsync -- Resources
        // is new, additive content that should backfill onto agents who already have real pages too,
        // not just brand-new signups.
        // 683 (audit 2026-11-26, W12-04): built ONCE. The only guard was "a page at /resources exists", and
        // this runs on every Website Pages and Menu visit and at every publish: an adviser who deleted
        // Resources, or moved it to /insights, got it straight back, published and in the menu, with a second
        // copy of every article page at "-2" addresses. AgentWebsites.ResourcesProvisionedAt records the
        // first build; a website that already has the page is marked here (and at start-up).
        if (await db.AgentWebsites.Where(w => w.Id == website.Id).Select(w => w.ResourcesProvisionedAt).FirstOrDefaultAsync() != null) return;

        // 683 (audit 2026-11-26, D02-14): all of it or none of it, one request at a time, as the starter pages are
        // (WebsiteStarterPagesHelper). The articles were saved before the pages: a page save that failed left the
        // articles behind, and two visits that overlapped each built the tree. The website's row is held, and what
        // was looked at above is looked at again once the hold is given.
        await using var ownTransaction = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync() : null;
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentWebsites` WHERE `Id` = {website.Id} FOR UPDATE");
        if (await db.AgentWebsites.Where(w => w.Id == website.Id).Select(w => w.ResourcesProvisionedAt).FirstOrDefaultAsync() != null) return;
        if (await db.WebsitePages.AnyAsync(p => p.AgentWebsiteId == website.Id && p.Slug == ResourcesSlug))
        {
            await MarkProvisionedAsync(db, website.Id);
            if (ownTransaction != null) await ownTransaction.CommitAsync();
            return;
        }

        var agent = await db.AgentUsers.AsNoTracking().FirstAsync(a => a.Id == agentId);
        // 816: an account with a starter pack gets the pack's articles under "Tips", and no calculators (the
        // catalogue's are money calculators).
        var starterType = await StarterPacks.StarterTypeAsync(db, agent);
        var isPack = StarterPacks.IsPack(starterType);
        var selected = await SelectArticlesAsync(db, starterType);
        var calculatorEntries = isPack ? Array.Empty<VerticalCalculatorCatalog.CalculatorEntry>() : VerticalCalculatorCatalog.ForBusinessType(agent.BusinessType);
        // Calculators come from a code-level catalog, so Resources is worth building even for a
        // vertical that has no starter articles yet.
        if (selected.Count == 0 && calculatorEntries.Count == 0) return;

        // Phase 1: create the real Articles first. ArticleContent's SettingsJson needs each
        // article's real, database-assigned Id, which does not exist until after a SaveChanges --
        // it cannot be embedded into the block's JSON in the same pass that creates the Article.
        //
        // An article the agent already has under the same title is reused rather than duplicated, so
        // rebuilding the Resources tree (SuperAdmin's Rebuild Resources action) doesn't leave a
        // second copy of every article behind -- and doesn't discard edits made to the first copy.
        var starterTitles = selected.Select(starter => starter.Title).ToList();
        var reusable = await db.Articles
            .Where(a => a.AgentUserId == agentId && starterTitles.Contains(a.Title))
            .ToListAsync();

        var articles = new List<Article>();
        foreach (var starter in selected)
        {
            var existing = reusable.FirstOrDefault(a => a.Title == starter.Title);
            if (existing != null)
            {
                articles.Add(existing);
                continue;
            }

            var created = new Article
            {
                AgentUserId = agentId,
                Title = starter.Title,
                Summary = starter.Summary,
                Content = starter.Content,
                ImageUrl = starter.ImageUrl,
                IsPublished = true,
                PublishedAt = DateTime.UtcNow
            };
            db.Articles.Add(created);
            articles.Add(created);
        }
        await db.SaveChangesAsync();

        // Phase 2: the Resources page tree, now that every article above has a real Id to point at.
        var existingSlugs = (await db.WebsitePages
                .Where(p => p.AgentWebsiteId == website.Id)
                .Select(p => p.Slug)
                .ToListAsync())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nextOrder = await db.WebsitePages.CountAsync(p => p.AgentWebsiteId == website.Id);

        var resourcesPage = new WebsitePage
        {
            AgentWebsiteId = website.Id,
            Title = isPack ? PackTitle : "Resources",
            Slug = ResourcesSlug,
            NavigationLabel = isPack ? PackTitle : "Resources",
            MetaTitle = isPack ? PackTitle : "Resources",
            MetaDescription = isPack ? "Short, practical articles." : "Helpful articles and resources.",
            ShowInNavigation = true,
            IsPublished = true,
            SortOrder = isPack ? PackSortOrder : nextOrder,
            Blocks = new List<WebsiteContentBlock>
            {
                new()
                {
                    BlockType = WebsiteBlockTypes.Text,
                    Heading = isPack ? PackTitle : "Resources",
                    Body = isPack ? "Short, practical articles, added from time to time." : "Helpful articles and updates, added from time to time.",
                    SortOrder = 0,
                    IsVisible = true
                },
                new()
                {
                    BlockType = WebsiteBlockTypes.SectionIndex,
                    SortOrder = 1,
                    IsVisible = true
                }
            }
        };
        db.WebsitePages.Add(resourcesPage);
        existingSlugs.Add(ResourcesSlug);

        // Nav renders three levels, so a Category is a real middle tier: Resources -> Category ->
        // one page per article. Uncategorized starters (every non-Accountants vertical today) keep
        // the original one-page-per-article behavior directly under Resources. Either way every
        // article is a real, independently editable Article row on its own page.
        var childOrder = 0;
        var pairs = selected.Zip(articles, (starter, article) => (starter, article)).ToList();
        // 497: an article category can itself be called "Calculators" (the Accountants library files "Which
        // Calculator Do You Actually Need?" under it). The calculators below then go under THAT page rather
        // than a second one of the same name: every accountant's Resources menu showed "Calculators" twice,
        // the second at /calculators-2. Mirrored in ProspectWebsitePreviewBuilder.
        WebsitePage? calculatorsCategoryFromArticles = null;
        var calculatorsCategoryArticleCount = 0;
        foreach (var group in pairs.GroupBy(p => p.starter.Category))
        {
            if (string.IsNullOrWhiteSpace(group.Key))
            {
                foreach (var (starter, article) in group)
                {
                    var slug = UniqueSlug(Slugify(starter.Title), existingSlugs);
                    existingSlugs.Add(slug);
                    db.WebsitePages.Add(new WebsitePage
                    {
                        AgentWebsiteId = website.Id,
                        ParentPage = resourcesPage,
                        Title = Fit(starter.Title, PageTitleLength),
                        Slug = slug,
                        NavigationLabel = Fit(starter.Title, PageLabelLength),
                        MetaTitle = Fit(starter.Title, PageMetaTitleLength),
                        MetaDescription = Fit(starter.Summary, PageMetaDescriptionLength),
                        ShowInNavigation = true,
                        IsPublished = true,
                        SortOrder = childOrder++,
                        Blocks = new List<WebsiteContentBlock>
                        {
                            new()
                            {
                                BlockType = WebsiteBlockTypes.ArticleContent,
                                SettingsJson = new WebsiteArticleContentSettings { ArticleId = article.Id }.ToJson(),
                                SortOrder = 0,
                                IsVisible = true
                            }
                        }
                    });
                }
                continue;
            }

            var categorySlug = UniqueSlug(Slugify(group.Key), existingSlugs);
            existingSlugs.Add(categorySlug);
            var ordered = group.OrderBy(p => p.starter.SortOrder).ToList();

            // The category page lists what sits under it rather than holding the articles itself --
            // it stays correct as pages are added or renamed, and gives anywhere the third nav tier
            // isn't reachable (a narrow screen, a search landing) a real way through to each article.
            var categoryPage = new WebsitePage
            {
                AgentWebsiteId = website.Id,
                ParentPage = resourcesPage,
                Title = Fit(group.Key, PageTitleLength),
                Slug = categorySlug,
                NavigationLabel = Fit(group.Key, PageLabelLength),
                MetaTitle = Fit(group.Key, PageMetaTitleLength),
                MetaDescription = Fit($"{group.Key} articles and resources.", PageMetaDescriptionLength),
                ShowInNavigation = true,
                IsPublished = true,
                SortOrder = childOrder++,
                Blocks = new List<WebsiteContentBlock>
                {
                    new()
                    {
                        BlockType = WebsiteBlockTypes.SectionIndex,
                        Heading = group.Key,
                        SortOrder = 0,
                        IsVisible = true
                    }
                }
            };
            db.WebsitePages.Add(categoryPage);
            if (string.Equals(group.Key.Trim(), "Calculators", StringComparison.OrdinalIgnoreCase))
            {
                calculatorsCategoryFromArticles = categoryPage;
                calculatorsCategoryArticleCount = ordered.Count;
            }

            var articleOrder = 0;
            foreach (var (starter, article) in ordered)
            {
                var articleSlug = UniqueSlug(Slugify(starter.Title), existingSlugs);
                existingSlugs.Add(articleSlug);
                db.WebsitePages.Add(new WebsitePage
                {
                    AgentWebsiteId = website.Id,
                    ParentPage = categoryPage,
                    Title = Fit(starter.Title, PageTitleLength),
                    Slug = articleSlug,
                    NavigationLabel = Fit(starter.Title, PageLabelLength),
                    MetaTitle = Fit(starter.Title, PageMetaTitleLength),
                    MetaDescription = Fit(starter.Summary, PageMetaDescriptionLength),
                    ShowInNavigation = true,
                    IsPublished = true,
                    SortOrder = articleOrder++,
                    Blocks = new List<WebsiteContentBlock>
                    {
                        new()
                        {
                            BlockType = WebsiteBlockTypes.ArticleContent,
                            SettingsJson = new WebsiteArticleContentSettings { ArticleId = article.Id }.ToJson(),
                            SortOrder = 0,
                            IsVisible = true
                        }
                    }
                });
            }
        }

        // Calculators category -- the owner's cal1 library (2026-08-15), assigned per vertical by
        // VerticalCalculatorCatalog. Same Category -> child-page shape as articles, but each child
        // holds a Calculator block instead of an Article; the blurb doubles as the MetaDescription
        // the parent SectionIndex renders on its cards.
        if (calculatorEntries.Count > 0)
        {
            // 497: under the article category of the same name when there is one (see above).
            var calcCategoryPage = calculatorsCategoryFromArticles;
            var calcOrder = calculatorsCategoryArticleCount;
            if (calcCategoryPage == null)
            {
                var calcCategorySlug = UniqueSlug("calculators", existingSlugs);
                existingSlugs.Add(calcCategorySlug);
                calcCategoryPage = new WebsitePage
                {
                    AgentWebsiteId = website.Id,
                    ParentPage = resourcesPage,
                    Title = "Calculators",
                    Slug = calcCategorySlug,
                    NavigationLabel = "Calculators",
                    MetaTitle = "Calculators",
                    MetaDescription = "Free financial calculators you can use any time.",
                    ShowInNavigation = true,
                    IsPublished = true,
                    SortOrder = childOrder++,
                    Blocks = new List<WebsiteContentBlock>
                    {
                        new()
                        {
                            BlockType = WebsiteBlockTypes.SectionIndex,
                            Heading = "Calculators",
                            SortOrder = 0,
                            IsVisible = true
                        }
                    }
                };
                db.WebsitePages.Add(calcCategoryPage);
            }

            foreach (var entry in calculatorEntries)
            {
                var title = CalculatorKinds.DisplayName(entry.Kind);
                var calcSlug = UniqueSlug(Slugify(title), existingSlugs);
                existingSlugs.Add(calcSlug);
                db.WebsitePages.Add(new WebsitePage
                {
                    AgentWebsiteId = website.Id,
                    ParentPage = calcCategoryPage,
                    Title = title,
                    Slug = calcSlug,
                    NavigationLabel = title,
                    MetaTitle = title,
                    MetaDescription = entry.Blurb,
                    ShowInNavigation = true,
                    IsPublished = true,
                    SortOrder = calcOrder++,
                    Blocks = new List<WebsiteContentBlock>
                    {
                        new()
                        {
                            BlockType = WebsiteBlockTypes.Calculator,
                            Heading = title,
                            Subheading = entry.Blurb,
                            SettingsJson = new WebsiteCalculatorSettings { CalculatorKind = entry.Kind }.ToJson(),
                            SortOrder = 0,
                            IsVisible = true
                        }
                    }
                });
            }
        }

        await db.SaveChangesAsync();
        await MarkProvisionedAsync(db, website.Id);
        if (ownTransaction != null) await ownTransaction.CommitAsync();
    }

    private static Task<int> MarkProvisionedAsync(IPRODbContext db, int websiteId) =>
        db.AgentWebsites.Where(w => w.Id == websiteId && w.ResourcesProvisionedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(w => w.ResourcesProvisionedAt, DateTime.UtcNow));

    // 683 (W12-04): Resources may be built again for this website. For SuperAdmin's Rebuild Resources and
    // "Start the website again" only: nothing an adviser does in the portal calls this.
    public static Task<int> BuildAgainAsync(IPRODbContext db, int websiteId) =>
        db.AgentWebsites.Where(w => w.Id == websiteId && w.ResourcesProvisionedAt != null)
            .ExecuteUpdateAsync(u => u.SetProperty(w => w.ResourcesProvisionedAt, (DateTime?)null));

    // The starter articles a Resources section of this business type carries: one per title, the
    // business type's own before the shared ("All") one, in the pack's order. 584: the start-again
    // screen lists them, and which of the adviser's articles belong to another pack.
    // 816: a starter pack's name gives the pack's articles only (the shared ones are written for advice firms).
    public static async Task<List<WebsiteStarterArticle>> SelectArticlesAsync(IPRODbContext db, string businessType)
    {
        var shared = StarterPacks.IsPack(businessType) ? businessType : "All";
        var candidates = await db.WebsiteStarterArticles
            .AsNoTracking()
            .Where(a => a.IsActive && (a.BusinessType == businessType || a.BusinessType == shared))
            .ToListAsync();
        return candidates
            .GroupBy(a => a.Title, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(a => a.BusinessType == businessType).First())
            .OrderBy(a => a.SortOrder)
            .ToList();
    }

    // 816: what a starter pack's Resources page is called, and where it sits in the menu (after Reviews, before
    // Contact: WebsiteStarterPackSeeder leaves that place free). Its address stays "resources".
    public const string PackTitle = "Tips";
    public const int PackSortOrder = 4;

    private static string Slugify(string title)
    {
        var slug = Regex.Replace(title.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length <= PageSlugRoom ? slug : slug[..PageSlugRoom].Trim('-');
    }

    // 683 (audit 2026-11-26, A03-01). A starter article's title may be 200 characters and its summary 500, but a page's
    // label holds 100, its title 160, its search title 180, its description 320 and its address 120 (WebsitePages).
    // One long summary saved in SuperAdmin made MySQL refuse the Resources pages of every adviser of that business
    // type who did not have them yet: My Website > Pages and Publish answered an error for all of them. What is
    // written to a page is cut to what the page holds (SuperAdmin's form now keeps the same limits).
    public const int PageLabelLength = 100;
    public const int PageTitleLength = 160;
    public const int PageMetaTitleLength = 180;
    public const int PageMetaDescriptionLength = 320;
    private const int PageSlugRoom = 108;   // 120, less "-page" and a "-999"

    public static string Fit(string? text, int length)
    {
        var value = (text ?? string.Empty).Trim();
        if (value.Length <= length) return value;
        var cut = length - 3;
        if (char.IsHighSurrogate(value[cut - 1])) cut--;
        return value[..cut].TrimEnd() + "...";
    }

    private static string UniqueSlug(string baseSlug, HashSet<string> existingSlugs)
    {
        if (string.IsNullOrWhiteSpace(baseSlug)) baseSlug = "resource";
        // 632 L-7: an article or category called "Health" or "Media" would get an address iPro keeps for
        // itself and could never be reached; it gets "-page" after the name instead.
        if (ReservedPageAddresses.IsReserved(baseSlug)) baseSlug += "-page";
        // 683 (audit 2026-11-26, W12-14): "-page" after a wp- address is still blocked for scanners; in front it is not.
        if (ReservedPageAddresses.IsBlockedForScanners(baseSlug)) baseSlug = "page-" + baseSlug;
        if (!existingSlugs.Contains(baseSlug)) return baseSlug;
        var i = 2;
        while (existingSlugs.Contains($"{baseSlug}-{i}")) i++;
        return $"{baseSlug}-{i}";
    }
}
