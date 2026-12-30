using System.Linq;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace IPRO.DataAccess;

// Guarded by SeedGuard: check-then-insert on TemplateKey, run by both apps against the same database
// from the same push. Duplicated templates would show every agent the same design twice in the
// picker, and the IsDefault election below ("default if nobody else is default") can elect two
// defaults when both processes evaluate it against the same empty table.
public static class WebsiteTemplateSeeder
{
    // 816 (decision 90, the owner 2026-12-29: "The simplest fix is a neutral" name, and "Sure" to this one): the design
    // every new account starts on read "Professional Adviser" on a plumber's and a salon's screen.
    public const string DefaultTemplateName = "Modern Professional";
    public const string EarlierDefaultTemplateName = "Professional Adviser";
    public const string RenamedDefaultFixUp = "WebsiteTemplates:modern-professional-name";   // SeedLedger.FixUps
    public const string DefaultTemplateKey = "modern-professional";
    public const string ClassicSidebarTemplateKey = "classic-sidebar";
    public const string EditorialVisualTemplateKey = "editorial-visual";

    public static async Task SeedAsync(IPRODbContext db, ILogger? logger = null)
    {
        await SeedGuard.RunAsync(db, "WebsiteTemplates", logger, () => SeedCoreAsync(db));
    }

    private static async Task SeedCoreAsync(IPRODbContext db)
    {
        var templates = await db.WebsiteTemplates.ToListAsync();
        // 683 (audit 2026-11-26, D02-03): each of the three templates iPro ships was put back whenever its key was
        // not in the table, at every start of either app. One SuperAdmin had deleted returned at the next release,
        // and one whose key it had changed got the original back beside it. Each is now put in ONCE and recorded
        // (SeedLedger): a recorded template is left alone, there or not. One not recorded yet is recorded as it
        // stands when it is already there, and put in and recorded when it is missing (all three at the first start
        // after this was built; afterwards only a template a later release adds).
        var recorded = await SeedLedger.RecordedAsync(db, SeedLedger.Templates);
        var putIn = new System.Collections.Generic.List<string>();
        if (!recorded.Contains(DefaultTemplateKey))
        {
            if (!templates.Any(t => t.TemplateKey == DefaultTemplateKey || t.Name == DefaultTemplateName || t.Name == EarlierDefaultTemplateName))
            {
                var defaultTemplate = CreateDefaultTemplate();
                defaultTemplate.IsDefault = !templates.Any(t => t.IsDefault);
                db.WebsiteTemplates.Add(defaultTemplate);
            }
            putIn.Add(DefaultTemplateKey);
        }

        // 816: the starting design that still has its shipped name gets the neutral one. ONCE, and recorded as the
        // other one-time corrections are (SeedLedger.FixUps): a name SuperAdmin gave it, before or after, stands.
        // Only the name changes; no website does. Saved by the save at the end of this step.
        if (!(await SeedLedger.RecordedAsync(db, SeedLedger.FixUps)).Contains(RenamedDefaultFixUp))
        {
            foreach (var shippedName in templates.Where(t => t.TemplateKey == DefaultTemplateKey && t.Name == EarlierDefaultTemplateName))
                shippedName.Name = DefaultTemplateName;
            SeedLedger.Record(db, SeedLedger.FixUps, new[] { RenamedDefaultFixUp });
        }

        if (!recorded.Contains(ClassicSidebarTemplateKey))
        {
            if (!templates.Any(t => t.TemplateKey == ClassicSidebarTemplateKey))
            {
                db.WebsiteTemplates.Add(CreateClassicSidebarTemplate());
            }
            putIn.Add(ClassicSidebarTemplateKey);
        }

        if (!recorded.Contains(EditorialVisualTemplateKey))
        {
            if (!templates.Any(t => t.TemplateKey == EditorialVisualTemplateKey))
            {
                db.WebsiteTemplates.Add(CreateEditorialVisualTemplate());
            }
            putIn.Add(EditorialVisualTemplateKey);
        }
        // 808 (decisions 79 to 83): the designs iPro ships beyond the first three. Each is data only (a layout iPro
        // already draws, with its own colours, font and shapes, and the kinds of business it is recommended for),
        // put in ONCE and recorded like the three above, so one SuperAdmin renames, changes or removes stays so.
        foreach (var shipped in ShippedDesigns808)
        {
            if (recorded.Contains(shipped.Key)) continue;
            if (!templates.Any(t => t.TemplateKey == shipped.Key)) db.WebsiteTemplates.Add(Create808(shipped));
            putIn.Add(shipped.Key);
        }

        // Written by the save at the end of this step, together with the templates themselves.
        SeedLedger.Record(db, SeedLedger.Templates, putIn);

        foreach (var template in templates.Where(t => string.IsNullOrWhiteSpace(t.TemplateKey)))
        {
            template.TemplateKey = NormalizeTemplateKey(template.Name);
        }

        // Backfill: a Classic Sidebar row seeded before SidebarPosition existed won't have it in its
        // LayoutJson, so FromTemplate would silently fall back to "none" instead of the new "left" default.
        // 683 (audit 2026-11-26, TODO 712): it also turned a sidebar SuperAdmin had set to "none" back on at every
        // start. Only a LayoutJson with no sidebarPosition at all is filled in now; a saved "none" is a choice. The
        // step that made a template the default again when SuperAdmin had un-ticked the last one is gone too: a
        // first start still makes the shipped template the default (above), and a site falls back without one.
        foreach (var template in templates.Where(t => t.TemplateKey == ClassicSidebarTemplateKey && !HasSidebarPosition(t.LayoutJson)))
        {
            var design = WebsiteTemplateDesign.FromTemplate(template);
            if (design.SidebarPosition == "none")
            {
                design.SidebarPosition = "left";
                template.LayoutJson = design.ToLayoutJson();
            }
        }
        // 808: the three first designs say whom they are recommended for, once: only a LayoutJson that has no
        // "families" at all is filled in, so an empty list SuperAdmin saved is a choice and stays. After the
        // sidebar backfill above (rewriting the data first would write "sidebarPosition": "none" and the
        // backfill would then leave it), and for the ones this very start puts in as well.
        // (one put in by this start is made with an empty list, which is nobody's choice yet).
        var firstStart = db.ChangeTracker.Entries<WebsiteTemplate>().Where(e => e.State == EntityState.Added).Select(e => e.Entity)
            .Where(t => WebsiteTemplateDesign.FromTemplate(t).Families.Count == 0).ToList();
        foreach (var template in templates.Where(t => !HasFamilies(t.LayoutJson)).Concat(firstStart).Where(t => FirstFamilies.ContainsKey(t.TemplateKey)).ToList())
        {
            var design = WebsiteTemplateDesign.FromTemplate(template);
            design.Families = FirstFamilies[template.TemplateKey].ToList();
            template.LayoutJson = design.ToLayoutJson();
        }
        await db.SaveChangesAsync();
    }

    // 808: one shipped design, as data. The header and banner arrangement follow the layout (ForLayout below).
    public sealed record Shipped808(string Key, string Name, string Description, string Renderer, string Accent, string Background,
        string Font, string Buttons, string Spacing, string Hero, string[] Families);

    // The first trade designs (decision 82's six families), My Website's three former Themes (decision 83) and the
    // builder's four planning designs re-made as a look (decision 81; Private Brief is a light page here, because a
    // dark background does not make a dark site on today's layouts). Colours keep white text readable on the accent.
    public static readonly IReadOnlyList<Shipped808> ShippedDesigns808 = new Shipped808[]
    {
        new("trades-bold", "Trades Bold", "Strong and direct, with a warm call-us colour. For trades people who want the phone to ring.", "modern-professional", "#c2410c", "#fff8f3", "'Segoe UI', Arial, Helvetica, sans-serif", "square", "comfortable", "bright", new[] { "home-trades", "building" }),
        new("service-blue", "Service Blue", "Clean and dependable in workwear blue. For service calls and repairs.", "modern-professional", "#0b5cab", "#f3f7fc", "Arial, Helvetica, sans-serif", "soft", "comfortable", "light", new[] { "home-trades" }),
        new("on-call", "On Call", "A side menu and a plain, practical page in emergency red. Every service one click away.", "classic-sidebar", "#b42318", "#faf7f5", "'Segoe UI', Arial, Helvetica, sans-serif", "square", "compact", "classic", new[] { "home-trades" }),
        new("craftsman", "Craftsman", "Warm timber tones and a serif heading. For builders, carpenters and renovators.", "classic-sidebar", "#8a5a2b", "#f7f2e9", "Georgia, 'Times New Roman', serif", "square", "comfortable", "classic", new[] { "building" }),
        new("blueprint", "Blueprint", "Drawing-office blue on a cool grey page. Precise and solid.", "modern-professional", "#1f4e79", "#f4f6f8", "Arial, Helvetica, sans-serif", "square", "comfortable", "clean", new[] { "building", "offices" }),
        new("fresh-green", "Fresh Green", "Bright and open in garden green. For landscaping, cleaning and property care.", "modern-professional", "#276749", "#f3f9f4", "'Segoe UI', Arial, Helvetica, sans-serif", "soft", "spacious", "bright", new[] { "outdoor" }),
        new("clear-sky", "Clear Sky", "A large picture and airy blue-green. For outdoor and seasonal work.", "editorial-visual", "#0e7490", "#f4fafb", "Arial, Helvetica, sans-serif", "pill", "spacious", "clean", new[] { "outdoor" }),
        new("calm-care", "Calm Care", "Light, quiet and clean in a soft teal. For clinics and practices.", "modern-professional", "#0f766e", "#f4fbfa", "'Segoe UI', Arial, Helvetica, sans-serif", "pill", "spacious", "light", new[] { "health" }),
        new("warm-welcome", "Warm Welcome", "A large picture, a serif heading and a warm clay colour. For studios and personal care.", "editorial-visual", "#b4533c", "#fbf6f1", "Georgia, 'Times New Roman', serif", "pill", "spacious", "clean", new[] { "health", "creative" }),
        new("heritage-green", "Heritage Green", "Serif on warm sage paper. Established and trustworthy.", "modern-professional", "#1f6b4d", "#f6f8f4", "Georgia, 'Times New Roman', serif", "soft", "comfortable", "classic", new[] { "offices" }),
        new("modern-minimal", "Modern Minimal", "Clean sans, bright white and generous space.", "modern-professional", "#0369a1", "#fafafa", "'Segoe UI', Arial, Helvetica, sans-serif", "pill", "spacious", "light", new[] { "offices", "creative" }),
        new("classic-navy", "Classic Navy", "Traditional serif in navy and white. Formal.", "modern-professional", "#1b3a5c", "#ffffff", "'Times New Roman', Times, serif", "square", "comfortable", "gradient", new[] { "offices" }),
        new("planning-desk", "Planning Desk", "Deep green with a serif heading. Calm and considered, for advice given across a desk.", "modern-professional", "#275c48", "#eef2ed", "Georgia, 'Times New Roman', serif", "soft", "comfortable", "bright", new[] { "offices" }),
        new("evidence-first", "Evidence First", "Charcoal on white, compact and factual. The numbers speak first.", "modern-professional", "#272c30", "#ffffff", "Arial, Helvetica, sans-serif", "square", "compact", "light", new[] { "offices" }),
        new("local-counsel", "Local Counsel", "A side menu and a friendly green-grey page. A neighbourhood office.", "classic-sidebar", "#2f6f5e", "#f0f5f3", "Arial, Helvetica, sans-serif", "soft", "comfortable", "classic", new[] { "offices" }),
        new("private-brief", "Private Brief", "A large picture and a quiet sage page with serif headings. Discreet.", "editorial-visual", "#4f5d43", "#f2f4ed", "Georgia, 'Times New Roman', serif", "pill", "spacious", "clean", new[] { "offices" }),
        new("studio", "Studio", "A large picture and a rich berry accent with serif headings. For work that is shown.", "editorial-visual", "#9d174d", "#fbf7f8", "Georgia, 'Times New Roman', serif", "pill", "spacious", "classic", new[] { "creative" }),
        new("gallery", "Gallery", "Light and modern with a violet accent. For designers and planners.", "modern-professional", "#6d28d9", "#faf8ff", "'Segoe UI', Arial, Helvetica, sans-serif", "pill", "spacious", "bright", new[] { "creative" }),
    };

    // Whom the three first designs are recommended for (filled in once, see SeedCoreAsync).
    public static readonly IReadOnlyDictionary<string, string[]> FirstFamilies = new Dictionary<string, string[]>
    {
        [DefaultTemplateKey] = new[] { DesignFamilies.Offices },
        [ClassicSidebarTemplateKey] = new[] { DesignFamilies.Offices },
        [EditorialVisualTemplateKey] = new[] { DesignFamilies.Creative },
    };

    public static WebsiteTemplate Create808(Shipped808 d)
    {
        var (header, heroLayout, sidebar) = d.Renderer switch
        {
            "classic-sidebar" => ("sidebar", "split", "left"),
            "editorial-visual" => ("overlay", "image-left", "none"),
            _ => ("light", "split", "none")
        };
        return new WebsiteTemplate
        {
            TemplateKey = d.Key,
            Name = d.Name,
            Description = d.Description,
            BusinessType = string.Empty,
            PreviewImageUrl = string.Empty,
            LayoutJson = new WebsiteTemplateDesign
            {
                Renderer = d.Renderer,
                AccentColor = d.Accent,
                BackgroundColor = d.Background,
                FontFamily = d.Font,
                HeaderStyle = header,
                HeroLayout = heroLayout,
                HeroStyle = d.Hero,
                SectionSpacing = d.Spacing,
                ButtonStyle = d.Buttons,
                SidebarPosition = sidebar,
                Families = d.Families.ToList()
            }.ToLayoutJson(),
            IsActive = true,
            IsDefault = false,
            CreatedAt = DateTime.UtcNow
        };
    }

    private static bool HasFamilies(string? layoutJson)
    {
        if (string.IsNullOrWhiteSpace(layoutJson)) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(layoutJson);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && document.RootElement.TryGetProperty("families", out _);
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    public static WebsiteTemplate CreateDefaultTemplate() => new()
    {
        TemplateKey = DefaultTemplateKey,
        Name = DefaultTemplateName,
        Description = "Clean professional website template for agent public sites.",
        BusinessType = string.Empty,
        PreviewImageUrl = string.Empty,
        LayoutJson = new WebsiteTemplateDesign
        {
            Renderer = "modern-professional",
            AccentColor = "#1457d9",
            BackgroundColor = "#f4f7fb",
            FontFamily = "'Segoe UI', Arial, Helvetica, sans-serif",
            HeaderStyle = "light",
            HeroLayout = "split",
            SectionSpacing = "spacious",
            ButtonStyle = "soft"
        }.ToLayoutJson(),
        IsActive = true,
        IsDefault = true,
        CreatedAt = DateTime.UtcNow
    };

    public static WebsiteTemplate CreateClassicSidebarTemplate() => new()
    {
        TemplateKey = ClassicSidebarTemplateKey,
        Name = "Classic Sidebar",
        Description = "Modernized version of the legacy template 14 layout with top navigation, banner, main content, and a right profile sidebar.",
        BusinessType = string.Empty,
        PreviewImageUrl = string.Empty,
        LayoutJson = new WebsiteTemplateDesign
        {
            Renderer = "classic-sidebar",
            AccentColor = "#315b46",
            BackgroundColor = "#f5f3ed",
            FontFamily = "Georgia, 'Times New Roman', serif",
            HeaderStyle = "sidebar",
            HeroLayout = "split",
            SectionSpacing = "comfortable",
            ButtonStyle = "square",
            SidebarPosition = "left"
        }.ToLayoutJson(),
        IsActive = true,
        IsDefault = false,
        CreatedAt = DateTime.UtcNow
    };

    public static WebsiteTemplate CreateEditorialVisualTemplate() => new()
    {
        TemplateKey = EditorialVisualTemplateKey,
        Name = "Editorial Visual",
        Description = "Image-led editorial presentation with generous typography and focused calls to action.",
        BusinessType = string.Empty,
        PreviewImageUrl = string.Empty,
        LayoutJson = new WebsiteTemplateDesign
        {
            Renderer = "editorial-visual",
            AccentColor = "#b42318",
            BackgroundColor = "#f7f5f0",
            FontFamily = "Georgia, 'Times New Roman', serif",
            HeaderStyle = "overlay",
            HeroLayout = "image-left",
            SectionSpacing = "spacious",
            ButtonStyle = "pill"
        }.ToLayoutJson(),
        IsActive = true,
        IsDefault = false,
        CreatedAt = DateTime.UtcNow
    };

    private static bool HasSidebarPosition(string? layoutJson)
    {
        if (string.IsNullOrWhiteSpace(layoutJson)) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(layoutJson);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && document.RootElement.TryGetProperty("sidebarPosition", out _);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static string NormalizeTemplateKey(string name)
    {
        var value = string.IsNullOrWhiteSpace(name) ? "template" : name.Trim().ToLowerInvariant();
        var chars = value.Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }
}
