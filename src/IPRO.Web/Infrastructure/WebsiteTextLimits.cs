namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W08-11): the longest text each page and section field holds (the columns' sizes in
// IPRODbContext). A longer value used to reach the database and end in an error page, losing the edit; the editor
// now shortens it to fit and says so, and the matching inputs carry the same maxlength.
public static class WebsiteTextLimits
{
    public const int PageTitle = 160;
    public const int PageAddress = 120;
    public const int MenuLabel = 100;
    public const int SearchTitle = 180;
    public const int SearchDescription = 320;
    public const int SectionHeading = 220;
    public const int SectionSubheading = 500;
    public const int ButtonText = 100;
    public const int Link = 1000;

    // The value cut to `max` characters (never in the middle of a character made of two), its end trimmed. When it
    // was cut, `name` is added to `shortened` for the message.
    public static string Fit(string value, int max, string name, List<string>? shortened = null)
    {
        if (value.Length <= max) return value;
        var cut = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        shortened?.Add($"{name} ({max} characters)");
        return value[..cut].TrimEnd();
    }

    // "Shortened to fit: the page title (160 characters) and the menu label (100 characters)."
    public static string Note(List<string> shortened) => shortened.Count == 0
        ? string.Empty
        : "Shortened to fit: " + (shortened.Count == 1
            ? shortened[0]
            : string.Join(", ", shortened.Take(shortened.Count - 1)) + " and " + shortened[^1]) + ".";
}
