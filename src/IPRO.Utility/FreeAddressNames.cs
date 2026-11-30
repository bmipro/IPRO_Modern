namespace IPRO.Utility;

// 683 (audit 2026-11-26, W07-08 and U01-07).
//
// An adviser's free address is <name>.<the free-site domain>, and the name is made from what the person typed as
// their first and last name at sign-up. Nothing was held back: "Sup" + "Port" was given support.<domain>, and
// "W" + "WW" was given www.<domain>, which the public site would also have served on the bare domain itself.
// Today DNS happens to send www and the mail names elsewhere, so those could not be reached; app, api, portal,
// support, login, billing, secure, help and status all reach the platform through the wildcard record and
// would have been served as that adviser's site, under iPro's own domain, looking like iPro.
//
// These are the names a visitor would take for the platform's own, or that mail and DNS conventions give a
// meaning. A sign-up whose name comes to one of them gets the next free one with a number (support1), exactly as a
// taken name does. SuperAdmin cannot set one as a setup domain either.
public static class FreeAddressNames
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        // the web's own
        "www", "www1", "www2", "cdn", "static", "assets",
        // the platform's doors
        "app", "apps", "api", "admin", "administrator", "portal", "dashboard", "login", "signin", "signup", "register", "account", "accounts",
        "auth", "sso", "secure", "security", "billing", "pay", "payment", "payments", "invoice", "invoices", "checkout",
        "support", "help", "helpdesk", "status", "legal", "privacy", "terms",
        "ipro", "iproadvisers", "iproaccountants", "ipromortgages", "builder", "staging", "stage", "dev", "preview",
        // mail and DNS
        "mail", "email", "webmail", "smtp", "pop", "pop3", "imap", "mx", "mx1", "mx2", "ns", "ns1", "ns2", "dns", "ftp", "sftp", "vpn",
        "autodiscover", "autoconfig", "postmaster", "hostmaster", "webmaster", "abuse", "noreply", "root", "localhost",
    };

    // The first label of a free address ("support" of support.example.com), or the name itself.
    public static bool IsReserved(string? label)
    {
        var name = (label ?? string.Empty).Trim().Trim('.');
        var dot = name.IndexOf('.');
        if (dot >= 0) name = name[..dot];
        return name.Length > 0 && Reserved.Contains(name);
    }
}
