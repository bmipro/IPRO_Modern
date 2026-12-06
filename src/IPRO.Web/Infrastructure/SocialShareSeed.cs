namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W05-23): the text a "Share to Social" button starts the post with. The button put the whole
// newsletter or article in the link, so a long one was refused by the server (an address over about 8,000
// characters) and every one was written to the request logs. It now carries the opening of the text, cut at a word
// and marked "...", which the adviser edits into the post as before.
public static class SocialShareSeed
{
    public const int MaxLength = 500;

    public static string Excerpt(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length <= MaxLength) return trimmed;

        var cut = trimmed[..MaxLength];
        var lastSpace = cut.LastIndexOfAny(new[] { ' ', '\n', '\r', '\t' });
        if (lastSpace > MaxLength / 2) cut = cut[..lastSpace];
        return cut.TrimEnd() + "...";
    }
}
