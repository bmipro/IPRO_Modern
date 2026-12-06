using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using EndpointRateLimits = IPRO.Admin.Infrastructure.EndpointRateLimits;

namespace IPRO.Admin.Controllers;

public class AdminController : Controller
{
    private readonly IUnitOfWork _uow;
    private readonly IPasswordHasher<AdminUser> _hasher;
    private readonly IAdminAuditLogService _auditLog;
    private readonly ILogger<AdminController> _logger;

    // 583: the same sentence for every admin name and for a name that is no admin.
    public const string LockedMessage =
        "Sign-in with this name is locked for 15 minutes after 5 wrong passwords in a row. Another Super Admin can unlock it under Admin Users.";

    public AdminController(IUnitOfWork uow, IPasswordHasher<AdminUser> hasher, IAdminAuditLogService auditLog, ILogger<AdminController> logger)
    {
        _uow = uow;
        _hasher = hasher;
        _auditLog = auditLog;
        _logger = logger;
    }

    // 492 (owner): /Admin and /Admin/ used to answer 404 on the admin host. The root is the dashboard,
    // and the cookie's LoginPath takes a signed-out visitor to /Admin/Login from there.
    [HttpGet] public IActionResult Index() => Redirect("/");

    // 617: someone already signed in has no use for the sign-in page, and a form from it would be refused.
    // 683 (audit 2026-11-26, A01-13): every page needs a sign-in unless it says otherwise (Program.cs's FallbackPolicy);
    // the sign-in page is one of the few that cannot.
    [AllowAnonymous]
    [HttpGet] public IActionResult Login() => User?.Identity?.IsAuthenticated == true ? Redirect("/") : View();

    [AllowAnonymous]
    [EnableRateLimiting(EndpointRateLimits.SignIn)]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(string username, string password)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var normalizedUsername = (username ?? string.Empty).Trim();
        var user = await _uow.AdminUsers.FirstOrDefaultAsync(u => u.Username == normalizedUsername);
        if (user != null && !SignInLockout.SameName(user.Username, normalizedUsername)) user = null;   // 583: by its letters

        // 583: 5 wrong passwords in a row lock the name for 15 minutes (SignInLockout); a locked
        // account's password is not checked, and a name that is no admin counts the same way.
        var candidates = user != null && user.IsActive
            ? new[] { new SignInCandidate(new SignInAccount(SignInAccountKind.Admin, user.Id),
                () => _hasher.VerifyHashedPassword(user, user.PasswordHash, password ?? string.Empty) != PasswordVerificationResult.Failed) }
            : Array.Empty<SignInCandidate>();
        var attempt = await SignInLockout.TryAsync(_uow.Context, SignInDoor.Admin, normalizedUsername, candidates, DateTime.UtcNow);
        SignInLockout.LogLocks(_logger, attempt, SignInDoor.Admin, IPRO.Utility.RateLimitVisitor.Key(HttpContext));
        var verified = attempt.Succeeded;
        // 683 (audit 2026-11-26, A01-10): each sign-in line says which address it came from. Only a lock wrote the address
        // (to the log, not the audit screen), so an unexpected successful sign-in to an admin account left no trail.
        var fromAddress = $" From address {IPRO.Utility.RateLimitVisitor.Key(HttpContext)}.";

        if (!verified)
        {
            // 683 (audit 2026-11-26, A01-09): the typed name is written only when it is an admin's. A name that is no account
            // is sometimes a password typed in the wrong box, and it sat in clear on the Audit Log screen (SignInLockout
            // never logs it, for that reason).
            var shownName = user != null ? $"'{user.Username}'" : "a name that is no admin account";
            await _auditLog.LogAsync(user?.Id ?? 0, user?.Username ?? "unknown", "LoginFailed",
                $"Failed login attempt for username {shownName}.{(attempt.Locked ? " Sign-in for this name is locked." : string.Empty)}{fromAddress}");
            if (attempt.LockedNow.Count > 0 || attempt.UnknownNameLockedNow)
                await _auditLog.LogAsync(user?.Id ?? 0, user?.Username ?? "unknown", "SignInLocked",
                    $"Sign-in for {shownName} locked for 15 minutes after 5 wrong passwords in a row.{fromAddress}");
            // Every refusal answers 1.5 seconds after the request began, however little it took to decide.
            await SignInLockout.PadAsync(started);
            ModelState.AddModelError("", attempt.Locked ? LockedMessage : "Invalid credentials.");
            return View();
        }

        // 683 (audit 2026-11-26, A01-03): no Update(). The row is tracked, so only LastLoginAt is written; the
        // whole-row save put back the password, role and Active switch as this request had read them, undoing
        // a reset or a deactivation made meanwhile (AgentService.UpdateAsync was changed the same way in 593).
        user!.LastLoginAt = DateTime.UtcNow;
        await _uow.SaveChangesAsync();
        await _auditLog.LogAsync(user.Id, user.Username, "LoginSucceeded", $"Successful login for '{user.Username}'.{fromAddress}");

        await SignInAdminAsync(user, new AuthenticationProperties { IsPersistent = false, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(4) }, DateTime.UtcNow);

        return RedirectToAction("Index", "AdminDashboard");
    }

    // 648: the claims, with the sign-in's stamp and start time, are AdminSignIn's (AdminUsersController
    // makes the same cookie again when an admin gives their own account a new password).
    private async Task SignInAdminAsync(AdminUser user, AuthenticationProperties props, DateTime signedInAtUtc)
    {
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            IPRO.Admin.Infrastructure.AdminSignIn.Principal(user, signedInAtUtc),
            props);
    }

    // 648: ends every sign-in of this account -- on every computer, this one included -- without
    // changing the password. Signing in again starts a new one.
    [Authorize]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SignOutEverywhere()
    {
        var username = User.Identity?.Name ?? "unknown";
        if (int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var adminId)
            && await IPRO.Admin.Infrastructure.AdminSignIn.EndEverySignInAsync(_uow.Context, adminId) != null)
        {
            await _auditLog.LogAsync(adminId, username, "SignedOutEverywhere",
                $"'{username}' signed out everywhere: every sign-in of this account ended, on every computer.");
        }

        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        TempData["SignedOut"] = "You are signed out on every computer and phone. Sign in again here with your usual password.";
        return RedirectToAction(nameof(Login));
    }

    // 683 (audit 2026-11-26, A01-14): any signed-in admin changes their own password here. A Support admin could not
    // change theirs at all (the reset is under Admin Users, Super Admin only), so the Super Admin who typed it always knew it.
    [Authorize]
    [HttpGet]
    public IActionResult ChangePassword() => View();

    // The current password is checked like a sign-in and counts towards the same lock (5 wrong in a row, 15 minutes), so a
    // sign-in left open is no way to try passwords without limit. The new one follows the reset's rule (12 characters),
    // ends every other sign-in of the account (AdminSignIn.Stamp), and this sign-in is made again as ResetPassword does.
    [Authorize]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(string? currentPassword, string? newPassword, string? confirmPassword)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var adminId)) return RedirectToAction(nameof(Login));
        var user = await _uow.AdminUsers.GetByIdAsync(adminId);
        if (user == null || !user.IsActive) return RedirectToAction(nameof(Login));

        var account = new SignInAccount(SignInAccountKind.Admin, user.Id);
        var check = string.IsNullOrEmpty(currentPassword) ? null
            : await SignInLockout.TryAsync(_uow.Context, SignInDoor.Admin, user.Username,
                new[] { new SignInCandidate(account,
                    () => _hasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword!) != PasswordVerificationResult.Failed) },
                DateTime.UtcNow);
        if (check != null)
        {
            SignInLockout.LogLocks(_logger, check, SignInDoor.Admin, IPRO.Utility.RateLimitVisitor.Key(HttpContext));
            if (check.LockedNow.Count > 0)
                await _auditLog.LogAsync(user.Id, user.Username, "SignInLocked",
                    $"Sign-in for '{user.Username}' locked for 15 minutes after 5 wrong passwords in a row (Change my password).");
        }
        if (check == null || !check.Succeeded)
            ModelState.AddModelError(nameof(currentPassword), check?.Locked == true ? LockedMessage : "Your current password is not right.");
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < AdminUsersController.MinimumPasswordLength)
            ModelState.AddModelError(nameof(newPassword), $"The new password must be at least {AdminUsersController.MinimumPasswordLength} characters.");
        else if (newPassword != confirmPassword)
            ModelState.AddModelError(nameof(confirmPassword), "The two new passwords do not match.");
        if (!ModelState.IsValid) return View();

        user.PasswordHash = _hasher.HashPassword(user, newPassword!);
        await _uow.SaveChangesAsync();   // tracked, so only the password is written (A01-03)
        if (await SignInLockout.ClearAsync(_uow.Context, account, DateTime.UtcNow))
            SignInLockout.LogCleared(_logger, account, $"password changed by {user.Username}");
        await _auditLog.LogAsync(user.Id, user.Username, "AdminUserPasswordChanged", $"'{user.Username}' changed their own password.");

        await SignInAdminAsync(user, new AuthenticationProperties { IsPersistent = false, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(4) },
            IPRO.Admin.Infrastructure.AdminSignIn.SignedInAtOf(User) ?? DateTime.UtcNow);

        TempData["Success"] = "Your password is changed. Every other sign-in of this account has ended; this one stays.";
        return RedirectToAction(nameof(ChangePassword));
    }

    private static readonly HashSet<string> PortalAccentColors = new(StringComparer.OrdinalIgnoreCase)
    {
        "#1457d9", "#d9541f", "#1f7a4d", "#4b5563", "#7a1f3d", "#5b2f9e"
    };

    [Authorize]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetPortalAccentColor(string? color, string? returnUrl)
    {
        var username = User.Identity?.Name;
        var user = string.IsNullOrWhiteSpace(username) ? null : await _uow.AdminUsers.FirstOrDefaultAsync(u => u.Username == username);
        if (user == null) return RedirectToAction(nameof(Login));

        if (!string.IsNullOrWhiteSpace(color) && PortalAccentColors.Contains(color))
        {
            user.PortalAccentColor = color.ToLowerInvariant();
            await _uow.SaveChangesAsync();   // 683 (A01-03): tracked, so only the colour is written
            await SignInAdminAsync(user, new AuthenticationProperties { IsPersistent = false, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(4) },
                IPRO.Admin.Infrastructure.AdminSignIn.SignedInAtOf(User) ?? DateTime.UtcNow);
        }

        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return LocalRedirect(returnUrl);
        }

        return RedirectToAction("Index", "AdminDashboard");
    }

    // 678 (audit 2026-11-24 A-4): signing out is the menu's button (a POST with the antiforgery token). A plain GET
    // signed out anyone sent to this address and wrote "signed out" in the audit log as if they had chosen to.
    // 683 (audit 2026-11-26; TODO 735 item 3): an already signed-out request goes to the sign-in page (AlreadySignedOut runs
    // before the token check); it answered 400. Anonymous (A01-13) so the sign-in rule does not send it round by the sign-in page.
    [AllowAnonymous]
    [HttpPost, ValidateAntiForgeryToken, IPRO.Admin.Infrastructure.AlreadySignedOut(nameof(Login))]
    public async Task<IActionResult> Logout()
    {
        var username = User.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(username))
        {
            var user = await _uow.AdminUsers.FirstOrDefaultAsync(u => u.Username == username);
            await _auditLog.LogAsync(user?.Id ?? 0, user?.Username ?? "unknown", "Logout", $"'{username}' signed out.");
        }

        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction(nameof(Login));
    }

    [AllowAnonymous]
    [HttpGet, ActionName("Logout")]
    public IActionResult LogoutPage() =>
        User.Identity?.IsAuthenticated == true ? RedirectToAction("Index", "AdminDashboard") : RedirectToAction(nameof(Login));
    // 683 (audit 2026-11-26, A01-29): the Error action that stood here is gone. Every error ends at ErrorController's
    // page (UseExceptionHandler("/error/500")), so it never had an error to show and its Super Admin details never appeared.
    public IActionResult AccessDenied() => View();
}
