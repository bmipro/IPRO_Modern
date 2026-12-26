namespace IPRO.Web.Infrastructure;

// 779-25 (audit 2026-12-18): the name a file is listed under is kept in a column of 255 characters. A longer name
// was stored in the storage account first and then the row failed, which left a file no list, quota or erasure knew.
// The name is shortened before anything is stored, and keeps its ending (".pdf") so the file still opens.
public static class KeptFileName
{
    public const int Max = 255;

    // 804 (PT1-1): the name without any folder part. Path.GetFileName on the server (Linux) keeps a Windows
    // path's backslashes, so a file sent as `..\\..\\up.txt` was shown and downloaded under that whole name.
    public static string Bare(string? name)
    {
        var value = name ?? string.Empty;
        var cut = value.LastIndexOfAny(new[] { '/', '\\' });
        return (cut >= 0 ? value[(cut + 1)..] : value).Trim();
    }

    public static string Clip(string? name)
    {
        var value = (name ?? string.Empty).Trim();
        if (value.Length <= Max) return value;
        var dot = value.LastIndexOf('.');
        var ending = dot > 0 && value.Length - dot <= 12 ? value[dot..] : string.Empty;
        return value[..(Max - ending.Length)] + ending;
    }
}
