using System.Diagnostics;
using IPRO.Utility;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace IPRO.Web.Controllers;

// 456 (2026-09-02): the branded page for any status the pipeline ends with and no body was written.
// Reached by UseStatusCodePagesWithReExecute (the original path is in IStatusCodeReExecuteFeature)
// and by UseExceptionHandler("/error/500"). Anonymous on purpose: a signed-out visitor's 404 is
// still a 404. The real status code is kept, so monitors and search engines see the truth.
// 683 (the sweeps of 2026-12-10, X02-06): and no antiforgery check, as SuperAdmin's. Every POST is checked by default
// now (Program.cs); a refused form's 400, or a POST that failed, is shown here by re-running the same POST, which would
// be refused again and end as a blank page. This page changes nothing.
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public class ErrorController : Controller
{
    [Route("error/{code:int}")]
    public IActionResult Status(int code)
    {
        // 683 (audit 2026-11-26, W01-14): anyone can ask for /error/{any number}, and the number became the response
        // status: /error/204 threw writing a page into a no-body answer, /error/99999 is no status at all, /error/200
        // served an error page as a success. Only an error status (400-599) is kept; anything else is a not-found.
        if (code < 400 || code > 599) code = StatusCodes.Status404NotFound;
        var original = HttpContext.Features.Get<IStatusCodeReExecuteFeature>()?.OriginalPath
                       ?? HttpContext.Features.Get<IExceptionHandlerPathFeature>()?.Path
                       ?? Request.Path.Value;
        var text = StatusPagePolicy.Describe(code);
        var back = StatusPagePolicy.BackLink(original);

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
