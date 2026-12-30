using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// 584 (2026-10-16): moved here from IPRO.Web with WebsiteStarterResourcesHelper, so SuperAdmin's
// "Start the website again" (IPRO.Admin) builds a site with the very code sign-up uses.
public static class WebsiteStarterPagesHelper
{
    public static async Task EnsureStarterPagesAsync(IPRODbContext db, AgentWebsite website, int agentId)
    {
        if (await db.WebsitePages.AnyAsync(p => p.AgentWebsiteId == website.Id)) return;

        // 683 (audit 2026-11-26, D02-14): all of it or none of it, one request at a time. The copied meeting form
        // and the Did You Know articles were saved before the pages, each save on its own: when the page save
        // failed, or two first visits to My Website overlapped (both saw "no pages"), every attempt left another
        // "Request a Meeting" form in the adviser's Forms list. The build now runs in one transaction (the caller's
        // when it has one, as "Start the website again" does) and holds the website's row, the same hold the
        // Template Builder import takes; the request that waited finds the pages there and adds nothing.
        await using var ownTransaction = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync() : null;
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentWebsites` WHERE `Id` = {website.Id} FOR UPDATE");
        if (await db.WebsitePages.AnyAsync(p => p.AgentWebsiteId == website.Id)) return;

        var agent = await db.AgentUsers.AsNoTracking().FirstAsync(a => a.Id == agentId);
        var selected = await SelectAsync(db, agent);
        // The Request Meeting page gets the vertical's real "Request a Meeting" form (the owner's
        // 2026-08-15 redesign) instead of the plain contact block it was seeded with. The form must
        // exist BEFORE the page blocks reference its id -- same two-phase shape as EnsureResourcesAsync.
        // If the starter form is ever deactivated or deleted, this quietly falls back to the seeded
        // contact block rather than provisioning a broken page.
        // 816: an account with a starter pack has the pack's own request page and form in that place.
        var pack = await StarterPacks.ForSiteAsync(db, agent);
        var requestSlug = pack?.RequestSlug ?? WebsiteStarterForm.MeetingKey;
        var meetingTemplate = pack == null ? await MeetingFormAsync(db, agent.BusinessType) : await PackFormAsync(db, pack);
        string? meetingFormSettingsJson = null;
        if (meetingTemplate != null && selected.Any(p => p.Slug.Equals(requestSlug, StringComparison.OrdinalIgnoreCase)))
        {
            var meetingForm = await WebsiteFormTemplateCopier.CopyToAgentAsync(db, meetingTemplate, agentId);
            meetingFormSettingsJson = new WebsiteFormSettings { WebsiteFormId = meetingForm.Id }.ToJson();
        }

        // 470 (2026-09-09): a Did You Know starter block names STARTER articles. The agent's own
        // Articles are created first (or reused by title), then the block is written with their real
        // ids -- the same two-phase shape as the meeting form above and the Resources tree.
        var didYouKnowStarterIds = selected.SelectMany(p => p.Blocks)
            .Where(b => b.BlockType == WebsiteBlockTypes.DidYouKnow)
            .SelectMany(b => WebsiteStarterDidYouKnowSettings.FromJson(b.SettingsJson).StarterArticleIds)
            .Distinct()
            .ToList();
        var articlesByStarterId = new Dictionary<int, Article>();
        if (didYouKnowStarterIds.Count > 0)
        {
            var starterArticles = await db.WebsiteStarterArticles.AsNoTracking()
                .Where(a => a.IsActive && didYouKnowStarterIds.Contains(a.Id))
                .ToListAsync();
            articlesByStarterId = await WebsiteStarterArticleCopier.EnsureAgentArticlesAsync(db, agentId, starterArticles);
        }

        foreach (var starter in selected)
        {
            var isMeetingPage = starter.Slug.Equals(requestSlug, StringComparison.OrdinalIgnoreCase);
            db.WebsitePages.Add(new WebsitePage
            {
                AgentWebsiteId = website.Id,
                Title = starter.Title,
                Slug = starter.Slug,
                NavigationLabel = starter.NavigationLabel,
                MetaTitle = starter.MetaTitle,
                MetaDescription = starter.MetaDescription,
                IsHomePage = starter.IsHomePage,
                ShowInNavigation = starter.ShowInNavigation,
                IsPublished = true,
                SortOrder = starter.SortOrder,
                Blocks = starter.Blocks.OrderBy(b => b.SortOrder).Select(b =>
                    isMeetingPage && meetingFormSettingsJson != null && b.BlockType == WebsiteBlockTypes.ContactForm
                        ? new WebsiteContentBlock
                        {
                            BlockType = WebsiteBlockTypes.Form,
                            Heading = b.Heading, Subheading = b.Subheading, Body = b.Body,
                            SettingsJson = meetingFormSettingsJson, SortOrder = b.SortOrder, IsVisible = b.IsVisible
                        }
                        : new WebsiteContentBlock
                        {
                            BlockType = b.BlockType, Heading = b.Heading, Subheading = b.Subheading, Body = b.Body,
                            ImageUrl = b.ImageUrl, ButtonText = b.ButtonText, ButtonUrl = b.ButtonUrl,
                            SettingsJson = b.BlockType == WebsiteBlockTypes.DidYouKnow
                                ? ProvisionedDidYouKnow(b.SettingsJson, articlesByStarterId)
                                : b.SettingsJson,
                            SortOrder = b.SortOrder, IsVisible = b.IsVisible
                        }).ToList()
            });
        }
        await db.SaveChangesAsync();
        if (ownTransaction != null) await ownTransaction.CommitAsync();
    }

    // 683 (audit 2026-11-26, A03-06): the starter form a new site's Request Meeting page gets: the active one
    // that carries the meeting key, the adviser's own business type before the shared ("All") one, the oldest
    // first when there are two. It was found by the exact title "Request a Meeting" in four places, so renaming
    // the form in SuperAdmin left every new site with a plain contact block. Null when there is none (it was
    // deactivated or deleted): the caller keeps the contact block. Not tracked: it is only copied from.
    public static async Task<WebsiteStarterForm?> MeetingFormAsync(IPRODbContext db, string? businessType)
    {
        var forms = await db.WebsiteStarterForms
            .AsNoTracking()
            .Where(f => f.IsActive && f.SystemKey == WebsiteStarterForm.MeetingKey &&
                        (f.BusinessType == businessType || f.BusinessType == "All"))
            .ToListAsync();
        return forms
            .OrderByDescending(f => f.BusinessType == businessType)
            .ThenBy(f => f.Id)
            .FirstOrDefault();
    }

    // 816: the request form of a starter pack: the active one that carries the address of the pack's request page as
    // its key, the oldest first when there are two. Null when it was deactivated or deleted: the page keeps its
    // contact block.
    public static async Task<WebsiteStarterForm?> PackFormAsync(IPRODbContext db, StarterPacks.Pack pack) =>
        await db.WebsiteStarterForms
            .AsNoTracking()
            .Where(f => f.IsActive && f.SystemKey == pack.RequestSlug && f.BusinessType == pack.Name)
            .OrderBy(f => f.Id)
            .FirstOrDefaultAsync();

    // The starter pages a site of this agent gets: one per address, the agent's own business type and
    // package before the shared ("All") ones, in the pack's order. 584: the start-again screen lists
    // them before anything is written.
    // 816: an account with a starter pack gets the pack's pages and no others (StarterPacks).
    public static async Task<List<WebsiteStarterPage>> SelectAsync(IPRODbContext db, AgentUser agent)
    {
        if (await StarterPacks.ForSiteAsync(db, agent) is { } pack)
        {
            var own = await db.WebsiteStarterPages
                .AsNoTracking()
                .Include(p => p.Blocks)
                .Where(p => p.IsActive && p.BusinessType == pack.Name &&
                            (!p.BillingRuleId.HasValue || p.BillingRuleId == agent.PackageId))
                .ToListAsync();
            return own
                .GroupBy(p => p.Slug, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(p => p.BillingRuleId == agent.PackageId).First())
                .OrderBy(p => p.SortOrder)
                .ToList();
        }

        var candidates = await db.WebsiteStarterPages
            .AsNoTracking()
            .Include(p => p.Blocks)
            .Where(p => p.IsActive &&
                        (p.BusinessType == agent.BusinessType || p.BusinessType == "All") &&
                        (!p.BillingRuleId.HasValue || p.BillingRuleId == agent.PackageId))
            .ToListAsync();
        return candidates
            .GroupBy(p => p.Slug, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(p => p.BusinessType == agent.BusinessType)
                .ThenByDescending(p => p.BillingRuleId == agent.PackageId)
                .First())
            .OrderBy(p => p.SortOrder)
            .ToList();
    }

    // The starter block's chosen starter articles, as the agent's own article ids, in the chosen
    // order; a starter article that has since been retired simply drops out.
    private static string ProvisionedDidYouKnow(string starterSettingsJson, Dictionary<int, Article> articlesByStarterId)
    {
        var starter = WebsiteStarterDidYouKnowSettings.FromJson(starterSettingsJson);
        return new WebsiteDidYouKnowSettings
        {
            ArticleIds = starter.StarterArticleIds
                .Where(articlesByStarterId.ContainsKey)
                .Select(id => articlesByStarterId[id].Id)
                .Distinct()
                .ToList(),
            LayoutStyle = starter.LayoutStyle == "grid-2x3" ? "grid-2x3" : "auto"
        }.ToJson();
    }
}
