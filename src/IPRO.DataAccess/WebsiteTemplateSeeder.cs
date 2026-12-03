using System.Linq;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace IPRO.DataAccess;

// Guarded by SeedGuard: check-then-insert on TemplateKey, run by both apps against the same database
// from the same push. Duplicated templates would show every agent the same design twice in the
// picker, and the IsDefault election below ("default if nobody else is default") can elect two
// defaults when both processes evaluate it against the same empty table.
public static class WebsiteTemplateSeeder
{
    public const string DefaultTemplateName = "Professional Adviser";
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
            if (!templates.Any(t => t.TemplateKey == DefaultTemplateKey || t.Name == DefaultTemplateName))
            {
                var defaultTemplate = CreateDefaultTemplate();
                defaultTemplate.IsDefault = !templates.Any(t => t.IsDefault);
                db.WebsiteTemplates.Add(defaultTemplate);
            }
            putIn.Add(DefaultTemplateKey);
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
        await db.SaveChangesAsync();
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
