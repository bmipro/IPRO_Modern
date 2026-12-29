using System.Linq;
using System.Text.Json;

namespace IPRO.Entities;

public class WebsiteTemplateDesign
{
    public string Renderer { get; set; } = "modern-professional";
    public string AccentColor { get; set; } = "#1457d9";
    public string BackgroundColor { get; set; } = "#f4f7fb";
    public string FontFamily { get; set; } = "Arial, Helvetica, sans-serif";
    public int HeadingFontSize { get; set; } = 22;
    public int BodyFontSize { get; set; } = 17;
    public string HeroStyle { get; set; } = "gradient";
    public string HeaderStyle { get; set; } = "light";
    public string HeroLayout { get; set; } = "split";
    public string SectionSpacing { get; set; } = "spacious";
    public string ButtonStyle { get; set; } = "soft";
    public string SidebarPosition { get; set; } = "none";
    public int Version { get; set; } = 1;
    // 808 (decision 82): the kinds of business this design is recommended for (DesignFamilies keys). A label and an
    // order in the gallery, never a limit. Empty: recommended to nobody in particular.
    public System.Collections.Generic.List<string> Families { get; set; } = new();
    // 811: the key of the template this design was read from ("" when it was read from none). Set by FromTemplate
    // only; it is not part of a design's own data (ToLayoutJson leaves it out).
    public string TemplateKey { get; private set; } = string.Empty;

    public static WebsiteTemplateDesign FromTemplate(WebsiteTemplate? template, AgentDesignOverrides? overrides = null)
    {
        var design = new WebsiteTemplateDesign
        {
            Renderer = NormalizeRenderer(template?.TemplateKey),
            TemplateKey = (template?.TemplateKey ?? string.Empty).Trim()
        };

        if (string.IsNullOrWhiteSpace(template?.LayoutJson))
        {
            return ApplyOverrides(design, overrides);
        }

        try
        {
            using var document = JsonDocument.Parse(template.LayoutJson);
            var root = document.RootElement;

            if (TryGetString(root, "renderer", out var renderer))
            {
                design.Renderer = NormalizeRenderer(renderer);
            }

            if (TryGetString(root, "accentColor", out var accentColor))
            {
                design.AccentColor = NormalizeColor(accentColor, design.AccentColor);
            }

            if (TryGetString(root, "backgroundColor", out var backgroundColor))
            {
                design.BackgroundColor = NormalizeColor(backgroundColor, design.BackgroundColor);
            }

            if (TryGetString(root, "fontFamily", out var fontFamily) && !string.IsNullOrWhiteSpace(fontFamily))
            {
                design.FontFamily = fontFamily.Trim();
            }

            if (root.TryGetProperty("headingFontSize", out var headingSizeElement) &&
                headingSizeElement.ValueKind == JsonValueKind.Number &&
                headingSizeElement.TryGetInt32(out var headingSize))
            {
                design.HeadingFontSize = Math.Clamp(headingSize, 14, 40);
            }

            if (root.TryGetProperty("bodyFontSize", out var bodySizeElement) &&
                bodySizeElement.ValueKind == JsonValueKind.Number &&
                bodySizeElement.TryGetInt32(out var bodySize))
            {
                design.BodyFontSize = Math.Clamp(bodySize, 12, 24);
            }

            if (TryGetString(root, "heroStyle", out var heroStyle) && !string.IsNullOrWhiteSpace(heroStyle))
            {
                design.HeroStyle = heroStyle.Trim().ToLowerInvariant();
            }

            if (TryGetString(root, "headerStyle", out var headerStyle))
            {
                design.HeaderStyle = NormalizeOption(headerStyle, new[] { "light", "dark", "overlay", "sidebar" }, design.HeaderStyle);
            }

            if (TryGetString(root, "heroLayout", out var heroLayout))
            {
                design.HeroLayout = NormalizeOption(heroLayout, new[] { "split", "centered", "image-left" }, design.HeroLayout);
            }

            if (TryGetString(root, "sectionSpacing", out var sectionSpacing))
            {
                design.SectionSpacing = NormalizeOption(sectionSpacing, new[] { "compact", "comfortable", "spacious" }, design.SectionSpacing);
            }

            if (TryGetString(root, "buttonStyle", out var buttonStyle))
            {
                design.ButtonStyle = NormalizeOption(buttonStyle, new[] { "square", "soft", "pill" }, design.ButtonStyle);
            }

            if (TryGetString(root, "sidebarPosition", out var sidebarPosition))
            {
                design.SidebarPosition = NormalizeOption(sidebarPosition, new[] { "none", "left", "right" }, design.SidebarPosition);
            }

            if (root.TryGetProperty("families", out var familiesElement) && familiesElement.ValueKind == JsonValueKind.Array)
            {
                design.Families = DesignFamilies.Clean(familiesElement.EnumerateArray()
                    .Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString()));
            }

            if (root.TryGetProperty("version", out var versionElement) &&
                versionElement.ValueKind == JsonValueKind.Number &&
                versionElement.TryGetInt32(out var version))
            {
                design.Version = Math.Max(1, version);
            }
        }
        catch (JsonException)
        {
            // A bad JSON value should not take down a public website. The admin UI validates and rewrites this later.
        }

        return ApplyOverrides(design, overrides);
    }

    // An agent's saved design choices are intentional per-site overrides of the template preset.
    private static WebsiteTemplateDesign ApplyOverrides(WebsiteTemplateDesign design, AgentDesignOverrides? overrides)
    {
        if (overrides == null) return design;

        if (!string.IsNullOrWhiteSpace(overrides.ThemeColor))
        {
            design.AccentColor = NormalizeColor(overrides.ThemeColor, design.AccentColor);
        }

        if (!string.IsNullOrWhiteSpace(overrides.FontFamily))
        {
            design.FontFamily = overrides.FontFamily.Trim();
        }

        if (overrides.HeadingFontSize is > 0)
        {
            design.HeadingFontSize = Math.Clamp(overrides.HeadingFontSize.Value, 14, 40);
        }

        if (overrides.BodyFontSize is > 0)
        {
            design.BodyFontSize = Math.Clamp(overrides.BodyFontSize.Value, 12, 24);
        }

        if (!string.IsNullOrWhiteSpace(overrides.BackgroundColor))
        {
            design.BackgroundColor = NormalizeColor(overrides.BackgroundColor, design.BackgroundColor);
        }

        if (!string.IsNullOrWhiteSpace(overrides.ButtonStyle))
        {
            design.ButtonStyle = NormalizeOption(overrides.ButtonStyle, new[] { "square", "soft", "pill" }, design.ButtonStyle);
        }

        if (!string.IsNullOrWhiteSpace(overrides.SectionSpacing))
        {
            design.SectionSpacing = NormalizeOption(overrides.SectionSpacing, new[] { "compact", "comfortable", "spacious" }, design.SectionSpacing);
        }

        if (!string.IsNullOrWhiteSpace(overrides.HeroStyle))
        {
            design.HeroStyle = NormalizeOption(overrides.HeroStyle, new[] { "gradient", "clean", "classic", "bright", "light" }, design.HeroStyle);
        }

        if (!string.IsNullOrWhiteSpace(overrides.SidebarPosition))
        {
            design.SidebarPosition = NormalizeOption(overrides.SidebarPosition, new[] { "none", "left", "right" }, design.SidebarPosition);
        }

        return design;
    }

    // 808 (the owner, 2026-12-27: "When I reduce the font size for heading size I dont see it live changing"): Heading
    // size used to reach the section headings only; the big banner heading kept its own fixed size, and on Classic
    // and Editorial its own fixed font. The banner heading now grows and shrinks with Heading size (its own size
    // times this scale: 1 at a design's usual 22), and when the adviser chose a font of their own the headings take
    // it too (HeadingFallbackFont says what they draw with otherwise). Written into a page's style as it is: numbers,
    // and a font list held to its shape (CssFontList).
    // 811: the scale is held between 0.85 and 1.35 (it was 0.7 to 1.5). It is the BANNER heading's alone (the
    // section headings follow --heading-font-size), and a site that kept a Heading size of 40 had a 96 pixel banner
    // heading on the Modern layout; at 1.35 the largest is 86.
    public const int UsualHeadingSize = 22;
    public const double BannerScaleMin = 0.85, BannerScaleMax = 1.35;
    public static double BannerScale(int headingSize) =>
        Math.Clamp((headingSize <= 0 ? UsualHeadingSize : headingSize) / (double)UsualHeadingSize, BannerScaleMin, BannerScaleMax);

    public static string HeadingVars(int headingSize, string? chosenFont)
    {
        var vars = "--heading-scale: " + BannerScale(headingSize).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + ";";
        if (!string.IsNullOrWhiteSpace(chosenFont)) vars += " --site-heading-font: " + CssFontList.Safe(chosenFont) + ";";
        return vars;
    }

    // 811: the font a layout's headings draw with when the site chose no font of its own (--site-heading-font is
    // then not written, and the Classic and Editorial layouts fall back to `layoutFont`, Georgia). For the three
    // designs iPro began with that is their look since they were made, and it stays exactly as it is; a design read
    // from no template keeps it too. Every other design's headings follow the design's own font, as its drawing in
    // the gallery shows (Clear Sky, On Call and Local Counsel are sans-serif designs and drew Georgia headings).
    // The design's font is held to the shape of a font list (CssFontList), as everything written into a style is.
    public static readonly string[] OriginalDesignKeys = { "modern-professional", "classic-sidebar", "editorial-visual" };
    // The eighteen designs shipped with 808 (WebsiteTemplateSeeder.ShippedDesigns808; a test keeps the two lists the same).
    public static readonly string[] OwnHeadingFontKeys =
    {
        "trades-bold", "service-blue", "on-call", "craftsman", "blueprint", "fresh-green", "clear-sky", "calm-care", "warm-welcome",
        "heritage-green", "modern-minimal", "classic-navy", "planning-desk", "evidence-first", "local-counsel", "private-brief", "studio", "gallery"
    };

    public static string HeadingFallbackFont(string? templateKey, string? designFont, string layoutFont)
    {
        var key = (templateKey ?? string.Empty).Trim();
        // 811 (the second read of the batch): by the list of designs made with this rule in mind, not "every design
        // but three". A design SuperAdmin made earlier on the Classic or Editorial layout, in use by a live site,
        // keeps the headings it has always had.
        if (key.Length == 0 || !OwnHeadingFontKeys.Contains(key, StringComparer.OrdinalIgnoreCase)) return layoutFont;
        return CssFontList.Safe(designFont);
    }

    // For a design read from its template alone (no site's choices over it): FontFamily is then the design's own.
    public string HeadingFallback(string layoutFont) => HeadingFallbackFont(TemplateKey, FontFamily, layoutFont);

    public string ToLayoutJson() => JsonSerializer.Serialize(new
    {
        renderer = Renderer,
        accentColor = AccentColor,
        backgroundColor = BackgroundColor,
        fontFamily = FontFamily,
        headingFontSize = HeadingFontSize,
        bodyFontSize = BodyFontSize,
        heroStyle = HeroStyle,
        headerStyle = HeaderStyle,
        heroLayout = HeroLayout,
        sectionSpacing = SectionSpacing,
        buttonStyle = ButtonStyle,
        sidebarPosition = SidebarPosition,
        families = DesignFamilies.Clean(Families),
        version = Math.Max(1, Version)
    }, new JsonSerializerOptions { WriteIndented = true });

    private static bool TryGetString(JsonElement root, string propertyName, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString() ?? string.Empty;
        return true;
    }

    private static string NormalizeRenderer(string? renderer)
    {
        var value = renderer?.Trim().ToLowerInvariant() ?? string.Empty;
        if (value.Contains("editorial", StringComparison.OrdinalIgnoreCase))
        {
            return "editorial-visual";
        }

        return value.Contains("classic", StringComparison.OrdinalIgnoreCase)
            ? "classic-sidebar"
            : "modern-professional";
    }

    private static string NormalizeOption(string? value, IEnumerable<string> allowed, string fallback)
    {
        var normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return allowed.Contains(normalized, StringComparer.OrdinalIgnoreCase) ? normalized : fallback;
    }

    private static string NormalizeColor(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var color = value.Trim();
        if (color.Length == 7 && color[0] == '#' && color.Skip(1).All(Uri.IsHexDigit))
        {
            return color;
        }

        return fallback;
    }
}

public record AgentDesignOverrides
{
    public string? ThemeColor { get; init; }
    public string? FontFamily { get; init; }
    public int? HeadingFontSize { get; init; }
    public int? BodyFontSize { get; init; }
    public string? BackgroundColor { get; init; }
    public string? ButtonStyle { get; init; }
    public string? SectionSpacing { get; init; }
    public string? HeroStyle { get; init; }
    public string? SidebarPosition { get; init; }
}
