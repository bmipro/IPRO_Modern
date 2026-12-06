using System.Security.Claims;
using IPRO.Admin.Infrastructure;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Admin.Controllers;

[Authorize(Policy = "SuperAdmin")]
public class AdminUsersController : Controller
{
    private readonly IUnitOfWork _uow;
    private readonly IPasswordHasher<AdminUser> _hasher;
    private readonly IAdminAuditLogService _auditLog;
    private readonly ILogger<AdminUsersController> _logger;

    public AdminUsersController(IUnitOfWork uow, IPasswordHasher<AdminUser> hasher, IAdminAuditLogService auditLog, ILogger<AdminUsersController> logger)
    {
        _uow = uow;
        _hasher = hasher;
        _auditLog = auditLog;
        _logger = logger;
    }

    private string CurrentAdminUsername => User.Identity?.Name ?? "unknown";

    private int CurrentAdminId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");

    public async Task<IActionResult> Index()
    {
        var users = await _uow.AdminUsers.GetAllAsync();
        ViewBag.Zone = AdminClock.Zone(HttpContext.RequestServices.GetRequiredService<IConfiguration>());
        return View(users.OrderBy(u => u.Username));
    }

    public IActionResult Create() => View(new AdminUser { Role = string.Empty, IsActive = true });

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(AdminUser model, string password)
    {
        model.Username = model.Username?.Trim() ?? string.Empty;
        model.FullName = model.FullName?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(model.Username))
        {
            ModelState.AddModelError(nameof(model.Username), "Username is required.");
        }
        else if (await _uow.AdminUsers.ExistsAsync(u => u.Username == model.Username))
        {
            ModelState.AddModelError(nameof(model.Username), "That username is already taken.");
        }

        if (string.IsNullOrWhiteSpace(model.FullName))
        {
            ModelState.AddModelError(nameof(model.FullName), "Full name is required.");
        }

        // 683 (A01-04): 12, not 8. A password that exists already keeps working; a new or changed one needs 12.
        if (string.IsNullOrWhiteSpace(password) || password.Length < MinimumPasswordLength)
        {
            ModelState.AddModelError(nameof(password), $"Password must be at least {MinimumPasswordLength} characters.");
        }

        if (model.Role != AdminRoles.SuperAdmin && model.Role != AdminRoles.Support)
        {
            ModelState.AddModelError(nameof(model.Role), "Choose a valid role.");
        }

        if (!ModelState.IsValid)
        {
            return View(model);
        }

        var newUser = new AdminUser
        {
            Username = model.Username,
            FullName = model.FullName,
            Role = model.Role,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };
        newUser.PasswordHash = _hasher.HashPassword(newUser, password);
        await _uow.AdminUsers.AddAsync(newUser);
        await _uow.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AdminUserCreated", $"Created admin account '{newUser.Username}' with role {newUser.Role}.");

        TempData["Success"] = $"{newUser.Username} was created.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(int id)
    {
        var user = await _uow.AdminUsers.GetByIdAsync(id);
        if (user == null) return NotFound();
        ViewBag.Zone = AdminClock.Zone(HttpContext.RequestServices.GetRequiredService<IConfiguration>());
        return View(user);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, string fullName, string role, bool isActive)
    {
        var user = await _uow.AdminUsers.GetByIdAsync(id);
        if (user == null) return NotFound();

        fullName = fullName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(fullName))
        {
            ModelState.AddModelError("FullName", "Full name is required.");
        }
        if (role != AdminRoles.SuperAdmin && role != AdminRoles.Support)
        {
            ModelState.AddModelError("Role", "Choose a valid role.");
        }
        if (id == CurrentAdminId && !isActive)
        {
            ModelState.AddModelError("IsActive", "You cannot deactivate your own account.");
        }

        // Losing the last SuperAdmin is unrecoverable from inside the app: Packages, AdminUsers,
        // TaxRates and agent Delete/ResetPassword are all SuperAdmin-only, and the bootstrap seed
        // re-creates the configured admin ONLY when the table is empty -- so it will not rescue a
        // table full of Support users. Someone would have to hand-edit MySQL. Only the self-deactivate
        // case was guarded before, leaving two open doors: demoting yourself, or deactivating the
        // other SuperAdmin and then demoting yourself (2026-08-14 ultra-audit).
        var losesSuperAdmin = user.Role == AdminRoles.SuperAdmin
                              && user.IsActive
                              && (role != AdminRoles.SuperAdmin || !isActive);
        if (losesSuperAdmin)
        {
            var remainingSuperAdmins = (await _uow.AdminUsers
                    .FindAsync(a => a.Id != id && a.Role == AdminRoles.SuperAdmin && a.IsActive))
                .Count();
            if (remainingSuperAdmins == 0)
            {
                ModelState.AddModelError("Role",
                    "This is the last active Super Admin. Promote another account to Super Admin first, " +
                    "or nobody will be able to manage packages, admins or agents.");
            }
        }

        if (!ModelState.IsValid)
        {
            // 683 (audit 2026-11-26, A01-27): the refused values are shown on a row the context no longer tracks. They were
            // set on the tracked row, so any save later in this request (an audit line, say) would have written a refused
            // demotion of the last Super Admin.
            _uow.Context.Entry(user).State = EntityState.Detached;
            user.FullName = fullName;
            user.Role = role;
            user.IsActive = isActive;
            return View(user);
        }

        var changes = new List<string>();
        if (user.FullName != fullName) changes.Add("full name");
        if (user.Role != role) changes.Add($"role to {role}");
        if (user.IsActive != isActive) changes.Add(isActive ? "reactivated" : "deactivated");

        user.FullName = fullName;
        user.Role = role;
        user.IsActive = isActive;

        await _uow.SaveChangesAsync();   // 683 (A01-03): tracked, so only what changed is written (never the password)
        if (changes.Any())
        {
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AdminUserUpdated", $"Updated '{user.Username}': {string.Join(", ", changes)}.");
        }

        TempData["Success"] = $"{user.Username} was updated.";
        return RedirectToAction(nameof(Index));
    }

    public const int MinimumPasswordLength = 12;

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPassword(int id, string newPassword)
    {
        var user = await _uow.AdminUsers.GetByIdAsync(id);
        if (user == null) return NotFound();

        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < MinimumPasswordLength)
        {
            TempData["Error"] = $"Password must be at least {MinimumPasswordLength} characters.";
            return RedirectToAction(nameof(Edit), new { id });
        }

        user.PasswordHash = _hasher.HashPassword(user, newPassword);
        await _uow.SaveChangesAsync();   // 683 (A01-03): tracked, so only the password is written (never the role or Active)
        // 583: a new password unlocks sign-in at once.
        var account = new SignInAccount(SignInAccountKind.Admin, user.Id);
        if (await SignInLockout.ClearAsync(_uow.Context, account, DateTime.UtcNow))
            SignInLockout.LogCleared(_logger, account, $"password reset by {CurrentAdminUsername}");
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AdminUserPasswordReset", $"Reset password for '{user.Username}'.");

        // 648: a new password ends every sign-in made with the old one (AdminSignIn.Stamp). An admin
        // giving their OWN account a new password keeps this sign-in: the same cookie, with the new
        // stamp and the sign-in's original start time (the 12 hours do not start again).
        if (user.Id == CurrentAdminId)
            await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                AdminSignIn.Principal(user, AdminSignIn.SignedInAtOf(User) ?? DateTime.UtcNow),
                new AuthenticationProperties { IsPersistent = false, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(4) });

        TempData["Success"] = user.Id == CurrentAdminId
            ? $"Password reset for {user.Username}. Every other sign-in of this account has ended; this one stays."
            : $"Password reset for {user.Username}. Any sign-in they had open has ended.";
        return RedirectToAction(nameof(Edit), new { id });
    }

    // 583: 5 wrong passwords in a row lock an admin name for 15 minutes; another Super Admin clears it
    // here. Recorded in the audit log, and at Warning in the container log as the lock was.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UnlockSignIn(int id)
    {
        var user = await _uow.AdminUsers.GetByIdAsync(id);
        if (user == null) return NotFound();

        var account = new SignInAccount(SignInAccountKind.Admin, user.Id);
        var wasLocked = await SignInLockout.ClearAsync(_uow.Context, account, DateTime.UtcNow);
        if (wasLocked) SignInLockout.LogCleared(_logger, account, $"unlocked by {CurrentAdminUsername}");
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "SignInUnlocked", wasLocked
            ? $"Unlocked sign-in for admin '{user.Username}'."
            : $"Cleared the wrong-password count for admin '{user.Username}' (sign-in was not locked).");

        TempData["Success"] = wasLocked
            ? $"{user.Username} can sign in again."
            : $"{user.Username}'s sign-in was not locked; the count of wrong passwords is back to 0.";
        return RedirectToAction(nameof(Edit), new { id });
    }

    // 686: [FromQuery] on `action` is what makes this page list anything. A parameter named "action" is filled
    // from the ROUTE before the query string, so it was always this action's own name, "AuditLog": the page
    // searched the log for that word on every visit, found nothing, and said "0 matching" from the day it was
    // written (2026-07-19), whatever was typed in the box. RouteNameBinding686Tests keeps the name out of every
    // other action.
    public async Task<IActionResult> AuditLog(int page = 1, int? adminUserId = null, [FromQuery(Name = "action")] string? action = null, DateTime? from = null, DateTime? to = null)
    {
        const int pageSize = 50;
        page = Math.Max(1, page);
        action = action?.Trim();

        // 683 (audit 2026-11-26, A01-07): filtered, counted and paged by the database. This page loaded EVERY
        // row of the log, tracked, and filtered and sorted it in memory for each of its pages; the log is never
        // pruned, and a failed sign-in by anyone at all adds a row or two. Newest first by Id: the log is only
        // ever added to, so that is the order of CreatedAt, and it is the table's own key.
        var all = _uow.Context.AdminAuditLogEntries.AsNoTracking();
        var entries = all;
        // 686: a picked day is a day on the SuperAdmin clock (the header's zone, Eastern when unset), and the
        // rows' times are printed on it; the log itself is kept in UTC.
        var configuration = HttpContext.RequestServices.GetService<IConfiguration>();
        var zone = configuration is null ? AgentLocalTime.Normalize(null) : AdminClock.Zone(configuration);

        if (adminUserId.HasValue)
        {
            var who = adminUserId.Value;
            entries = entries.Where(e => e.AdminUserId == who);
        }
        if (!string.IsNullOrWhiteSpace(action))
        {
            // The database's own comparison, which ignores case as the in-memory one did.
            entries = entries.Where(e => e.Action.Contains(action) || e.Details.Contains(action));
        }
        if (from.HasValue)
        {
            var start = AgentLocalTime.ToUtc(from.Value.Date, zone);
            entries = entries.Where(e => e.CreatedAt >= start);
        }
        if (to.HasValue)
        {
            var end = AgentLocalTime.ToUtc(to.Value.Date.AddDays(1), zone);
            entries = entries.Where(e => e.CreatedAt < end);
        }

        var totalCount = await entries.CountAsync();
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        page = Math.Min(page, totalPages);
        var isFiltered = adminUserId.HasValue || !string.IsNullOrWhiteSpace(action) || from.HasValue || to.HasValue;

        ViewBag.AdminUsers = (await _uow.AdminUsers.GetAllAsync()).OrderBy(u => u.Username).ToList();
        ViewBag.AdminUserId = adminUserId;
        ViewBag.Action = action;
        ViewBag.From = from?.ToString("yyyy-MM-dd");
        ViewBag.To = to?.ToString("yyyy-MM-dd");
        ViewBag.Zone = zone;
        ViewBag.Page = page;
        ViewBag.TotalPages = totalPages;
        ViewBag.TotalCount = totalCount;
        // The unfiltered size too: "0 total entries" next to an active filter reads as "the audit
        // log is empty", which is a different and much more alarming statement than "nothing
        // matched". Showing both makes it impossible to confuse the two.
        ViewBag.UnfilteredCount = isFiltered ? await all.CountAsync() : totalCount;
        ViewBag.IsFiltered = isFiltered;

        return View(await entries.OrderByDescending(e => e.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync());
    }
}
