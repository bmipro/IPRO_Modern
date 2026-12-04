using System.Globalization;

namespace IPRO.Web.Infrastructure;

public static class PayPalMeLinkHelper
{
    public static string? WithAmount(string? paymentLink, decimal amount, string currency)
    {
        if (string.IsNullOrWhiteSpace(paymentLink)) return paymentLink;
        if (!Uri.TryCreate(paymentLink, UriKind.Absolute, out var uri)) return paymentLink;
        if (!uri.Host.Equals("paypal.me", StringComparison.OrdinalIgnoreCase) &&
            !uri.Host.Equals("www.paypal.me", StringComparison.OrdinalIgnoreCase))
        {
            return paymentLink;
        }

        // 683 (audit 2026-11-26, W12-11): the amount goes after the PayPal.me name only. PayPal's own share link
        // carries a query ("?country.x=CA&locale.x=en_CA") and an older link may already hold an amount; adding to
        // the raw text put the amount inside the query, and PayPal prefilled nothing.
        var handle = uri.AbsolutePath.Trim('/').Split('/')[0];
        if (handle.Length == 0) return paymentLink;
        var currencyCode = string.IsNullOrWhiteSpace(currency) ? "CAD" : currency.Trim().ToUpperInvariant();
        var basePath = $"{uri.Scheme}://{uri.Host}/{handle}";
        return $"{basePath}/{amount.ToString("0.00", CultureInfo.InvariantCulture)}{currencyCode}";
    }
}
