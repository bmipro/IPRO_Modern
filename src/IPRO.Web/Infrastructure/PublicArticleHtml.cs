using System.Security.Cryptography;
using System.Text;
using IPRO.Business.Services;
using Microsoft.AspNetCore.Html;
using Microsoft.Extensions.Caching.Memory;

namespace IPRO.Web.Infrastructure;

// 663 (audit 08-20 L12, found open again 2026-11-20): article text is cleaned when it is SAVED (since
// 2026-08-20), but the public pages wrote the stored text out as it was, so an article saved before then, or
// written into the database by any other road, kept whatever it held (a live <form>, an overlay). The three
// designs now clean it again as they draw it, with the same HtmlContentSanitizer the editor uses. Checked on the
// local copy before the change: of 53 articles (49 starter, 4 adviser) one changed, and only by writing "&" as
// "&amp;". Each distinct text is cleaned once and kept for an hour, so a busy page costs one cleaning.
public static class PublicArticleHtml
{
    // 683 (audit 2026-11-26, W12-02): the cache is measured in CHARACTERS. It held 2,000 entries, each counted
    // as 1 whatever its length, and an article has no length limit (a posted form may be 4 MB): 2,000 long
    // texts kept for an hour are several gigabytes on the one server every adviser's portal and site share.
    // About 40 MB at the very most now, and a text too long to be worth keeping is cleaned each time it is drawn.
    public const long CacheCharacters = 20_000_000;
    public const int LongestCached = 200_000;
    private static readonly MemoryCache Cleaned = new(new MemoryCacheOptions { SizeLimit = CacheCharacters });

    public static IHtmlContent Clean(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return HtmlString.Empty;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html)));
        if (Cleaned.TryGetValue(key, out string? clean) && clean != null) return new HtmlString(clean);
        clean = HtmlContentSanitizer.Sanitize(html);
        if (clean.Length <= LongestCached)
            Cleaned.Set(key, clean, new MemoryCacheEntryOptions { Size = Math.Max(1, clean.Length), SlidingExpiration = TimeSpan.FromHours(1) });
        return new HtmlString(clean);
    }

    // For tests: whether this text's cleaned form is being kept.
    public static bool IsCached(string? html) =>
        !string.IsNullOrWhiteSpace(html)
        && Cleaned.TryGetValue(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html))), out string? _);
}
