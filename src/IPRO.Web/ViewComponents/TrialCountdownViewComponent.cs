using System.Security.Claims;
using IPRO.DataAccess;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;

namespace IPRO.Web.ViewComponents;

// 791: the line across the top of every portal screen while a free trial runs, and after it during the grace days.
public class TrialCountdownViewComponent : ViewComponent
{
    private readonly IPRODbContext _db;

    public TrialCountdownViewComponent(IPRODbContext db)
    {
        _db = db;
    }

    public async Task<IViewComponentResult> InvokeAsync()
    {
        // The same two refusals as BillingIssue: only the adviser's own sign-in, and never a team member (billing is the
        // owner's alone, OwnerOnlyAreas).
        if (UserClaimsPrincipal.Identity?.IsAuthenticated != true ||
            UserClaimsPrincipal.Identity.AuthenticationType != CookieAuthenticationDefaults.AuthenticationScheme)
        {
            return Content(string.Empty);
        }
        if (OwnerOnlyAreas.IsTeamMember(UserClaimsPrincipal))
        {
            return Content(string.Empty);
        }
        // Billing says it itself, with the packages under it.
        var path = HttpContext.Request.Path.Value ?? string.Empty;
        if (path.StartsWith("/Billing", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/portal/Billing", StringComparison.OrdinalIgnoreCase))
        {
            return Content(string.Empty);
        }
        if (!int.TryParse(UserClaimsPrincipal.FindFirstValue(ClaimTypes.NameIdentifier), out var agentId))
        {
            return Content(string.Empty);
        }

        var notice = await TrialCountdown.ForAsync(_db, agentId, DateTime.UtcNow);
        return notice == null ? Content(string.Empty) : View(notice);
    }
}
