using System.Text.RegularExpressions;

namespace IPRO.Utility;

public static class DomainErrorTranslator
{
    public static string ToAgentMessage(string? rawError)
    {
        if (string.IsNullOrWhiteSpace(rawError))
        {
            return string.Empty;
        }

        // 592: the proof of ownership sentence names the record and its value; it is the instruction itself.
        if (Contains(rawError, DomainOwnershipProof.RecordLabel))
        {
            return rawError;
        }

        // 589: written for the adviser already (DomainCheckService, AzureDomainAutomationService). First: the
        // sentence names the domain, and a domain may contain any of the words looked for below.
        if (Contains(rawError, "IPRO's own addresses") || Contains(rawError, "not a valid domain name"))
        {
            return rawError;
        }

        // Decision 51 (2026-12-07): written for the adviser already. Without this it fell to the last line below,
        // which promises "within a few minutes"; that is not known while the domain waits for iPro's automation.
        if (Contains(rawError, DomainCheckService.WaitingForAutomation))
        {
            return rawError;
        }

        // 683 (audit 2026-11-26, U01-16): Azure's error quotes the host name, and the words below were found in it:
        // www.example.com missing its CNAME was told it was "already bound to another site". The words are
        // looked for in the error with every host name taken out; the sentences that return the error as it is
        // still return the whole of it.
        var original = rawError;
        rawError = WithoutHostNames(rawError);

        if (Contains(rawError, "AuthorizationFailed"))
        {
            return "IPRO could not complete the Azure setup for this domain due to a permissions issue on our side. Our team has been notified — no action needed from you.";
        }

        if (Contains(rawError, "Conflict"))
        {
            return "This domain is already bound to another site in our system. Contact support if this seems wrong.";
        }

        if (Contains(rawError, "InvalidOperation") || Contains(rawError, "BadRequest"))
        {
            return "IPRO could not verify this domain's configuration. Double-check the CNAME record and try again in a few minutes.";
        }

        if (Contains(rawError, "NotFound"))
        {
            return "IPRO's hosting configuration for this domain could not be found. Our team has been notified.";
        }

        if (Contains(rawError, "settings are incomplete") || Contains(rawError, "disabled"))
        {
            return "Domain automation is being finalized on our side. Please check back shortly.";
        }

        if (Contains(rawError, "Waiting for DNS propagation") || Contains(rawError, "DNS has not resolved") || Contains(rawError, "Confirm the CNAME"))
        {
            return original;
        }

        // The overwhelmingly common case here is a managed certificate mid-issue, which clears by
        // itself within minutes. Saying "if this continues for more than a day, contact support"
        // told agents to wait a day and then phone, for something that fixes itself before they
        // finish reading the sentence. The status row above already carries the real state.
        return "Finishing setup — this usually completes on its own within a few minutes.";
    }

    private static bool Contains(string value, string search) =>
        value.Contains(search, StringComparison.OrdinalIgnoreCase);

    // A host name: labels of letters, digits and hyphens joined by dots, ending in a label of letters
    // (www.example.com, example.azurewebsites.net, Microsoft.Web).
    private static readonly Regex HostName = new(@"\b(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+[a-z]{2,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static string WithoutHostNames(string value) => HostName.Replace(value, "(host)");
}
