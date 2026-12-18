namespace IPRO.Entities;

public static class WebsiteBlockTypes
{
    public const string Hero = "Hero";
    public const string Text = "Text";
    public const string Services = "Services";
    public const string CallToAction = "CallToAction";
    public const string ContactForm = "ContactForm";
    public const string NewsletterSignup = "NewsletterSignup";
    public const string TestimonialForm = "TestimonialForm";
    public const string PollResults = "PollResults";
    public const string PollVote = "PollVote";
    public const string LeadMagnet = "LeadMagnet";
    public const string Reviews = "Reviews";
    public const string SocialLinks = "SocialLinks";
    public const string AgentInfo = "AgentInfo";
    public const string Maps = "Maps";
    public const string Form = "Form";
    public const string DidYouKnow = "DidYouKnow";
    public const string ArticleContent = "ArticleContent";
    public const string Video = "Video";
    public const string Gallery = "Gallery";
    public const string Calculator = "Calculator";
    // Lists the current page's own child pages. Needs no settings -- it reads the page tree, so a
    // section landing page stays correct as pages are added or renamed under it.
    public const string SectionIndex = "SectionIndex";
    // 2026-08-28: the LISTING the product was missing. Articles already carried everything a
    // post needs; only an index of them did not exist, so showing ten posts meant ten pages
    // linked by hand.
    public const string Blog = "Blog";
    // 549: sections of items with prices -- a bakery's menu, an accountant's fee schedule. See
    // WebsitePriceListSettings.
    public const string PriceList = "PriceList";
    // 776: a button to the adviser's online booking page (658) with their kinds of meeting. It holds no address of
    // its own and is left off the site while nobody can book (BookingBlockBuilder).
    public const string Booking = "Booking";

    public static readonly string[] All =
    {
        Hero, Text, Services, CallToAction, ContactForm, NewsletterSignup, TestimonialForm, PollResults, PollVote, LeadMagnet, Reviews, SocialLinks, AgentInfo, Maps, Form, DidYouKnow, ArticleContent, Video, Gallery, Calculator, SectionIndex, Blog, PriceList, Booking
    };

    public static string DisplayName(string type) => type switch
    {
        TestimonialForm => "Testimonial Submission Form",
        PollResults => "Poll Results",
        PollVote => "Poll (Visitors Vote)",
        LeadMagnet => "Lead Magnet Download",
        SocialLinks => "Social links",
        Reviews => "Review Badge",
        AgentInfo => "Agent Info Card",
        Maps => "Map",
        Form => "Custom Form",
        DidYouKnow => "Did You Know Teaser",
        ArticleContent => "Article Page",
        Gallery => "Photo Gallery",
        Calculator => "Calculator",
        SectionIndex => "Sub-Page Links",
        Blog => "Blog",
        PriceList => "Price List / Menu",
        Booking => "Book a Meeting",
        _ => System.Text.RegularExpressions.Regex.Replace(type, "([a-z])([A-Z])", "$1 $2")
    };
}

public class WebsiteContentBlock
{
    public int Id { get; set; }
    public int WebsitePageId { get; set; }
    public string BlockType { get; set; } = WebsiteBlockTypes.Text;
    public string Heading { get; set; } = string.Empty;
    public string Subheading { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public string ButtonText { get; set; } = string.Empty;
    public string ButtonUrl { get; set; } = string.Empty;
    public string SettingsJson { get; set; } = "{}";
    public string LayoutVariant { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public bool IsVisible { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public WebsitePage WebsitePage { get; set; } = null!;
}
