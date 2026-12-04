using System;
using System.Collections.Generic;

namespace IPRO.DataAccess;

// 632 L-7 (2026-11-24): the page addresses iPro keeps for itself on every adviser's domain. A page's
// address is "/" + its slug, and Program.cs (IsNeverShadowedPrefix, and /portal before it) hands these
// first segments to iPro, never to the adviser's site, so a page given one of them could never be
// reached by a visitor. The builder importer refused them from the start (BuilderContract.ReservedSlugs
// is this list); iPro's own page editor, SuperAdmin's starter pages and the starter articles did not
// check at all -- the audit of 2026-09-17 found it for "t" alone. One list for every door that makes a
// page; BuilderImport571Tests keeps it in step with the router. "sitemap" and "robots" are kept too:
// /sitemap.xml and /robots.txt are iPro's on every site, and a page beside them would only confuse.
public static class ReservedPageAddresses
{
    public static readonly string[] All =
    {
        "account", "billing", "publicwebsite", "media", "hangfire", "health", "error",
        "clientportal", "clientportalaccount", "clientportalappointments", "clientportaldocuments",
        "clientportalmessages", "clientportalpreferences", "clientportalprofile",
        "invoice", "poll", "testimonial", "email-preferences", "t",
        "portal", "sitemap", "robots"
    };

    private static readonly HashSet<string> Set = new(All, StringComparer.OrdinalIgnoreCase);

    public static bool IsReserved(string? slug) =>
        !string.IsNullOrWhiteSpace(slug) && (Set.Contains(slug.Trim().Trim('/')) || IsBlockedForScanners(slug));

    // 683 (audit 2026-11-26, W12-14): ScannerProbes (IPRO.Web, 649) answers "Not found." on every host for any
    // address with a part that starts wp- or wp_, a hidden name (.git), cgi-bin, phpmyadmin, xmlrpc.php, or one
    // that starts proc/self/, etc/passwd or vendor/phpunit/. A page titled "WP Financial Planning" got the
    // address /wp-financial-planning, the editor saved it, and every visitor got a bare 404 with nothing telling
    // the adviser why. The page doors now refuse those shapes too; the scanner filter, which keeps scanner floods
    // off the database, stays as it is. The same rules as ScannerProbes.IsProbe, on the address without its
    // leading "/"; Batch19WebsiteTests keeps the two in step.
    private static readonly string[] ScannerStarts = { "proc/self/", "etc/passwd", "vendor/phpunit/" };

    public static bool IsBlockedForScanners(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return false;
        var value = slug.Trim().Trim('/');
        foreach (var part in value.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Length > 1 && part[0] == '.' && !part.Equals(".well-known", StringComparison.OrdinalIgnoreCase)) return true;
            if (part.StartsWith("wp-", StringComparison.OrdinalIgnoreCase) || part.StartsWith("wp_", StringComparison.OrdinalIgnoreCase)) return true;
            if (part.Equals("xmlrpc.php", StringComparison.OrdinalIgnoreCase)
                || part.Equals("cgi-bin", StringComparison.OrdinalIgnoreCase)
                || part.Equals("phpmyadmin", StringComparison.OrdinalIgnoreCase)) return true;
        }
        foreach (var start in ScannerStarts)
            if (value.StartsWith(start, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // What the adviser (or SuperAdmin) is told; the address as it would be typed after the domain.
    public static string Refusal(string slug) => IsBlockedForScanners(slug)
        ? $"\"/{slug}\" starts like a WordPress or server address (wp-, cgi-bin, phpmyadmin). iPro blocks those on every website to keep hacking tools out, so visitors could never reach a page there. Choose another address for this page."
        : $"\"/{slug}\" is an address iPro keeps for itself on every website, so visitors could never reach a page there. Choose another address for this page.";

    // For a page saved with an address it already had before this rule: the save goes through (nothing
    // else on the form is lost), and the adviser is told why the page cannot be seen.
    public static string StillThere(string slug) => IsBlockedForScanners(slug)
        ? $"This page's address \"/{slug}\" starts like a WordPress or server address, which iPro blocks on every website to keep hacking tools out, so visitors cannot reach the page. Give it another address to make it visible."
        : $"This page's address \"/{slug}\" is one iPro keeps for itself, so visitors cannot reach the page. Give it another address to make it visible.";
}
