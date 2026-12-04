using System.Net;
using IPRO.Business.Interfaces;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W02-19): the upgrade prompt's attributes, for a view that writes them with Html.Raw.
// The feature name and message come from SuperAdmin's package screens; built by interpolation they went out
// unencoded, so a double quote in a name broke the button and could add markup. Both values are encoded here.
public static class UpgradeLockAttributes
{
    // Empty when there is no access record or the feature is included.
    public static string For(PackageFeatureAccess? access)
    {
        if (access == null || access.IsIncluded) return "";
        return $"data-upgrade-lock=\"true\" data-upgrade-title=\"{WebUtility.HtmlEncode(access.FeatureName)}\" data-upgrade-message=\"{WebUtility.HtmlEncode(access.UpgradeMessage)}\"";
    }
}
