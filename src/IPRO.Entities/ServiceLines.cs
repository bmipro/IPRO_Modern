using System;
using System.Collections.Generic;
using System.Linq;

namespace IPRO.Entities;

// 822 (decision 97: "the Services page shows every service, each with one sentence"): a Services section's body is one
// service per line, as it always was; a line may now carry a short description after its name, written
// "Panel upgrades: Replacing an old panel or adding room for new circuits." The website draws the name as before and
// the description under it. A line without ": " is a name alone and is drawn exactly as before.
public static class ServiceLines
{
    public const int NameMax = 80;

    public sealed record Line(string Name, string Detail)
    {
        public bool HasDetail => Detail.Length > 0;
    }

    public static Line Parse(string? line)
    {
        var text = (line ?? string.Empty).Trim();
        var at = text.IndexOf(": ", StringComparison.Ordinal);
        if (at > 0 && at <= NameMax)
        {
            var detail = text[(at + 2)..].Trim();
            if (detail.Length > 0) return new Line(text[..at].Trim(), detail);
        }
        return new Line(text, string.Empty);
    }

    public static List<Line> Of(string? body) =>
        (body ?? string.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Parse).ToList();

    public static string Name(string? line) => Parse(line).Name;

    // The page a "See all services" link under a Services section leads to: the site's published Services page, when
    // the section is not on that page itself.
    public const string ServicesSlug = "services";
    public const string SeeAll = "See all services";

    public static WebsitePage? PageToLinkTo(IEnumerable<WebsitePage>? pages, WebsitePage? current)
    {
        var page = pages?.FirstOrDefault(p => p.IsPublished && string.Equals((p.Slug ?? string.Empty).Trim(), ServicesSlug, StringComparison.OrdinalIgnoreCase));
        if (page == null || current == null) return null;
        return string.Equals((current.Slug ?? string.Empty).Trim(), ServicesSlug, StringComparison.OrdinalIgnoreCase) ? null : page;
    }
}
