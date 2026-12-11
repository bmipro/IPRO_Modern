using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// iPro TODO 753 (2026-12-11): the builder may be opened from the address the adviser signed in on. Advisers are
// asked to sign in on their own domain, and "Open the builder" there used to send them to sign in again on iPro's
// own address. A pass now remembers the address it was issued on (WebsiteBuilderSession.PortalOrigin); the builder
// tells iPro where the browser posted the pass from, and iPro honours the pass only from that same address
// (BuilderBeta.RedeemPassAsync). The builder's "Back to iPro" and "review it in iPro" go back there too.
//
// Which addresses: iPro's own, or https on a name that is this adviser's -- a domain of their site they proved is
// theirs (592's OwnershipVerifiedAt), or their free address (AgentUsers.DomainName). Any other name the portal
// happens to answer on issues no pass, as before.
public static class BuilderPortalOrigin
{
    public const int MaxLength = 200;

    // "scheme://host[:port]" in small letters, or null for anything that is not an absolute http(s) address.
    public static string? Of(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) return null;
        var origin = (uri.Scheme + "://" + uri.Authority).ToLowerInvariant();
        return origin.Length <= MaxLength ? origin : null;
    }

    // Whether the browser's post came from the address the pass was issued on.
    public static bool SameAs(string? postedFrom, string? issuedOn)
    {
        var posted = Of(postedFrom);
        return posted != null && posted == Of(issuedOn);
    }

    // The address a pass issued on this request is for, or null when the builder may not be opened from here.
    // host: the request's host (and port, if any); homeBaseUrl: iPro's own portal address (WebAppUrlHelper).
    public static async Task<string?> ForRequestAsync(IPRODbContext db, int agentUserId, int agentWebsiteId, string? host, string? homeBaseUrl)
    {
        var home = Of(homeBaseUrl);
        if (home == null || string.IsNullOrWhiteSpace(host)) return null;
        if (string.Equals(new Uri(home).Authority, host.Trim(), StringComparison.OrdinalIgnoreCase)) return home;

        // An adviser's own address is served only over https (its certificate, HSTS), whatever scheme the
        // request reached the app with behind Azure's front end, and only on the usual port.
        var here = Of("https://" + host.Trim());
        if (here == null) return null;
        var name = new Uri(here).Host;
        if (!new Uri(here).IsDefaultPort) return null;
        var theirs = await db.AgentDomains.AsNoTracking().AnyAsync(d =>
                         d.AgentWebsiteId == agentWebsiteId && d.OwnershipVerifiedAt != null &&
                         (d.DomainName.ToLower() == name || d.WwwDomain.ToLower() == name || d.RootDomain.ToLower() == name))
                     || await db.AgentUsers.AsNoTracking().AnyAsync(u => u.Id == agentUserId && u.DomainName.ToLower() == name);
        return theirs ? here : null;
    }
}
