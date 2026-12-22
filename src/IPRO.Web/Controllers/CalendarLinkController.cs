using System.Security.Claims;
using System.Text;
using IPRO.Business.Interfaces;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace IPRO.Web.Controllers;

// 774: the adviser makes, replaces or turns off their calendar link on Profile; a phone or computer reads it with no
// sign-in, the sealed link being the key. The owner's alone, like Google Calendar (OwnerOnlyAreas).
[Authorize]
public class CalendarLinkController : Controller
{
    private readonly CalendarLinks _links;
    private readonly IPackageEntitlementService _entitlements;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public CalendarLinkController(CalendarLinks links, IPackageEntitlementService entitlements)
    {
        _links = links;
        _entitlements = entitlements;
    }

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Create() => MakeAsync(replace: false, "Your calendar link is ready. Add it to your phone or computer below.");

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Replace() => MakeAsync(replace: true, "You have a new calendar link and the old one no longer works. Add the new one to each phone and computer that used it.");

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Remove()
    {
        if (Refused() is { } refused) return refused;
        await _links.RemoveAsync(AgentId);   // whatever the plan: a link can always be turned off
        TempData["Success"] = "Your calendar link is off. Delete the iPro calendar from your phone or computer too.";
        return Back();
    }

    [AllowAnonymous]
    [EnableRateLimiting(EndpointRateLimits.CalendarFeed)]   // 779-19
    [HttpGet(CalendarLinks.Path + "/{link}/ipro.ics")]
    public async Task<IActionResult> Feed(string link)
    {
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        Response.Headers["Cache-Control"] = "private, no-store";
        Response.Headers["Referrer-Policy"] = "strict-origin";
        return await _links.ReadAsync(link, DateTime.UtcNow) is { } text ? File(Encoding.UTF8.GetBytes(text), "text/calendar; charset=utf-8") : NotFound();
    }

    private async Task<IActionResult> MakeAsync(bool replace, string done)
    {
        if (Refused() is { } refused) return refused;
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.CalendarScheduler);
        if (!access.IsIncluded) TempData["Error"] = access.UpgradeMessage;
        else
        {
            await _links.CreateAsync(AgentId, replace, DateTime.UtcNow);
            TempData["Success"] = done;
        }
        return Back();
    }

    private IActionResult? Refused()
    {
        if (!OwnerOnlyAreas.IsTeamMember(User)) return null;
        TempData["Error"] = OwnerOnlyAreas.Message;
        return Back();
    }

    private IActionResult Back() => Redirect("/portal/Account/Profile#calendar-link");
}
