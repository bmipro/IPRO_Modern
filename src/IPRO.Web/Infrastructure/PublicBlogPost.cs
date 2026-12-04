using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Models;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W07-17 and W07-18): one blog post as the public site shows it and names it.
//   - Its date is the adviser's own calendar day. PublishedAt is stored in UTC, and was printed as it was: a post
//     published in Vancouver at 4:30 p.m. on the 25th said the 26th. Converted the way every other adviser date is
//     (AgentLocalTime), in the adviser's zone.
//   - An open post (?post=<id>) names itself to search engines. The page's head was built from the page alone, so
//     every post declared the blog list as its canonical address, with the list's title and description, and no
//     post was indexed on its own.
public static class PublicBlogPost
{
    public static string Date(DateTime publishedAtUtc, AgentUser? agent) =>
        AgentLocalTime.FromUtc(publishedAtUtc, agent?.TimeZone).ToString("MMMM d, yyyy");

    // The post the page shows in full, if any. BlogBuilder sets SelectedPost only for a visible Blog block of this
    // page and only for one of this adviser's published articles, so a bad or foreign ?post= gives none.
    public static Article? Open(PublicWebsiteViewModel model) =>
        model.BlogByBlockId.Values.Select(blog => blog.SelectedPost).FirstOrDefault(post => post != null);

    public static string Title(Article post, string pageTitle, string siteName) =>
        string.IsNullOrWhiteSpace(post.Title) ? pageTitle : $"{post.Title.Trim()} | {siteName}";

    public static string Description(Article post, string pageDescription) =>
        string.IsNullOrWhiteSpace(post.Summary) ? pageDescription : PublicSeoText.Shorten(post.Summary.Trim());

    // The page's own address with the post's number, the address its "Read more" link gives.
    public static string Address(string pageAddress, Article post) =>
        $"{pageAddress}?post={post.Id}";
}
