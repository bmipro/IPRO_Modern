using IPRO.Entities;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W07-05).
//
// The contact details a public site SHOWS, for the structured data in its head (what search engines and anything
// else that reads the page's source take as the business's phone, email and address).
//
// The structured data used to print the adviser's profile whole on every page: the sign-in email, the phone, the
// street address and the postal code, whatever the site's own switches said. An adviser who works from home, with
// the header's phone and email off, "Full Address" unticked on the Agent Info card and the footer's fields empty,
// showed no address on the page and published it in the page's source all the same.
//
// The rule follows the page: a detail is given when the site displays it.
//   phone          the footer's own value when the adviser typed one; else the profile's, when the header shows it,
//                  an Agent Info card on the page being shown does, or the page has a Contact section (every
//                  design prints the profile's phone beside the form);
//   email          the footer's own value when typed; else the profile's, when the header shows it, an Agent Info
//                  card on the page does, or the page has a Contact section in the classic design (the only design
//                  whose Contact section prints the email);
//   street, postal the profile's, when an Agent Info card on the page being shown has "Full Address" on, or the
//                  page draws a map of the profile's address (a Map section with no address of its own; the
//                  address is in the map's own link); else the footer's address line when one was typed (and no
//                  postal code).
// A site with no pages of its own shows the built-in page, which prints the profile: everything is given there.
// City, province and country are always given: they are not a home address, and they are what a local search uses.
//
// "On the page being shown", because only that page's blocks are loaded (W07-07): the Contact page may carry the
// phone and the home page not.
//
// This list is the pages' own: a section that starts printing one of these details has to be added here, or the
// detail is on the page and missing from the data (the Contact section was, until the local look before release).
public sealed record PublicContactDetails(string? Phone, string? Email, string? Street, string? PostalCode)
{
    // mapsDrawn: a Map section draws only when the platform has a map key (WebsiteMapSettings.BuildEmbedUrl).
    public static PublicContactDetails Shown(AgentWebsite website, AgentUser agent, WebsitePage? page, bool builtInPage, bool mapsDrawn = false)
    {
        var footer = WebsiteFooterSettings.FromJson(website.FooterSettingsJson);
        var header = WebsiteHeaderSettings.FromJson(website.HeaderSettingsJson);
        var visible = (page?.Blocks ?? Array.Empty<WebsiteContentBlock>()).Where(b => b.IsVisible).ToList();
        var cards = visible
            .Where(b => b.BlockType == WebsiteBlockTypes.AgentInfo)
            .Select(b => WebsiteAgentInfoSettings.FromJson(b.SettingsJson))
            .ToList();
        var contactSection = visible.Any(b => b.BlockType == WebsiteBlockTypes.ContactForm);
        var classicDesign = WebsiteTemplateDesign.FromTemplate(website.Template).Renderer == "classic-sidebar";
        var profileMap = mapsDrawn && visible.Any(b => b.BlockType == WebsiteBlockTypes.Maps
            && string.IsNullOrWhiteSpace(WebsiteMapSettings.FromJson(b.SettingsJson).Address));

        var profilePhone = builtInPage || header.ShowPhone || cards.Any(c => c.ShowPhone) || contactSection;
        var profileEmail = builtInPage || header.ShowEmail || cards.Any(c => c.ShowEmail) || (contactSection && classicDesign);
        var profileAddress = builtInPage || cards.Any(c => c.ShowAddress) || profileMap;

        return new PublicContactDetails(
            Phone: Typed(footer.Phone) ?? (profilePhone ? Typed(agent.Phone) : null),
            Email: Typed(footer.Email) ?? (profileEmail ? Typed(agent.Email) : null),
            Street: profileAddress ? Typed(agent.CompanyAddress) : Typed(footer.Address),
            PostalCode: profileAddress ? Typed(agent.PostalCode) : null);
    }

    private static string? Typed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
