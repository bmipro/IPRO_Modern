using System.Text.RegularExpressions;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.AspNetCore.WebUtilities;

namespace IPRO.Utility;

// Application Insights here is enabled via Azure's codeless auto-instrumentation agent, which captures the full
// request URL including the query string by default. Several links in this app carry a real, single-use,
// short-lived token; without this scrub, that token would sit in telemetry, visible to anyone with read access to
// the Azure resource, for as long as telemetry is kept, well beyond the token's own validity window.
//
// Tokens travel two ways, and both are scrubbed (SO-M-NEW-6, completed 2026-08-20):
//   query string  - ?token=..., ?subscription_id=...   (password reset, email preferences, PayPal)
//   path segment  - /invoice/{token}, /testimonial/{token}   (client invoice + testimonial links)
//   493 (2026-09-17) - ?secret=... (the Event Grid webhook secret rides in the query string of every delivery
//                    report), and the platform's own tracking links, which carry a never-expiring
//                    per-recipient token in the path (/t/o/{kind}/{token}.gif, /t/c/{kind}/{token}) and the
//                    redirect's signature in ?s=. The privacy policy says telemetry is scrubbed of tokens.
//   496 - the prospect's own name and company, which the 30-second preview carries in its URL (its form is a GET)
//         under a banner that says "Nothing is saved".
//
// 663 (audit 08-20 L2/L3, found open again 2026-11-20): the scrub looked at page requests only and returned at
// once for anything else, so the same address written into a log line, an outgoing call or an error went out as
// it was; and SuperAdmin had its own hand copy that had drifted (two names instead of eight, no tracking links)
// and was never tested. One scrub for both apps now, over every kind of record.
public static class SensitiveTelemetry
{
    // 678 (audit 2026-11-24 F-8): also the OAuth callbacks' code and state (Google Calendar, Stripe), a free-trial
    // invite's trialCode, the names typed into a search, and t, the website sign-up confirmation's token.
    // 683 (DAT-3): and q, the other name a search box posts under (the client picker, Email Activity, SuperAdmin's
    // Referrals and Revenue): a typed client name or email went to the monitoring logs as part of the address.
    public static readonly string[] SensitiveQueryParams = { "token", "subscription_id", "secret", "s", "firstName", "lastName", "companyName", "key", "code", "state", "trialCode", "search", "t", "q" };

    // 774, 658: and the calendar link's address and the link in a booking's email, each the key to what it opens.
    private static readonly Regex TokenPathSegment = new(
        @"(?i)(/(?:invoice|testimonial)/|/PublicWebsite/(?:CalendarLink|Booking)/|/t/[oc]/[^/?#\s]+/)([^/?#\s""']+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // The same names inside free text (a log line, an error message): name=value up to the next & # space or quote.
    private static readonly Regex SensitiveParamInText = new(
        @"(?i)([?&](?:" + string.Join("|", SensitiveQueryParams.Select(Regex.Escape)) + @")=)[^&#\s""']+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static void Scrub(ITelemetry telemetry)
    {
        if (!string.IsNullOrEmpty(telemetry.Context.Operation.Name))
            telemetry.Context.Operation.Name = ScrubText(telemetry.Context.Operation.Name);

        switch (telemetry)
        {
            case RequestTelemetry request:
                ScrubRequest(request);
                break;
            case DependencyTelemetry dependency:
                if (!string.IsNullOrEmpty(dependency.Name)) dependency.Name = ScrubText(dependency.Name);
                if (!string.IsNullOrEmpty(dependency.Data)) dependency.Data = ScrubText(dependency.Data);
                break;
            case TraceTelemetry trace:
                if (!string.IsNullOrEmpty(trace.Message)) trace.Message = ScrubText(trace.Message);
                break;
            case ExceptionTelemetry exception:
                if (!string.IsNullOrEmpty(exception.Message)) exception.Message = ScrubText(exception.Message);
                // 678 (audit F-8): the inner exceptions' messages too, not only the outer one.
                foreach (var details in exception.ExceptionDetailsInfoList)
                {
                    if (!string.IsNullOrEmpty(details.Message)) details.Message = ScrubText(details.Message);
                }
                break;
        }

        if (telemetry is ISupportProperties withProperties)
        {
            foreach (var key in withProperties.Properties.Keys.ToList())
            {
                var value = withProperties.Properties[key];
                if (!string.IsNullOrEmpty(value)) withProperties.Properties[key] = ScrubText(value);
            }
        }
    }

    // TODO 748 (X04-02): an email address anywhere in the text. iPro's own log lines name a recipient by a masked
    // form and ids (EmailSendText.Recipient), but a provider's exception text can repeat the address it was given,
    // and that text reaches the monitoring logs, where erasing a client later does not reach.
    //
    // The pattern is the plain shape and no more: name characters, @, one or more labels, a dot and a last label of
    // letters. So "user@" alone, "a@b" with no dot, a SQL parameter (" = @p0") and a version ("pkg@1.2.3") are left
    // as they are, and so is the masked form ("p***@example.com": no name character stands before its @).
    // NonBacktracking: the time taken grows with the length of the text and nothing else, whatever the text is.
    public const string EmailToken = "[email]";
    private static readonly Regex EmailAddress = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    // A file's name can have the same shape ("logo@2x.png"): what ends in one of these is a file, and is left.
    private static readonly HashSet<string> FileEndings = new(StringComparer.OrdinalIgnoreCase)
    {
        "png", "jpg", "jpeg", "gif", "svg", "webp", "ico", "css", "js", "map", "json", "html", "zip", "gz", "tgz", "dll"
    };

    private static string ScrubEmails(string text)
    {
        // Most text has no @ at all: nothing to look for.
        if (text.IndexOf('@') < 0) return text;
        return EmailAddress.Replace(text, match =>
        {
            var ending = match.Value[(match.Value.LastIndexOf('.') + 1)..];
            return FileEndings.Contains(ending) ? match.Value : EmailToken;
        });
    }

    // Any text: the token in a path, the sensitive names' values in a query, and any email address.
    public static string ScrubText(string text) =>
        ScrubEmails(SensitiveParamInText.Replace(TokenPathSegment.Replace(text, "$1REDACTED"), "$1REDACTED"));

    private static void ScrubRequest(RequestTelemetry request)
    {
        if (!string.IsNullOrEmpty(request.Name))
            request.Name = TokenPathSegment.Replace(request.Name, "$1REDACTED");

        if (request.Url == null) return;

        var url = request.Url.ToString();
        var scrubbedPath = TokenPathSegment.Replace(url, "$1REDACTED");
        if (scrubbedPath != url)
            request.Url = new Uri(scrubbedPath);

        if (string.IsNullOrEmpty(request.Url.Query)) return;

        var query = QueryHelpers.ParseQuery(request.Url.Query);
        if (!SensitiveQueryParams.Any(p => query.ContainsKey(p))) return;

        var withoutQuery = new UriBuilder(request.Url) { Query = string.Empty }.Uri.ToString();
        var scrubbed = query.ToDictionary(
            kvp => kvp.Key,
            kvp => SensitiveQueryParams.Contains(kvp.Key, StringComparer.OrdinalIgnoreCase) ? "REDACTED" : kvp.Value.ToString())
            as IDictionary<string, string?>;

        request.Url = new Uri(QueryHelpers.AddQueryString(withoutQuery, scrubbed));
    }
}
