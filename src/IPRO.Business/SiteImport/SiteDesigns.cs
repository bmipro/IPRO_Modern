using System.Text.RegularExpressions;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Business.SiteImport;

// 808 (the owner, 2026-12-26: "what GOOD is it if it does not have those"; decisions 79 to 82): the look an adviser
// chooses in the builder reaches their site. CONTRACT.md v0.6: section 2.1 (`design`, in a return), section 11 steps 2
// and 2a (`designs`, and the look of a choice).
//
// ONE list of designs: iPro's website templates (WebsiteTemplate rows, which SuperAdmin adds as data). A design is a
// template with its own values; a choice is a design plus the values the adviser moved, which the site keeps as its
// own overrides exactly as My Website does (AgentWebsite.ThemeColor and the *Override columns, and three values of
// the header's settings).
//
// Nothing here writes to the database: Apply changes the site's row in memory, inside the transaction of the import
// that calls it (BuilderImportService.ApplyAsync), and the import's snapshot keeps what the site had.

// The twelve values of contract section 2.1, with every value filled ("not changed" never becomes one of these).
public sealed record SiteDesignChoice(
    string Template, string Accent, string Background, string Font, int HeadingSize, int BodySize,
    string Buttons, string Spacing, string HeroStyle, string HeaderStyle, string LogoPosition, string LogoSize);

// One design an adviser may choose: the template, and its own values with no site's choices over them.
public sealed record SiteDesignOffer(WebsiteTemplate Template, WebsiteTemplateDesign Own, bool Recommended)
{
    public string Key => Template.TemplateKey;
}

public sealed class SiteDesignCatalog
{
    public IReadOnlyList<SiteDesignOffer> Items { get; init; } = Array.Empty<SiteDesignOffer>();

    public SiteDesignOffer? Find(string? key) =>
        Items.FirstOrDefault(i => string.Equals(i.Key, key, StringComparison.Ordinal));
}

public static class SiteDesigns
{
    public const int MaxItems = 60;                // section 11, step 2a
    public const int MaxNameLength = 100;
    public const int MaxKeyLength = 80;            // WebsiteTemplate.TemplateKey's own length

    // The fonts an adviser may choose besides a design's own: the one list of SiteFonts (four a device has, and the
    // open-licence families iPro serves itself).
    public static readonly IReadOnlyList<(string Name, string List)> Fonts = SiteFonts.All.Select(f => (f.Name, f.List)).ToList();

    public static readonly string[] Buttons = { "rounded", "square", "pill" };                 // the builder's words (look.buttons)
    public static readonly string[] Spacings = { "compact", "comfortable", "spacious" };
    public static readonly string[] HeroStyles = { "gradient", "clean", "classic", "bright", "light" };
    public static readonly string[] HeaderStyles = { "standard", "compact", "transparent" };
    public static readonly string[] LogoPositions = { "left", "center" };
    public static readonly string[] LogoSizes = { "small", "medium", "large" };
    public static readonly Regex Colour = new(@"\A#[0-9a-fA-F]{6}\z", RegexOptions.CultureInvariant);

    // The designs this adviser may choose: every active template whose key the contract can carry, the ones iPro
    // suggests for their kind of business first, then by name. Recommended is a label and an order, never a limit
    // (decision 82: "if a lawyer can possibly pick an option from home trade").
    // `most`: MaxItems for what a session is told (step 2a); every one for what a package is checked against.
    public static async Task<SiteDesignCatalog> CatalogAsync(IPRODbContext db, AgentUser? agent, int most = int.MaxValue)
    {
        var templates = await db.WebsiteTemplates.AsNoTracking().Where(t => t.IsActive).ToListAsync();
        return Catalog(templates, agent, most);
    }

    public static SiteDesignCatalog Catalog(IEnumerable<WebsiteTemplate> templates, AgentUser? agent, int most = int.MaxValue)
    {
        var business = (agent?.BusinessType ?? string.Empty).Trim();
        // 808 (decision 82): a design is recommended to the families it names; the adviser's family comes from their
        // profession, else their edition (DesignFamilies.For). A template's own BusinessType still counts, as before.
        var family = DesignFamilies.For(agent?.Profession, agent?.BusinessType);
        var items = templates
            .Where(t => t.IsActive && t.TemplateKey.Length is > 0 and <= MaxKeyLength && BuilderContract.Slug.IsMatch(t.TemplateKey))
            .Select(t => (Template: t, Own: WebsiteTemplateDesign.FromTemplate(t)))
            .Select(d => new SiteDesignOffer(d.Template, d.Own,
                (family.Length > 0 && d.Own.Families.Contains(family, StringComparer.Ordinal)) ||
                (business.Length > 0 && string.Equals((d.Template.BusinessType ?? string.Empty).Trim(), business, StringComparison.OrdinalIgnoreCase))))
            .ToList();
        // 811 (the owner on staging: "the blueprint and classic navy looks the same and maybe identical"): among the
        // recommended, a design made for this family first (the family it names first) comes before one that only
        // also suits it, then by name; and the first three, the ones the set-up shows, differ at a glance.
        var recommended = FirstThreeDiffer(items.Where(o => o.Recommended)
            .OrderByDescending(o => family.Length > 0 && o.Own.Families.Count > 0 && string.Equals(o.Own.Families[0], family, StringComparison.Ordinal))
            .ThenBy(o => o.Template.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.Key, StringComparer.Ordinal)
            .ToList());
        var rest = items.Where(o => !o.Recommended)
            .OrderBy(o => o.Template.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.Key, StringComparer.Ordinal);
        return new SiteDesignCatalog { Items = recommended.Concat(rest).Take(most).ToList() };
    }

    // What a design looks like at a glance, before anyone reads its name: the side-column layout, the editorial
    // layout, or the Modern layout with a dark banner (gradient, clean and classic all draw one in the design's deep
    // colour), a banner in the design's own colour (bright), or a light one.
    public static string Glance(WebsiteTemplateDesign design) => design.Renderer switch
    {
        "classic-sidebar" => "side",
        "editorial-visual" => "editorial",
        _ => design.HeroStyle switch { "bright" => "colour", "light" => "light", _ => "dark" }
    };

    // The order kept, except that each of the first three is the next design that looks unlike the ones before it
    // (when there is one).
    private static List<SiteDesignOffer> FirstThreeDiffer(List<SiteDesignOffer> ordered)
    {
        var first = new List<SiteDesignOffer>();
        var left = ordered.ToList();
        while (first.Count < 3 && left.Count > 0)
        {
            var seen = first.Select(o => Glance(o.Own)).ToHashSet(StringComparer.Ordinal);
            var next = left.FirstOrDefault(o => !seen.Contains(Glance(o.Own))) ?? left[0];
            first.Add(next);
            left.Remove(next);
        }
        first.AddRange(left);
        return first;
    }

    // 814 (staging walk 2): the three designs step 2 of the set-up shows. As before: the recommended ones in their
    // order, then the design the website has. What is still missing used to be filled in name order, which put two
    // dark Modern banners side by side for an account with no family; now each one added is the next that looks unlike
    // those already chosen (when there is one).
    public static List<string> FirstThreeKeys(SiteDesignCatalog catalog, string? currentKey)
    {
        var first = catalog.Items.Where(i => i.Recommended).Take(3).ToList();
        var current = catalog.Items.FirstOrDefault(i => string.Equals(i.Key, currentKey, StringComparison.Ordinal));
        if (first.Count < 3 && current != null && !first.Contains(current)) first.Add(current);
        var left = catalog.Items.Where(i => !first.Contains(i)).ToList();
        while (first.Count < 3 && left.Count > 0)
        {
            var seen = first.Select(o => Glance(o.Own)).ToHashSet(StringComparer.Ordinal);
            var next = left.FirstOrDefault(o => !seen.Contains(Glance(o.Own))) ?? left[0];
            first.Add(next);
            left.Remove(next);
        }
        return first.Select(i => i.Key).ToList();
    }

    // 814: the words the gallery's Find box also looks in, by design: the kinds of business it is recommended for
    // (their names and examples) and its one-line description. The box suggested "trades" and found one design.
    public static Dictionary<string, string> SearchWords(SiteDesignCatalog catalog) => catalog.Items.ToDictionary(
        i => i.Key,
        i => string.Join(" ", DesignFamilies.All.Where(f => i.Own.Families.Contains(f.Key, StringComparer.Ordinal)).Select(f => f.Name + " " + f.Examples)
            .Append((i.Template.Description ?? string.Empty).Trim())).Trim(),
        StringComparer.Ordinal);

    // The builder says "rounded" where a template says "soft" (BuilderBeta.Look has always sent it so).
    public static string ButtonsWord(string? buttonStyle) => buttonStyle switch { "square" => "square", "pill" => "pill", _ => "rounded" };
    public static string ButtonStyle(string buttons) => buttons == "rounded" ? "soft" : buttons;

    // The site's look now, as a choice: where the builder's controls start (section 11, step 2a).
    public static SiteDesignChoice Current(AgentWebsite site, SiteDesignCatalog catalog)
    {
        var design = WebsiteTemplateDesign.FromTemplate(site.Template, Overrides(site));
        var header = WebsiteHeaderSettings.FromJson(site.HeaderSettingsJson);
        var key = site.Template != null && catalog.Find(site.Template.TemplateKey) != null ? site.Template.TemplateKey : string.Empty;
        return new SiteDesignChoice(key, design.AccentColor, design.BackgroundColor, design.FontFamily, design.HeadingFontSize, design.BodyFontSize,
            ButtonsWord(design.ButtonStyle), design.SectionSpacing, design.HeroStyle, header.Style, header.LogoPosition, header.LogoSize);
    }

    // A design with its own values and nothing of a site's, as a choice.
    public static SiteDesignChoice OwnChoice(SiteDesignOffer offer) => new(offer.Key, offer.Own.AccentColor, offer.Own.BackgroundColor,
        offer.Own.FontFamily, offer.Own.HeadingFontSize, offer.Own.BodyFontSize, ButtonsWord(offer.Own.ButtonStyle), offer.Own.SectionSpacing,
        offer.Own.HeroStyle, "standard", "left", "medium");

    public static AgentDesignOverrides Overrides(AgentWebsite site) => new()
    {
        ThemeColor = site.ThemeColor,
        FontFamily = site.FontFamilyOverride,
        HeadingFontSize = site.HeadingFontSizeOverride,
        BodyFontSize = site.BodyFontSizeOverride,
        BackgroundColor = site.BackgroundColorOverride,
        ButtonStyle = site.ButtonStyleOverride,
        SectionSpacing = site.SectionSpacingOverride,
        HeroStyle = site.HeroStyleOverride
    };

    // The font the site draws with now, as Current reports it to the builder. A site may hold a font from before the
    // four lists (an older or imported one, WebsiteFontChoices): the builder sends it back unchanged when the adviser
    // moves only a colour, so it is taken as the site's own and never as a new value.
    public static string PresentFont(AgentWebsite site) => WebsiteTemplateDesign.FromTemplate(site.Template, Overrides(site)).FontFamily;

    // Why a choice cannot be taken, in sentences for the adviser; empty when it can (section 2.1's table).
    // presentFont: the site's own font now (PresentFont), allowed beside the lists and the design's own.
    public static List<string> Problems(SiteDesignChoice choice, SiteDesignCatalog catalog, string? presentFont = null)
    {
        var problems = new List<string>();
        var offer = catalog.Find(choice.Template);
        if (offer == null)
        {
            problems.Add("The design chosen in the builder is no longer offered. Open the builder again and choose another design.");
            return problems;
        }
        if (!Colour.IsMatch(choice.Accent)) problems.Add("The design's accent colour is not a colour iPro can read (it must look like #1457d9).");
        if (!Colour.IsMatch(choice.Background)) problems.Add("The design's background colour is not a colour iPro can read (it must look like #f4f7fb).");
        if (!Fonts.Any(f => string.Equals(f.List, choice.Font, StringComparison.Ordinal)) && !string.Equals(choice.Font, offer.Own.FontFamily, StringComparison.Ordinal)
            && !(!string.IsNullOrEmpty(presentFont) && string.Equals(choice.Font, presentFont, StringComparison.Ordinal)))
            problems.Add("The design's font is not one of the fonts iPro offers.");
        if (choice.HeadingSize is < 14 or > 40) problems.Add("The design's heading size must be between 14 and 40 pixels.");
        if (choice.BodySize is < 12 or > 24) problems.Add("The design's text size must be between 12 and 24 pixels.");
        if (!Buttons.Contains(choice.Buttons, StringComparer.Ordinal)) problems.Add("The design's button shape is not one iPro offers.");
        if (!Spacings.Contains(choice.Spacing, StringComparer.Ordinal)) problems.Add("The design's spacing is not one iPro offers.");
        if (!HeroStyles.Contains(choice.HeroStyle, StringComparer.Ordinal) && !string.Equals(choice.HeroStyle, offer.Own.HeroStyle, StringComparison.Ordinal))
            problems.Add("The design's hero style is not one iPro offers.");
        if (!HeaderStyles.Contains(choice.HeaderStyle, StringComparer.Ordinal)) problems.Add("The design's header style is not one iPro offers.");
        if (!LogoPositions.Contains(choice.LogoPosition, StringComparer.Ordinal)) problems.Add("The design's logo position is not one iPro offers.");
        if (!LogoSizes.Contains(choice.LogoSize, StringComparer.Ordinal)) problems.Add("The design's logo size is not one iPro offers.");
        return problems;
    }

    // The site takes the design named, and each value that differs from that design's own is kept as the site's own
    // choice, as "Apply template defaults" followed by the adviser's changes does in My Website. The accent is always
    // written (AgentWebsite.ThemeColor is never empty and always wins over a template's accent). Of the header's
    // settings only the three of the choice are touched: its links, announcement bar and pop-up stay as they are.
    public static void Apply(AgentWebsite site, SiteDesignOffer offer, SiteDesignChoice choice)
    {
        var own = offer.Own;
        site.TemplateId = offer.Template.Id;
        site.ThemeColor = choice.Accent.ToLowerInvariant();
        site.BackgroundColorOverride = string.Equals(choice.Background, own.BackgroundColor, StringComparison.OrdinalIgnoreCase) ? string.Empty : choice.Background.ToLowerInvariant();
        site.FontFamilyOverride = string.Equals(choice.Font, own.FontFamily, StringComparison.Ordinal) ? string.Empty : choice.Font;
        site.HeadingFontSizeOverride = choice.HeadingSize == own.HeadingFontSize ? 0 : choice.HeadingSize;
        site.BodyFontSizeOverride = choice.BodySize == own.BodyFontSize ? 0 : choice.BodySize;
        var buttonStyle = ButtonStyle(choice.Buttons);
        site.ButtonStyleOverride = buttonStyle == own.ButtonStyle ? string.Empty : buttonStyle;
        site.SectionSpacingOverride = choice.Spacing == own.SectionSpacing ? string.Empty : choice.Spacing;
        site.HeroStyleOverride = choice.HeroStyle == own.HeroStyle ? string.Empty : choice.HeroStyle;

        var header = WebsiteHeaderSettings.FromJson(site.HeaderSettingsJson);
        if (header.Style != choice.HeaderStyle || header.LogoPosition != choice.LogoPosition || header.LogoSize != choice.LogoSize)
        {
            header.Style = choice.HeaderStyle;
            header.LogoPosition = choice.LogoPosition;
            header.LogoSize = choice.LogoSize;
            site.HeaderSettingsJson = header.ToJson();
        }
    }

    // What a choice changes on a site, in the words the review page shows; empty when it changes nothing.
    public static List<string> Changes(SiteDesignChoice now, SiteDesignChoice chosen, string nowName, string chosenName)
    {
        var changes = new List<string>();
        if (!string.Equals(now.Template, chosen.Template, StringComparison.Ordinal))
            changes.Add($"Design: from {(nowName.Length == 0 ? "the present one" : nowName)} to {chosenName}");
        if (!string.Equals(now.Accent, chosen.Accent, StringComparison.OrdinalIgnoreCase)) changes.Add($"Accent colour: from {now.Accent} to {chosen.Accent}");
        if (!string.Equals(now.Background, chosen.Background, StringComparison.OrdinalIgnoreCase)) changes.Add($"Background colour: from {now.Background} to {chosen.Background}");
        if (!string.Equals(now.Font, chosen.Font, StringComparison.Ordinal)) changes.Add($"Font: from {FontName(now.Font)} to {FontName(chosen.Font)}");
        if (now.HeadingSize != chosen.HeadingSize) changes.Add($"Heading size: from {now.HeadingSize} to {chosen.HeadingSize} pixels");
        if (now.BodySize != chosen.BodySize) changes.Add($"Text size: from {now.BodySize} to {chosen.BodySize} pixels");
        if (now.Buttons != chosen.Buttons) changes.Add($"Buttons: from {now.Buttons} to {chosen.Buttons}");
        if (now.Spacing != chosen.Spacing) changes.Add($"Spacing: from {now.Spacing} to {chosen.Spacing}");
        if (now.HeroStyle != chosen.HeroStyle) changes.Add($"Hero style: from {now.HeroStyle} to {chosen.HeroStyle}");
        if (now.HeaderStyle != chosen.HeaderStyle) changes.Add($"Header: from {now.HeaderStyle} to {chosen.HeaderStyle}");
        if (now.LogoPosition != chosen.LogoPosition) changes.Add($"Logo position: from {now.LogoPosition} to {chosen.LogoPosition}");
        if (now.LogoSize != chosen.LogoSize) changes.Add($"Logo size: from {now.LogoSize} to {chosen.LogoSize}");
        return changes;
    }

    // What a package's choice would change on the site as it is now, for the two review pages; empty when the
    // package chose no look, or one the site already has.
    public static async Task<List<string>> ChangesForAsync(IPRODbContext db, AgentWebsite site, SiteDesignChoice? chosen)
    {
        if (chosen == null) return new List<string>();
        var catalog = await CatalogAsync(db, null);
        var offer = catalog.Find(chosen.Template);
        if (offer == null) return new List<string>();
        return Changes(Current(site, catalog), chosen, (site.Template?.Name ?? string.Empty).Trim(), (offer.Template.Name ?? string.Empty).Trim());
    }

    // "Georgia" for "Georgia, 'Times New Roman', serif": the offered name, else the first font of the list.
    public static string FontName(string? list)
    {
        var value = (list ?? string.Empty).Trim();
        foreach (var (name, offered) in Fonts)
        {
            if (string.Equals(offered, value, StringComparison.Ordinal)) return name;
        }
        var first = value.Split(',')[0].Trim().Trim('\'', '"').Trim();
        return first.Length == 0 ? "the design's own" : first;
    }

    // How a site would look with a choice: the `look` of section 11, step 2 (BuilderBeta.Look works it out, on a
    // copy of the site's row that is never saved, so there is one place that knows how a look is made).
    public static Dictionary<string, object> LookFor(AgentWebsite site, SiteDesignOffer offer, SiteDesignChoice choice)
    {
        var copy = new AgentWebsite
        {
            Template = offer.Template,
            TemplateId = offer.Template.Id,
            ThemeColor = site.ThemeColor,
            HeaderSettingsJson = site.HeaderSettingsJson,
            FooterSettingsJson = site.FooterSettingsJson,
            SiteTitle = site.SiteTitle
        };
        Apply(copy, offer, choice);
        copy.Template = offer.Template;
        return WithChoice(BuilderBeta.Look(copy), choice);
    }

    // One of `designs.items[]`: the design with its own values (no site's choices, no header of a site).
    public static Dictionary<string, object> Item(SiteDesignOffer offer)
    {
        var choice = OwnChoice(offer);
        var copy = new AgentWebsite { Template = offer.Template, TemplateId = offer.Template.Id };
        Apply(copy, offer, choice);
        copy.Template = offer.Template;
        var look = BuilderBeta.Look(copy);
        look.Remove("headerClass");
        look["spacing"] = choice.Spacing;
        look["heroStyle"] = choice.HeroStyle;
        return new Dictionary<string, object>
        {
            ["key"] = offer.Key,
            ["name"] = Clip((offer.Template.Name ?? string.Empty).Trim(), MaxNameLength),
            ["recommended"] = offer.Recommended,
            ["layout"] = SiteHandoverBuilder.ThemeFor(offer.Own.Renderer),
            ["look"] = look
        };
    }

    // `designs` of section 11, step 2a.
    public static Dictionary<string, object> Designs(SiteDesignCatalog catalog) => new()
    {
        ["fonts"] = Fonts.Select(f => new Dictionary<string, string> { ["name"] = f.Name, ["list"] = f.List }).ToList(),
        ["items"] = catalog.Items.Select(Item).ToList()
    };

    // The six values step 2a adds to a `look`, so the builder's controls start where the site stands.
    public static Dictionary<string, object> WithChoice(Dictionary<string, object> look, SiteDesignChoice choice)
    {
        look["template"] = choice.Template;
        look["spacing"] = choice.Spacing;
        look["heroStyle"] = choice.HeroStyle;
        look["headerStyle"] = choice.HeaderStyle;
        look["logoPosition"] = choice.LogoPosition;
        look["logoSize"] = choice.LogoSize;
        return look;
    }

    public static readonly string[] ChoiceKeys = { "template", "accent", "background", "font", "headingSize", "bodySize", "buttons", "spacing", "heroStyle", "headerStyle", "logoPosition", "logoSize" };
    public const int MaxChoiceJsonLength = 2000;

    // A `design` object on its own, as the builder posts one to ask how a choice looks (section 11, step 2a): exactly
    // the twelve keys, each of its kind. Null, with a sentence, when it is not that. Whether the values are ones iPro
    // offers is Problems' to say.
    public static SiteDesignChoice? ReadChoice(string? json, out string problem)
    {
        problem = "The design could not be read.";
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxChoiceJsonLength) return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json, new System.Text.Json.JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            var members = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!ChoiceKeys.Contains(property.Name, StringComparer.Ordinal) || !members.TryAdd(property.Name, property.Value)) return null;
            }
            if (members.Count != ChoiceKeys.Length) return null;
            string? Word(string key) => members[key].ValueKind == System.Text.Json.JsonValueKind.String ? members[key].GetString() : null;
            int? Size(string key) => members[key].ValueKind == System.Text.Json.JsonValueKind.Number && members[key].TryGetInt32(out var number) ? number : null;
            var words = new[] { "template", "accent", "background", "font", "buttons", "spacing", "heroStyle", "headerStyle", "logoPosition", "logoSize" }
                .ToDictionary(k => k, Word, StringComparer.Ordinal);
            var heading = Size("headingSize");
            var body = Size("bodySize");
            if (words.Values.Any(w => w == null) || heading == null || body == null) return null;
            problem = string.Empty;
            return new SiteDesignChoice(words["template"]!, words["accent"]!, words["background"]!, words["font"]!, heading.Value, body.Value,
                words["buttons"]!, words["spacing"]!, words["heroStyle"]!, words["headerStyle"]!, words["logoPosition"]!, words["logoSize"]!);
        }
        catch (System.Text.Json.JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
