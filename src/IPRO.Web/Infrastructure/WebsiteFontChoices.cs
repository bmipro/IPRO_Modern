namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W08-10): the four fonts of My Website's Font Family list, and which one the list shows as
// chosen. Each option used to be marked chosen when the saved value merely contained a name, so Editorial Serif
// ("Georgia, 'Times New Roman', serif") marked Times New Roman too; the browser keeps the last one, and the next save
// of any setting changed the site's font. The whole value decides now; a value saved some other way (an older or
// imported font) falls back to the one font whose name it starts with, never to two.
public static class WebsiteFontChoices
{
    public const string CleanSans = "Arial, Helvetica, sans-serif";
    public const string EditorialSerif = "Georgia, 'Times New Roman', serif";
    public const string ModernUi = "'Segoe UI', Arial, Helvetica, sans-serif";
    public const string TimesNewRoman = "'Times New Roman', Times, serif";

    // 808: every font iPro offers (IPRO.Entities.SiteFonts): the four a device has, then the ones iPro serves.
    private static readonly string[] All = IPRO.Entities.SiteFonts.All.Select(f => f.List).ToArray();

    // The option to mark chosen for a saved value; "" for none (the list then shows "Match template default").
    public static string Selected(string? saved)
    {
        var value = (saved ?? string.Empty).Trim();
        if (value.Length == 0) return string.Empty;
        foreach (var option in All)
        {
            if (string.Equals(option, value, StringComparison.OrdinalIgnoreCase)) return option;
        }

        // The first font named in the value is the one a browser uses.
        var first = value.Split(',')[0].Trim().Trim('\'', '"').Trim();
        if (first.StartsWith("Georgia", StringComparison.OrdinalIgnoreCase)) return EditorialSerif;
        if (first.StartsWith("Segoe", StringComparison.OrdinalIgnoreCase)) return ModernUi;
        if (first.StartsWith("Times", StringComparison.OrdinalIgnoreCase)) return TimesNewRoman;
        if (first.StartsWith("Arial", StringComparison.OrdinalIgnoreCase)) return CleanSans;
        return string.Empty;
    }
}
