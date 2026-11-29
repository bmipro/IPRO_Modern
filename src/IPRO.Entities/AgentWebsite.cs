namespace IPRO.Entities;

public class AgentWebsite
{
    public int Id { get; set; }
    public int AgentUserId { get; set; }
    public int TemplateId { get; set; }
    public string CustomDomain { get; set; } = string.Empty;
    // 552: the custom domain as the adviser writes it in their emails ("www.4iPro.com") -- the same letters as
    // CustomDomain, only the capitals differ; empty = small letters. AgentSiteAddress reads it.
    public string CustomDomainDisplay { get; set; } = string.Empty;
    public string SiteTitle { get; set; } = string.Empty;
    public string TagLine { get; set; } = string.Empty;
    public string LogoUrl { get; set; } = string.Empty;
    public string ThemeColor { get; set; } = "#003366";
    // 578: the language the website is written in, "en" or "fr" (WebsiteLanguages); <html lang>.
    public string SiteLanguage { get; set; } = WebsiteLanguages.English;
    public string FontFamilyOverride { get; set; } = string.Empty;
    public int HeadingFontSizeOverride { get; set; }
    public int BodyFontSizeOverride { get; set; }
    public string BackgroundColorOverride { get; set; } = string.Empty;
    public string ButtonStyleOverride { get; set; } = string.Empty;
    public string SectionSpacingOverride { get; set; } = string.Empty;
    public string HeroStyleOverride { get; set; } = string.Empty;
    public string SidebarPositionOverride { get; set; } = string.Empty;
    public string HeaderSettingsJson { get; set; } = "{}";
    public string FooterSettingsJson { get; set; } = "{}";
    public bool IsPublished { get; set; } = false;
    // 683 (audit 2026-11-26, W12-04): when the Resources section was first built for this website; null = not
    // yet. Built once: an adviser who deletes Resources, or gives it another address, does not get it back
    // on their next visit (WebsiteStarterResourcesHelper). Only SuperAdmin's Rebuild and "Start the website
    // again" clear it.
    public DateTime? ResourcesProvisionedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public AgentUser AgentUser { get; set; } = null!;
    public WebsiteTemplate Template { get; set; } = null!;
    public ICollection<AgentDomain> Domains { get; set; } = new List<AgentDomain>();
    public ICollection<WebsitePage> Pages { get; set; } = new List<WebsitePage>();
    public ICollection<WebsiteMediaAsset> MediaAssets { get; set; } = new List<WebsiteMediaAsset>();
}
