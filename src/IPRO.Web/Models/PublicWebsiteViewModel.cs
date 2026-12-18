using IPRO.Entities;

namespace IPRO.Web.Models;

public class PublicWebsiteViewModel
{
    public AgentWebsite Website { get; set; } = null!;
    public List<WebsitePage> Pages { get; set; } = new();
    public WebsitePage? CurrentPage { get; set; }
    // 585: for a look at a Template Builder package, the address asked for that the look does not have
    // (it then shows the home page and says so); null otherwise.
    public string? PreviewMissingPage { get; set; }
    // 576: for a look at a Template Builder package, what happens to the page shown: it comes from
    // the package, or it is not in the package and stays as it is. Null everywhere else.
    public string? PreviewNote { get; set; }

    // The site is live and rendering normally, but the requested slug is not one of its pages --
    // an ordinary 404 on a working website. Distinct from the "no published website for this host"
    // case, which never reaches this model and renders Views/PublicWebsite/NotFound.cshtml instead.
    // The two were the same screen until 2026-08-08, so a visitor who mistyped a URL on a live firm
    // website was told the website was not published and invited to sign in to the agent portal.
    public bool PageNotFound { get; set; }
    // 579: /accessibility on a site with no page of its own there: the statement every site has
    // (AccessibilityStatement), drawn in the site's own design like the 404 above.
    public bool AccessibilityStatement { get; set; }
    // The one origin every SEO surface names (canonical, og:url, structured data). Set by
    // PublicWebsiteController.ResolveCanonicalOriginAsync for real sites; previews leave it
    // empty and the SEO head falls back to the request origin (they are noindex anyway).
    public string CanonicalOrigin { get; set; } = string.Empty;
    // 528: the announcement bar to draw above the header, or null: switched off, nothing to say, not in the
    // adviser's package, or closed by this visitor. Decided by the controller, never by the view (the
    // accessibility harness renders the shells with no database or entitlement service).
    public WebsiteAnnouncementBar? AnnouncementBar { get; set; }
    // 529: the pop-up to put on this page (closed, inside a <template>, until its moment comes), or null:
    // switched off, nothing to offer, not in the package, home page only and this is another page, or this
    // visitor closed it or signed up through it. Decided by the controller, like the bar above.
    public PublicPopupView? Popup { get; set; }
    // 667: the adviser's Google review link from My Profile, for a Reviews block with no "Review us" link
    // of its own; set by the controller only when the page has such a block (null: nothing to add).
    public string? GoogleReviewLink { get; set; }
    public List<TestimonialSubmission> ApprovedTestimonials { get; set; } = new();
    public Dictionary<int, PollResultsBlockData> PollResultsByBlockId { get; set; } = new();
    public Dictionary<int, PollVoteBlockData> PollVoteByBlockId { get; set; } = new();
    public Dictionary<int, PublicFormBlockData> FormsByBlockId { get; set; } = new();
    public Dictionary<int, DidYouKnowBlockData> DidYouKnowByBlockId { get; set; } = new();
    public Dictionary<int, Article> ArticleContentByBlockId { get; set; } = new();
    public Dictionary<int, BlogBlockData> BlogByBlockId { get; set; } = new();
    // 776: what a Book a Meeting block shows, or null: the page has no such block, or nobody can book this adviser now.
    public BookingBlockData? Booking { get; set; }
    // 578: what the page's library pictures show, by address (PictureDescriptions), for their alt text.
    public Dictionary<string, string> PictureDescriptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A picture's alt text: its description, or empty (decoration) when it has none.</summary>
    public string PictureDescription(string? url) =>
        !string.IsNullOrWhiteSpace(url) && PictureDescriptions.TryGetValue(url, out var description) ? description : string.Empty;
}

// 529: what _PublicPopup draws. OpenAs: "" = when its trigger comes; "now" = at once (the portal's preview);
// "done" = at once with the thank-you, the visitor having just signed up through it.
public sealed class PublicPopupView
{
    public WebsitePopup Settings { get; init; } = new();
    public string ImageUrl { get; init; } = string.Empty;
    public string ImageAlt { get; init; } = string.Empty;
    public string OpenAs { get; init; } = string.Empty;
}
