namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W10-19): a package price as the public pages print it. Whole dollars stay whole ($49),
// and a price with cents keeps them ($49.95). The home page's comparison table rounded to whole dollars, so a
// $49.95 package read $50 there while the market landing pages and PayPal said $49.95; both now use this one rule.
public static class PackagePriceText
{
    public static string Money(decimal amount) =>
        amount % 1 == 0 ? amount.ToString("N0") : amount.ToString("N2");
}
