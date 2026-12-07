using Microsoft.AspNetCore.Http;

namespace IPRO.Web.Infrastructure;

// Two questions the web app's start-up pipeline (Program.cs) asks about an address, kept here so a test can ask them.
public static class ShellPaths
{
    // 683 (audit 2026-11-26, W10-07): the scanner filter (ScannerProbes) answers "Not found." for any part of an address
    // that starts with wp- or wp_. An email's tracking token is 32 random letters, digits, - and _ (EmailTrackingLinks.
    // NewToken), so about one token in 32,768 starts that way: every link in that person's email answered "Not found."
    // and its opens were never counted, with nothing logged. iPro's own two tracking addresses, in exactly their shape,
    // are not probes:
    //   /t/c/{kind}/{token}        the link
    //   /t/o/{kind}/{token}.gif    the open pixel
    // Anything else under /t/ (a dot file, a .php name, a longer address) is still judged by ScannerProbes.
    public static bool IsTrackingLink(PathString path)
    {
        if (!path.HasValue) return false;
        var parts = path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4 || !parts[0].Equals("t", StringComparison.OrdinalIgnoreCase) || !IsKind(parts[2])) return false;
        if (parts[1].Equals("c", StringComparison.OrdinalIgnoreCase)) return IsToken(parts[3]);
        return parts[1].Equals("o", StringComparison.OrdinalIgnoreCase)
            && parts[3].EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
            && IsToken(parts[3][..^4]);
    }

    private static bool IsKind(string part) => part.Length is > 0 and <= 20 && part.All(char.IsAsciiLetterOrDigit);

    // The alphabet of a URL-safe base64 token, and nothing else: no dot, so never a file name.
    private static bool IsToken(string part) =>
        part.Length is > 0 and <= 100 && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');

    // 683 (audit 2026-11-26, W10-08): the error page and the status pages are shown by running the pipeline again at
    // /error/{code}. The portal's gate took that for a product page: an adviser who must pay, must change a password or
    // must set up two-step sign-in was redirected instead of seeing the error (and round and round when the page they
    // were sent to was the one failing). `path` is the request's path with a leading /portal already taken off.
    public static bool IsErrorPage(string? path) =>
        path != null && path.StartsWith("/error/", StringComparison.OrdinalIgnoreCase);
}
