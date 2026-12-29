using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

public static class TemplatePreviewBuilder
{
    public static Task<PublicWebsiteViewModel?> BuildAsync(IPRODbContext db, int agentUserId, int templateId, bool useDefaults) =>
        BuildAsync(db, agentUserId, templateId, useDefaults, null);

    // 808 (decision 83): the adviser's own pages in a design with the choices they are trying, nothing saved.
    // `adjust` is given the preview's copy of the site (never the stored row) after the design is set on it.
    public static async Task<PublicWebsiteViewModel?> BuildAsync(IPRODbContext db, int agentUserId, int templateId, bool useDefaults, Action<AgentWebsite>? adjust)
    {
        var website = await db.AgentWebsites
            .AsNoTracking()
            .Include(w => w.AgentUser)
            .FirstOrDefaultAsync(w => w.AgentUserId == agentUserId);
        var template = await db.WebsiteTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == templateId && t.IsActive);
        if (website == null || template == null) return null;

        var pages = await db.WebsitePages
            .AsNoTracking()
            .Where(p => p.AgentWebsiteId == website.Id && p.IsPublished)
            .Include(p => p.Blocks)
            .OrderBy(p => p.SortOrder)
            .ThenBy(p => p.Title)
            .ToListAsync();

        foreach (var page in pages)
        {
            page.Title ??= string.Empty;
            page.NavigationLabel ??= string.Empty;
            page.Slug ??= string.Empty;
            foreach (var block in page.Blocks)
            {
                block.Heading ??= string.Empty;
                block.Subheading ??= string.Empty;
                block.Body ??= string.Empty;
                block.ImageUrl ??= string.Empty;
                block.ButtonText ??= string.Empty;
                block.ButtonUrl ??= string.Empty;
                block.SettingsJson ??= "{}";
            }
        }

        var previewWebsite = new AgentWebsite
        {
            Id = website.Id,
            AgentUserId = website.AgentUserId,
            TemplateId = template.Id,
            CustomDomain = website.CustomDomain ?? string.Empty,
            SiteTitle = website.SiteTitle ?? string.Empty,
            TagLine = website.TagLine ?? string.Empty,
            LogoUrl = website.LogoUrl ?? string.Empty,
            SiteLanguage = website.SiteLanguage,   // 578
            ThemeColor = useDefaults
                ? WebsiteTemplateDesign.FromTemplate(template).AccentColor
                : website.ThemeColor,
            FontFamilyOverride = useDefaults ? string.Empty : website.FontFamilyOverride,
            HeadingFontSizeOverride = useDefaults ? 0 : website.HeadingFontSizeOverride,
            BodyFontSizeOverride = useDefaults ? 0 : website.BodyFontSizeOverride,
            BackgroundColorOverride = useDefaults ? string.Empty : website.BackgroundColorOverride,
            ButtonStyleOverride = useDefaults ? string.Empty : website.ButtonStyleOverride,
            SectionSpacingOverride = useDefaults ? string.Empty : website.SectionSpacingOverride,
            HeroStyleOverride = useDefaults ? string.Empty : website.HeroStyleOverride,
            SidebarPositionOverride = useDefaults ? string.Empty : website.SidebarPositionOverride,
            HeaderSettingsJson = string.IsNullOrWhiteSpace(website.HeaderSettingsJson) ? "{}" : website.HeaderSettingsJson,
            FooterSettingsJson = string.IsNullOrWhiteSpace(website.FooterSettingsJson) ? "{}" : website.FooterSettingsJson,
            IsPublished = website.IsPublished,
            CreatedAt = website.CreatedAt,
            UpdatedAt = website.UpdatedAt,
            AgentUser = website.AgentUser,
            Template = template
        };

        adjust?.Invoke(previewWebsite);
        previewWebsite.Template = template;

        return new PublicWebsiteViewModel
        {
            Website = previewWebsite,
            Pages = pages,
            CurrentPage = pages.FirstOrDefault(p => p.IsHomePage) ?? pages.FirstOrDefault()
        };
    }

    // 811: the sections whose content is read from the account, for the page the view shows: forms, polls, Did You
    // Know articles, an article's text, blog posts, the booking button, clients' reviews and what the pictures show.
    // The Design page's live view left them all out, so a page with a form or a poll showed a gap where it is. Each
    // is read by the builder the portal's page preview and the look at a package use (BuilderImportPreviewBuilder),
    // for this adviser's own account only, and as the owner sees it (a poll's results are not held back). Nothing is
    // stored. Called once the page to show is known, so it is separate from BuildAsync.
    public static async Task FillSectionsAsync(IPRODbContext db, IPackageEntitlementService? entitlements, int agentUserId, PublicWebsiteViewModel model)
    {
        var page = model.CurrentPage;
        if (page == null) return;
        model.ApprovedTestimonials = page.Blocks.Any(b => b.BlockType == WebsiteBlockTypes.TestimonialForm)
            ? await db.TestimonialSubmissions.AsNoTracking()
                .Where(t => t.AgentUserId == agentUserId && t.Status == TestimonialStatus.Approved)
                .OrderByDescending(t => t.ReviewedAt)
                .ToListAsync()
            : new List<TestimonialSubmission>();
        model.PollResultsByBlockId = await PollResultsBuilder.BuildAsync(db, agentUserId, page, isOwnerPreview: true);
        model.PollVoteByBlockId = await PollVoteBuilder.BuildAsync(db, agentUserId, page, new HashSet<int>(), isOwnerPreview: true);
        model.FormsByBlockId = await PublicFormBuilder.BuildAsync(db, agentUserId, page);
        model.DidYouKnowByBlockId = await DidYouKnowBuilder.BuildAsync(db, agentUserId, page);
        model.ArticleContentByBlockId = await ArticleContentBuilder.BuildAsync(db, agentUserId, page);
        model.BlogByBlockId = await BlogBuilder.BuildAsync(db, agentUserId, page, 0);
        model.Booking = await BookingBlockBuilder.BuildAsync(db, entitlements, agentUserId, page);
        model.PictureDescriptions = await PictureDescriptions.ForPageAsync(db, model.Website.Id, page);
        // 667: the Profile's Google review link, as the live page and the page preview use it.
        model.GoogleReviewLink = page.Blocks.Any(b => b.IsVisible && b.BlockType == WebsiteBlockTypes.Reviews)
            ? await IPRO.DataAccess.GoogleReviewPreference.WebsiteLinkAsync(db, agentUserId,
                await db.AgentUsers.AsNoTracking().Where(a => a.Id == agentUserId).Select(a => a.BusinessType).FirstOrDefaultAsync())
            : null;
    }
}
