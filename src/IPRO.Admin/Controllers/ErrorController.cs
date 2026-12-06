using System.Diagnostics;
using IPRO.Utility;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace IPRO.Admin.Controllers;

// 456 (2026-09-02): the branded page for any status the pipeline ends with and no body was written.
// Reached by UseStatusCodePagesWithReExecute (the original path is in IStatusCodeReExecuteFeature)
// and by UseExceptionHandler("/error/500"). Anonymous on purpose, so a signed-out visitor's error on a page that
// lets them in (Login, Logout) still gets this page. The real status code is kept, so monitors see the truth.
// Review fix (batch 23): since A01-13's fallback policy (Program.cs) a signed-out request for an address that does
// not exist is sent to the sign-in page before any 404, so a signed-out visitor no longer sees a 404 there.
// 683 (audit 2026-11-26, A01-13): and no antiforgery check. Every POST is checked by default now (Program.cs); a refused
// form's 400 is shown here by re-running the same POST, which would be refused again and end as a blank page. This page
// changes nothing.
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public class ErrorController : Controller
{
    [Route("error/{code:int}")]
    public IActionResult Status(int code)
    {
        // 683 (audit 2026-11-26, W01-14): only an error status (400-599) is kept; any other number asked for is a not-found.
        if (code < 400 || code > 599) code = StatusCodes.Status404NotFound;
        var original = HttpContext.Features.Get<IStatusCodeReExecuteFeature>()?.OriginalPath
                       ?? HttpContext.Features.Get<IExceptionHandlerPathFeature>()?.Path
                       ?? Request.Path.Value;
        var text = StatusPagePolicy.Describe(code);
        var back = new StatusPageBackLink("/", "Back to the dashboard");

        Response.StatusCode = code;
        return View("Status", new StatusPageModel
        {
            Code = code,
            Title = text.Title,
            Message = text.Message,
            BackHref = back.Href,
            BackLabel = back.Label,
            RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier
        });
    }
}
