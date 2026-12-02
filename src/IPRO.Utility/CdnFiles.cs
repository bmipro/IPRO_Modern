namespace IPRO.Utility;

// 683 (audit 2026-11-26, W10-06): the files the pages load from another site, in ONE place: Bootstrap 5.3.0 (its
// stylesheet and its script), Font Awesome 6.6.0 (its stylesheet, which asks for its own fonts from the folder beside
// it) and, in SuperAdmin only, Chart.js 4.4.0.
//
// What was wrong. The Content-Security-Policy of the portal, of every public site and of SuperAdmin allowed ANY
// script and ANY stylesheet from cdn.jsdelivr.net (which serves every npm package and every GitHub repository) and
// from cdnjs, and the pages loaded these files with no integrity value. The policy is the second line of defence
// against markup somebody manages to inject into a page; allowing two whole public file hosts left very little of it.
//
// Now. Both SecurityHeadersMiddleware classes (IPRO.Web and IPRO.Admin) build the policy from the addresses below,
// so the policy names these files and nothing else on those hosts, and each <link> / <script> tag in the views
// carries integrity="@IPRO.Utility.CdnFiles.X.Integrity" crossorigin="@IPRO.Utility.CdnFiles.X.CrossOrigin", so the
// browser refuses a file whose bytes are not the ones the hash was taken from.
//
// A page that loads a file from another site that is not listed here is refused by the browser (the page shows
// without its styling, or its script does not run). To add a file or change a version: change it here, in the tag,
// and take the new hash from the new file.
public static class CdnFiles
{
    public static readonly CdnFile BootstrapCss = new(
        "https://cdn.jsdelivr.net/npm/bootstrap@5.3.0/dist/css/bootstrap.min.css",
        "sha384-9ndCyUaIbzAi2FUVXJi0CjmCapSmO7SnpJef0486qhLnuZ2cdeRhO02iuK6FUUVM");

    public static readonly CdnFile BootstrapJs = new(
        "https://cdn.jsdelivr.net/npm/bootstrap@5.3.0/dist/js/bootstrap.bundle.min.js",
        "sha384-geWF76RCwLtnZ8qwWowPQNguL3RmwHVBC9FhGdlKrxdiJJigb/j/68SIy3Te4Bkz");

    public static readonly CdnFile FontAwesomeCss = new(
        "https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.6.0/css/all.min.css",
        "sha384-h/hnnw1Bi4nbpD6kE7nYfCXzovi622sY5WBxww8ARKwpdLj5kUWjRuyiXaD1U2JT");

    // SuperAdmin's two report charts. The portal does not load it and its policy does not allow it.
    public static readonly CdnFile ChartJs = new(
        "https://cdn.jsdelivr.net/npm/chart.js@4.4.0/dist/chart.umd.js",
        "sha384-FcQlsUOd0TJjROrBxhJdUhXTUgNJQxTMcxZe6nHbaEfFL1zjQ+bq/uRoBQxb0KMo");

    // Font Awesome's stylesheet asks for its fonts as ../webfonts/<name>: this folder. A policy source that ends in
    // "/" allows what is under that folder; one that does not names a single file.
    public const string FontAwesomeFontsFolder = "https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.6.0/webfonts/";

    // The policy's sources, as each middleware writes them after 'self'.
    public static string PortalScriptSources => BootstrapJs.Url;
    public static string AdminScriptSources => BootstrapJs.Url + " " + ChartJs.Url;
    public static string StyleSources => BootstrapCss.Url + " " + FontAwesomeCss.Url;
    public static string FontSources => FontAwesomeFontsFolder;
}

// One outside file: its address and the SHA-384 of its bytes ("sha384-" and the base64 of the digest).
public sealed class CdnFile
{
    // A hash that still starts with this has not been taken from the file yet.
    public const string NotFilledPrefix = "sha384-TODO";

    public CdnFile(string url, string hash)
    {
        Url = url;
        Hash = hash;
    }

    public string Url { get; }
    public string Hash { get; }

    public bool HasHash => !Hash.StartsWith(NotFilledPrefix, StringComparison.Ordinal);

    // For the tag's integrity and crossorigin attributes. Null while the hash is not filled in: Razor leaves an
    // attribute whose value is null out of the tag, so a missing hash sends the tag exactly as it was before
    // (no check) instead of a value no file can match, which would take the styling off every page.
    // The two go together: a browser only checks integrity on a file from another site when the tag also says
    // crossorigin, and both hosts answer such a request (Access-Control-Allow-Origin: *).
    public string? Integrity => HasHash ? Hash : null;
    public string? CrossOrigin => HasHash ? "anonymous" : null;
}
