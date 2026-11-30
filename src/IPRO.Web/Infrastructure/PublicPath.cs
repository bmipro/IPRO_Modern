namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W07-01).
//
// A visitor's address on an adviser's website (/blog) is rewritten before the page is drawn: the request's own path
// becomes /PublicWebsite/Page and the address the visitor used is kept aside (Program.cs, "IproPublicPath"). The
// blog's "Read more" and "All posts" links were built from the REWRITTEN path, so on any page but the home page
// they pointed at /PublicWebsite/Page?post=5, which is the home page: the post never opened. A link back to the
// page a visitor is on is built from the address the visitor used.
//
// Where nothing was rewritten (the portal's preview of a page) the request's own path is that address.
public static class PublicPath
{
    public const string ItemKey = "IproPublicPath";

    public static string Of(HttpContext context)
    {
        if (context.Items.TryGetValue(ItemKey, out var kept) && kept is string { Length: > 0 } path)
            return "/" + path.TrimStart('/');   // one leading slash: "//blog" would be read as another site's address
        return context.Request.Path.Value is { Length: > 0 } own ? own : "/";
    }
}
