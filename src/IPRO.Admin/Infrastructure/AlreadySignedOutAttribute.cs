using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace IPRO.Admin.Infrastructure;

// 683 (audit 2026-11-26; TODO 735 item 3): SuperAdmin's Sign out pressed after the sign-in had already ended (4 hours, or
// "Sign out everywhere" on another computer) answered 400. The menu's form carries an antiforgery token made for the signed-in
// admin; once the sign-in is gone the request is nobody's, the token no longer matches, and ValidateAntiForgeryToken refused
// it. A request that is already signed out has nothing to sign out and nothing a forged form could do, so it goes straight
// to the sign-in page. The portal has the same filter since ACC-5 (IPRO.Web's AlreadySignedOutAttribute). This runs before
// the antiforgery check (Order below ValidateAntiForgeryToken's 1000); a signed-in request still has its token checked.
[AttributeUsage(AttributeTargets.Method)]
public sealed class AlreadySignedOutAttribute : Attribute, IAuthorizationFilter, IOrderedFilter
{
    public int Order => -1000;

    // Where an already signed-out request is sent: the action of the same controller.
    public string Action { get; }

    public AlreadySignedOutAttribute(string action = "Login") => Action = action;

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (context.HttpContext.User?.Identity?.IsAuthenticated == true) return;
        context.Result = new RedirectToActionResult(Action, null, null);
    }
}
