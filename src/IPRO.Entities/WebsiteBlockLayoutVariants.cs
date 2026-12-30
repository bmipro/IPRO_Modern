namespace IPRO.Entities;

public static class WebsiteBlockLayoutVariants
{
    public static readonly string[] Services = { "cards", "list", "icons" };
    public static readonly string[] CallToAction = { "banner", "card", "split" };
    public static readonly string[] Text = { "image-left", "image-right" };
    public static readonly string[] Reviews = { "badge", "banner" };
    public static readonly string[] TestimonialForm = { "list", "grid" };
    public static readonly string[] Maps = { "full", "narrow" };
    // 535: masonry keeps each photo's own shape; slideshow shows one large photo at a time.
    public static readonly string[] Gallery = { "grid", "carousel", "masonry", "slideshow" };
    // 549: list = a classic menu (name, dotted line, price); cards = photo cards; compact = two columns
    // of name and price for a long list (drinks, a fee schedule). Empty means list.
    public static readonly string[] PriceList = { "list", "cards", "compact" };
    // 818 (decision 94, the owner on staging 2026-12-30: the builder drew the blog three across and the website
    // drew it as one column): list = one column, as the blog has always been drawn; cards = three across on a wide
    // screen. Empty means list, so no website changes until someone chooses.
    public static readonly string[] Blog = { "list", "cards" };

    public static string[] AllowedFor(string blockType) => blockType switch
    {
        WebsiteBlockTypes.PriceList => PriceList,
        WebsiteBlockTypes.Services => Services,
        WebsiteBlockTypes.CallToAction => CallToAction,
        WebsiteBlockTypes.Text => Text,
        WebsiteBlockTypes.Reviews => Reviews,
        WebsiteBlockTypes.TestimonialForm => TestimonialForm,
        WebsiteBlockTypes.Maps => Maps,
        WebsiteBlockTypes.Gallery => Gallery,
        WebsiteBlockTypes.Blog => Blog,
        _ => Array.Empty<string>()
    };

    public static string Normalize(string blockType, string? variant)
    {
        var allowed = AllowedFor(blockType);
        if (allowed.Length == 0) return string.Empty;
        var value = variant?.Trim().ToLowerInvariant() ?? string.Empty;
        return allowed.Contains(value) ? value : string.Empty;
    }
}
