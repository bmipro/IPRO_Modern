using System.Security.Claims;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.RateLimiting;
using IPRO.Web.Infrastructure;
using EndpointRateLimits = IPRO.Web.Infrastructure.EndpointRateLimits;

namespace IPRO.Web.Controllers;

[AllowAnonymous]
public class ClientPortalAccountController : Controller
{
    private const string CandidatesSessionKey = "PortalLoginCandidates";

    private readonly IPRODbContext _db;
    private readonly IPasswordHasher<Client> _hasher;
    private readonly ISignInLockNotices _lockNotices;
    private readonly ILogger<ClientPortalAccountController> _logger;
    private readonly IConfiguration _configuration;
    private readonly IPRO.Email.IEmailService? _email;

    // 586: the configuration names iPro's own addresses (ClientPortalSignInScope); none given = none known.
    public ClientPortalAccountController(IPRODbContext db, IPasswordHasher<Client> hasher, ISignInLockNotices lockNotices, ILogger<ClientPortalAccountController> logger,
        IConfiguration? configuration = null, IPRO.Email.IEmailService? email = null)
    {
        _email = email;
        _db = db;
        _hasher = hasher;
        _lockNotices = lockNotices;
        _logger = logger;
        _configuration = configuration ?? new ConfigurationBuilder().Build();
    }

    [HttpGet]
    public IActionResult Login(string? returnUrl = null)
    {
        ViewData["ReturnUrl"] = returnUrl;
        // 586: the adviser a link on iPro's shared address names goes back with the form.
        ViewData["Adviser"] = ClientPortalSignInScope.AdviserFromLink(HttpContext?.Request.Query[ClientPortalSignInScope.AdviserParameter].ToString());
        return View();
    }

    [EnableRateLimiting(EndpointRateLimits.SignIn)]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(string email, string password, string? returnUrl = null, string? adviser = null)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var normalizedEmail = (email?.Trim() ?? string.Empty).ToLowerInvariant();
        // 586: one adviser's clients, never every adviser's (ClientPortalSignInScope): the adviser whose own
        // address this is, else the one the link names, else (below) the oldest record's.
        var scope = await ClientPortalSignInScope.ForRequestAsync(_db, _configuration, Request.Host.Host, adviser, _logger);
        var signIns = normalizedEmail.Length == 0 ? new List<Client>() : (await _db.Clients
            .Include(c => c.AgentUser)
            // TODO 698: no LOWER() on the column, so the sign-in can use IX_Clients_Email. The column's collation
            // (the database default, utf8mb4) ignores case, so the same rows match; SameName below keeps the exact check.
            .Where(c => c.Email == normalizedEmail && c.PortalPasswordHash != null)
            .Where(c => scope == null || c.AgentUserId == scope)
            .ToListAsync())
            // 583: by its letters, as the lock counts an email that is no client (SignInLockout.SameName).
            .Where(c => SignInLockout.SameName(c.Email, normalizedEmail))
            .ToList();
        var adviserId = scope ?? signIns.OrderBy(c => c.Id).Select(c => (int?)c.AgentUserId).FirstOrDefault();
        var candidates = signIns.Where(c => c.AgentUserId == adviserId).ToList();

        // 583: each row is a sign-in of its own (a client with two advisers has two), counted by
        // SignInLockout: 5 wrong passwords in a row lock it for 15 minutes. A locked row's password is
        // not checked; an email that is no client counts too, so its fifth try reads the same -- per
        // adviser since 586 (ClientPortalSignInScope.LockName).
        var attempt = await SignInLockout.TryAsync(_db, SignInDoor.ClientPortal, ClientPortalSignInScope.LockName(scope, normalizedEmail),
            candidates.Select(c => new SignInCandidate(new SignInAccount(SignInAccountKind.Client, c.Id),
                () => !string.IsNullOrEmpty(password) && _hasher.VerifyHashedPassword(c, c.PortalPasswordHash!, password) != PasswordVerificationResult.Failed)).ToList(),
            DateTime.UtcNow,
            // 683 (audit 2026-11-26, D02-04): a browser that has signed in to this client's portal before may still
            // try the password while the sign-in is locked, on five tries of its own (KnownBrowsers).
            KnownBrowsers.Marks(HttpContext, candidates.Select(c => (new SignInAccount(SignInAccountKind.Client, c.Id), c.PortalPasswordHash))));
        SignInLockout.LogLocks(_logger, attempt, SignInDoor.ClientPortal, IPRO.Utility.RateLimitVisitor.Key(HttpContext));
        foreach (var account in attempt.LockedNow) _lockNotices.Queue(account);
        var matches = candidates.Where(c => attempt.Matched.Contains(new SignInAccount(SignInAccountKind.Client, c.Id))).ToList();

        if (matches.Count == 0)
        {
            // An email that is no client costs no password check, and a locked one none either - a
            // refusal for them would come back faster than a real client's wrong password and tell
            // which emails are registered. Every refusal is answered 1.5 seconds after the request began
            // (SignInLockout.PadAsync).
            await SignInLockout.PadAsync(started);
            ModelState.AddModelError("", attempt.Locked ? SignInMessages.ClientPortalLocked : "Invalid email or password.");
            ViewData["ReturnUrl"] = returnUrl;
            ViewData["Adviser"] = ClientPortalSignInScope.AdviserFromLink(adviser);
            return View();
        }

        if (matches.Count > 1)
        {
            HttpContext.Session.SetString(CandidatesSessionKey, string.Join(",", matches.Select(c => c.Id)));
            return View("ChooseAccount", matches);
        }

        await SignInClientAsync(matches[0], afterPassword: true);
        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return LocalRedirect(returnUrl);
        }
        return RedirectToAction("Index", "ClientPortal");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ChooseAccount(int clientId)
    {
        var allowed = (HttpContext.Session.GetString(CandidatesSessionKey) ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(id => int.TryParse(id, out var value) ? value : (int?)null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToList();

        if (!allowed.Contains(clientId)) return Forbid();

        var client = await _db.Clients.Include(c => c.AgentUser).FirstOrDefaultAsync(c => c.Id == clientId);
        if (client == null) return Forbid();

        HttpContext.Session.Remove(CandidatesSessionKey);
        await SignInClientAsync(client, afterPassword: true);
        return RedirectToAction("Index", "ClientPortal");
    }

    // TODO 798 (decision 77): "Forgot your password?" on the sign-in page. The answer is the same sentence whether
    // or not the email is a client's, and it comes back no sooner than a refused sign-in does (PadAsync), so the
    // page does not tell which emails have an account. A client who has a password is emailed a link to choose a
    // new one (ClientPortalPasswordReset); nothing changes until they use it. The limits are the invitation's own:
    // one portal email to a client in two minutes, and the adviser's invitations for the hour.
    [HttpGet]
    public IActionResult ForgotPassword()
    {
        ViewData["Adviser"] = ClientPortalSignInScope.AdviserFromLink(HttpContext?.Request.Query[ClientPortalSignInScope.AdviserParameter].ToString());
        return View();
    }

    public const int ForgotPasswordMostAccounts = 3;

    [EnableRateLimiting(EndpointRateLimits.SignIn)]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ForgotPassword(string email, string? adviser = null)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var normalizedEmail = (email?.Trim() ?? string.Empty).ToLowerInvariant();
        var scope = await ClientPortalSignInScope.ForRequestAsync(_db, _configuration, Request.Host.Host, adviser, _logger);
        var clients = normalizedEmail.Length == 0 || _email == null ? new List<Client>() : (await _db.Clients
            .Include(c => c.AgentUser)
            .Where(c => c.Email == normalizedEmail && c.PortalPasswordHash != null)
            .Where(c => scope == null || c.AgentUserId == scope)
            .OrderBy(c => c.Id)
            .ToListAsync())
            .Where(c => SignInLockout.SameName(c.Email, normalizedEmail) && ClientPortalPasswordReset.Applies(c))
            .Take(ForgotPasswordMostAccounts)
            .ToList();
        foreach (var client in clients)
        {
            var now = DateTime.UtcNow;
            if (AdviserSendAllowances.TooSoonForSameRecipient(client.PortalInviteEmailedAt, now)) continue;
            if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, client.AgentUserId, AdviserSendAllowances.PortalInvite,
                    AdviserSendAllowances.PortalInvitesAnHour, now)) continue;
            try
            {
                await ClientPortalPasswordReset.SendAsync(_db, _email!, _configuration, client, now);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Client portal password link could not be sent for client {ClientId}", client.Id);
            }
        }
        await SignInLockout.PadAsync(started);
        ViewData["Adviser"] = ClientPortalSignInScope.AdviserFromLink(adviser);
        ViewData["Sent"] = true;
        return View();
    }

    [HttpGet]
    public async Task<IActionResult> Activate(string token)
    {
        var client = await FindByInviteTokenAsync(token);
        if (client == null) return NotFound();

        return View(new PortalActivateViewModel { Token = token, CompanyName = client.AgentUser?.CompanyName ?? string.Empty, IsReset = ClientPortalPasswordReset.IsReset(client) });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Activate(string token, string password, string confirmPassword)
    {
        var client = await FindByInviteTokenAsync(token);
        if (client == null) return NotFound();

        if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
        {
            ModelState.AddModelError("", "Password must be at least 8 characters.");
        }
        if (password != confirmPassword)
        {
            ModelState.AddModelError("", "Passwords do not match.");
        }
        if (!ModelState.IsValid)
        {
            return View(new PortalActivateViewModel { Token = token, CompanyName = client.AgentUser?.CompanyName ?? string.Empty, IsReset = ClientPortalPasswordReset.IsReset(client) });
        }

        // 798: a reset keeps the day the portal was first activated; a first invitation sets it. Either way the
        // sessions signed in under the old password end (ClientPortalCookieRevalidator reads the password's mark).
        var wasReset = ClientPortalPasswordReset.IsReset(client);
        client.PortalPasswordHash = _hasher.HashPassword(client, password);
        if (!wasReset) client.PortalActivatedAt = DateTime.UtcNow;
        client.PortalInviteToken = null;
        client.PortalInviteTokenExpiresAt = null;
        await _db.SaveChangesAsync();
        // 583: a new invitation is a client's way out of a sign-in lock: the password chosen here unlocks it.
        if (await SignInLockout.ClearAsync(_db, new SignInAccount(SignInAccountKind.Client, client.Id), DateTime.UtcNow))
            SignInLockout.LogCleared(_logger, new SignInAccount(SignInAccountKind.Client, client.Id), "new portal invitation");
        // 805: a password chosen from a reset link replaced one; a first invitation replaced nothing.
        if (wasReset) IPRO.Web.Infrastructure.SecurityNotices.PasswordChanged(HttpContext, new SignInAccount(SignInAccountKind.Client, client.Id));

        await SignInClientAsync(client);
        return RedirectToAction("Index", "ClientPortal");
    }

    // A missing/empty token must NEVER match a row. EF rewrites `PortalInviteToken == null` into
    // `IS NULL`, and NULL is the normal state for every uninvited client (all public-lead-form
    // contacts) and every activated/revoked one -- so an omitted token would otherwise match an
    // arbitrary client of an arbitrary agent and hand the caller their portal (the 2026-08-14
    // ultra-audit's critical finding). The guard here mirrors EmailPreferencesController's, which
    // documents the identical attack. Requiring a non-null expiry is defence in depth: every real
    // invite sets one (ClientsController.InvitePortal), so this can only ever reject a forged call.
    // 683 (audit 2026-11-26, D03-04): the row holds the SHA-256 of the invitation token, not the token (a
    // reader of the database could have activated any pending invitation), so the token from the link is
    // hashed and the hashes compared. ForLookup gives null for a missing token: the guard above, kept.
    private async Task<Client?> FindByInviteTokenAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        if (IPRO.Business.Services.AccountLinkTokens.ForLookup(token) is not { } forms) return null;
        var hash = forms.Hash;
        var earlier = forms.Earlier;
        var client = await _db.Clients.Include(c => c.AgentUser).FirstOrDefaultAsync(c =>
            (c.PortalInviteToken == hash || c.PortalInviteToken == earlier)
            && c.PortalInviteTokenExpiresAt != null
            && c.PortalInviteTokenExpiresAt > DateTime.UtcNow);
        // 586: an invitation opens on its adviser's own address or on iPro's shared one (where we send it),
        // never on another adviser's: a client is signed in only where their adviser's clients are.
        if (client != null && await ClientPortalSignInScope.AdviserForHostAsync(_db, _configuration, HttpContext?.Request.Host.Host, _logger) is { } hostAdviser
            && hostAdviser != client.AgentUserId) return null;
        return client;
    }

    // 455 (2026-09-02): the logout form renders on pages authorized with the ClientPortal scheme,
    // so its antiforgery token is bound to the CLIENT identity. This controller is [AllowAnonymous];
    // without an Authorize of its own the POST arrived with HttpContext.User = the default scheme's
    // principal (the agent's cookie, or anonymous) and the antiforgery filter refused the token as
    // meant for a different user -- 400 Bad Request on the owner's first click. Authenticating
    // against ClientPortal here installs the client principal before the token is checked.
    [HttpPost, ValidateAntiForgeryToken]
    [Authorize(AuthenticationSchemes = "ClientPortal")]
    public async Task<IActionResult> Logout()
    {
        // 804: the session ends on the server too, so a copy of its cookie is worth nothing from here on.
        await IPRO.DataAccess.EndedSessions.EndAsync(_db, User.FindFirstValue(IPRO.DataAccess.EndedSessions.ClaimType), DateTime.UtcNow);
        await HttpContext.SignOutAsync("ClientPortal");
        // 586: on iPro's shared address the sign-in page they return to names their adviser.
        if (ClientPortalSignInScope.AdviserFromLink(User.FindFirstValue("AgentUserId")) is { } adviser
            && await ClientPortalSignInScope.AdviserForHostAsync(_db, _configuration, Request.Host.Host, _logger) == null)
            return RedirectToAction(nameof(Login), new { adviser });
        return RedirectToAction(nameof(Login));
    }

    [HttpGet]
    public IActionResult AccessDenied() => View();

    // `afterPassword`: a sign-in with the password (805: one from a browser that carries no good mark is told to the
    // client); false after a password was just chosen from an invitation or a reset link.
    private async Task SignInClientAsync(Client client, bool afterPassword = false)
    {
        var account805 = new SignInAccount(SignInAccountKind.Client, client.Id);
        var newBrowser805 = afterPassword && IPRO.Web.Infrastructure.SecurityNotices.IsNewBrowser(HttpContext, account805, client.PortalPasswordHash);
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, client.Id.ToString()),
            new("AgentUserId", client.AgentUserId.ToString()),
            new(ClaimTypes.Email, client.Email),
            new("FullName", $"{client.FirstName} {client.LastName}".Trim()),
            // 683 (audit 2026-11-26, W11-02): the password this session was made under (ClientPortalCookieRevalidator).
            new(IPRO.Web.Infrastructure.ClientPortalCookieRevalidator.PasswordClaimType, IPRO.Web.Infrastructure.TwoStepGate.Fingerprint(client.PortalPasswordHash)),
            // 804: the session's own random id, so signing out can end it on the server (EndedSessions).
            new(IPRO.DataAccess.EndedSessions.ClaimType, IPRO.DataAccess.EndedSessions.NewId())
        };
        await HttpContext.SignInAsync(
            "ClientPortal",
            new ClaimsPrincipal(new ClaimsIdentity(claims, "ClientPortal")),
            new AuthenticationProperties { IsPersistent = false, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8) });
        // 683 (D02-04): signed in (the password, or the password just chosen from an invitation): this browser is
        // known for this client's sign-in from now on.
        KnownBrowsers.Remember(HttpContext, new SignInAccount(SignInAccountKind.Client, client.Id), client.PortalPasswordHash);
        if (newBrowser805) IPRO.Web.Infrastructure.SecurityNotices.NewSignIn(HttpContext, account805);
    }
}

public class PortalActivateViewModel
{
    public string Token { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    // 798: the link is a password reset for a client who already has the portal, not a first invitation.
    public bool IsReset { get; set; }
}
