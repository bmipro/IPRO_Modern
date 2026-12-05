namespace IPRO.Admin.Infrastructure;

// 683 (audit 2026-11-26, A03-15): the SuperAdmin content forms (newsletter and e-letter templates, e-card designs,
// starter pages and blocks) saved whatever length was typed, and a value longer than its column failed the save with
// an error page and lost the edit. Each form now checks its fields against the column sizes before saving and says
// which field is too long. One sentence, the same on every screen.
public static class ContentFieldLimits
{
    // The sentence for a value longer than its column, or null when it fits.
    public static string? TooLong(string label, string? value, int max)
    {
        var length = value?.Length ?? 0;
        return length > max ? $"{label} can be at most {max} characters. This one has {length}." : null;
    }

    // Every sentence for the fields given, in order; empty when everything fits.
    public static List<string> Problems(params (string Label, string? Value, int Max)[] fields) =>
        fields.Select(f => TooLong(f.Label, f.Value, f.Max)).Where(p => p != null).Select(p => p!).ToList();
}
