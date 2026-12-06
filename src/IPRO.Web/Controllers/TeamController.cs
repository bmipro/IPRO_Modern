using System.Security.Claims;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

// Owner-only management of team-member logins (#379). The middleware already bounces team-member
// sessions off /Team entirely; the OwnerOnly() check below is defence in depth for the same rule.
// Seats come from the team_members package feature (Silver 1 / Gold 2 / Platinum 5 by default,
// SuperAdmin-adjustable per package like every other entitlement).
[Authorize]
public class TeamController : Controller
{
    private readonly IUnitOfWork _uow;
    private readonly IPasswordHasher<TeamMember> _hasher;
    private readonly ILogger<TeamController> _logger;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private bool IsTeamMemberSession => User.FindFirst("TeamMemberId") != null;

    public TeamController(IUnitOfWork uow, IPasswordHasher<TeamMember> hasher, ILogger<TeamController> logger)
    {
        _uow = uow;
        _hasher = hasher;
        _logger = logger;
    }

    public async Task<IActionResult> Index()
    {
        if (IsTeamMemberSession) return Redirect("/portal/Dashboard");

        var members = (await _uow.TeamMembers.FindAsync(t => t.AgentUserId == AgentId))
            .OrderBy(t => t.CreatedAt)
            .ToList();
        ViewBag.SeatLimit = await ResolveSeatLimitAsync();
        ViewBag.ActiveCount = members.Count(m => m.IsActive);
        ViewBag.AgentTimeZone = (await _uow.AgentUsers.GetByIdAsync(AgentId))?.TimeZone;
        // 593: whose two-step sign-in is on (the Reset button is offered for those), and whose is held.
        var twoStep = await _uow.Context.TwoStepSignIns.AsNoTracking()
            .Where(t => t.AgentUserId == AgentId && t.TeamMemberId != 0)
            .Select(t => new { t.TeamMemberId, t.WrongCodes })
            .ToListAsync();
        ViewBag.TwoStepOn = twoStep.Select(t => t.TeamMemberId).ToHashSet();
        ViewBag.TwoStepHeld = twoStep.Where(t => t.WrongCodes >= IPRO.DataAccess.TwoStepStore.WrongCodesBeforeHold).Select(t => t.TeamMemberId).ToHashSet();
        return View(members);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Add(string fullName, string email)
    {
        if (IsTeamMemberSession) return Redirect("/portal/Dashboard");

        fullName = (fullName ?? "").Trim();
        email = (email ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
        {
            TempData["Error"] = "A name and a valid email address are both required.";
            return RedirectToAction(nameof(Index));
        }
        // 683 (audit 2026-11-26, W01-16): the columns hold a name of 200 characters and an email of 255; a longer value
        // (sent past the page's limits) failed the save with an error page, and any text with an @ in it passed as an email.
        if (fullName.Length > 200 || email.Length > 255 || !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(email))
        {
            TempData["Error"] = "The name can be at most 200 characters, and the email must be a valid address of at most 255 characters.";
            return RedirectToAction(nameof(Index));
        }

        var seatLimit = await ResolveSeatLimitAsync();
        // 683 (audit 2026-11-26, W01-09): the seats are counted and the member saved in one transaction, behind a lock on
        // the owner's row: two Add posts sent together both counted a free seat and both saved, one seat over the package.
        await using var adding = await _uow.Context.Database.BeginTransactionAsync();
        await LockSeatsAsync();
        var activeCount = (await _uow.TeamMembers.FindAsync(t => t.AgentUserId == AgentId && t.IsActive)).Count();
        if (activeCount >= seatLimit)
        {
            TempData["Error"] = seatLimit == 0
                ? "Your package does not include team member logins. Upgrade to add staff."
                : $"Your package includes {seatLimit} team member seat{(seatLimit == 1 ? "" : "s")} and all are in use. Deactivate a member or upgrade your package.";
            return RedirectToAction(nameof(Index));
        }

        // 683 (audit 2026-11-26, W01-11): the answer below says whether an address has an iPro login (any account's).
        // An owner may ask it AddTries.PerWindow times an hour, enough for a whole team and its typing mistakes; a
        // script reading which addresses have logins is stopped there.
        if (!AddTries.Allow(AgentId, DateTime.UtcNow))
        {
            TempData["Error"] = AddTries.Refusal;
            return RedirectToAction(nameof(Index));
        }

        // The email must be unique across BOTH login tables: at sign-in agents are tried first, so
        // a team member sharing an agent's email could never authenticate.
        // 683 (audit 2026-11-26, W01-10): the same question sign-up and the Profile ask (LoginEmails).
        if (await IPRO.Web.Infrastructure.LoginEmails.TakenAsync(_uow.Context, email))
        {
            TempData["Error"] = "That email address is already used by another login.";
            return RedirectToAction(nameof(Index));
        }

        var temporaryPassword = EncryptionService.GenerateToken(12);
        var member = new TeamMember
        {
            AgentUserId = AgentId,
            FullName = fullName,
            Email = email,
            MustChangePassword = true,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };
        member.PasswordHash = _hasher.HashPassword(member, temporaryPassword);
        await _uow.TeamMembers.AddAsync(member);
        await _uow.SaveChangesAsync();
        await adding.CommitAsync();

        // Shown ONCE, never emailed (C-1: credentials do not travel by email). The owner hands it
        // to their staff member; first login forces a password change.
        TempData["TeamTempPassword"] = temporaryPassword;
        TempData["TeamTempPasswordFor"] = $"{fullName} ({email})";
        TempData["Success"] = $"{fullName} can now sign in at the regular login page with their email address.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPassword(int id)
    {
        if (IsTeamMemberSession) return Redirect("/portal/Dashboard");
        var member = await GetOwnedMemberAsync(id);
        if (member == null) return NotFound();

        var temporaryPassword = EncryptionService.GenerateToken(12);
        member.PasswordHash = _hasher.HashPassword(member, temporaryPassword);
        member.MustChangePassword = true;
        // 683 (audit 2026-11-26, W01-08): the owner has just set a new password; an emailed sign-in link from before
        // must not set another one over it.
        member.SignInLinkHash = null;
        member.SignInLinkExpiresAt = null;
        // Tracked (GetByIdAsync): these columns only (593: Update() wrote the whole row, so a request that
        // read it before a password change could write the old hash back).
        await _uow.SaveChangesAsync();
        // 583: a new password unlocks sign-in at once -- the team member's way out of a lock.
        var account = new IPRO.DataAccess.SignInAccount(IPRO.DataAccess.SignInAccountKind.TeamMember, member.Id);
        if (await IPRO.DataAccess.SignInLockout.ClearAsync(_uow.Context, account, DateTime.UtcNow))
            IPRO.DataAccess.SignInLockout.LogCleared(_logger, account, "password reset by the account owner");

        TempData["TeamTempPassword"] = temporaryPassword;
        TempData["TeamTempPasswordFor"] = $"{member.FullName} ({member.Email})";
        TempData["Success"] = $"Password reset for {member.FullName}. They must change it at first login.";
        return RedirectToAction(nameof(Index));
    }

    // 679 (audit 2026-11-24 A-3): a team member someone keeps locked out (TeamSignInLinks): a one-time link to their
    // login email that sets a new password and signs them in without the sign-in form. Only the owner (this page).
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SendSignInLink(int id)
    {
        if (IsTeamMemberSession) return Redirect("/portal/Dashboard");
        var member = await GetOwnedMemberAsync(id);
        if (member == null) return NotFound();
        if (!member.IsActive)
        {
            TempData["Error"] = $"{member.FullName} is deactivated: reactivate them first.";
            return RedirectToAction(nameof(Index));
        }
        var owner = await _uow.AgentUsers.GetByIdAsync(AgentId);
        if (owner == null) return NotFound();

        // 683 (audit 2026-11-26, ACC-2): a pace (TeamSignInLinks.RefusalAsync).
        if (await IPRO.Web.Infrastructure.TeamSignInLinks.RefusalAsync(_uow.Context, member, DateTime.UtcNow) is { } refusal)
        {
            TempData["Error"] = refusal;
            return RedirectToAction(nameof(Index));
        }

        var token = IPRO.Web.Infrastructure.TeamSignInLinks.Issue(member, DateTime.UtcNow);
        // Tracked (GetOwnedMemberAsync): only the two link columns are written.
        await _uow.SaveChangesAsync();
        var configuration = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var email = HttpContext.RequestServices.GetRequiredService<IPRO.Email.IEmailService>();
        var url = IPRO.Web.Infrastructure.TeamSignInLinks.Url(IPRO.Web.Infrastructure.PortalUrlHelper.GetAgentPortalBaseUrl(configuration), token);
        var sent = await email.SendDetailedAsync(member.Email, member.FullName,
            IPRO.Web.Infrastructure.TeamSignInLinks.Subject(owner), IPRO.Web.Infrastructure.TeamSignInLinks.Html(member, owner, url));
        if (!sent.Success)
        {
            _logger.LogWarning("The sign-in link for team member {MemberId} was not sent: {Message}", member.Id, sent.Message);
            TempData["Error"] = "The email could not be sent just now. Try again in a few minutes, or reset their password instead.";
            return RedirectToAction(nameof(Index));
        }
        TempData["Success"] = $"A sign-in link went to {member.Email}. It works once, within {IPRO.Web.Infrastructure.TeamSignInLinks.ValidMinutes} minutes.";
        return RedirectToAction(nameof(Index));
    }

    // 593: a team member who lost their phone and their recovery codes. Their two-step sign-in is turned
    // off (every session of theirs ends: AgentCookieRevalidator) and they are emailed; the next sign-in
    // needs only their password, and they set it up again (straight away, where it is required).
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetTwoStep(int id)
    {
        if (IsTeamMemberSession) return Redirect("/portal/Dashboard");
        var member = await GetOwnedMemberAsync(id);
        if (member == null) return NotFound();

        var account = IPRO.DataAccess.TwoStepAccount.Member(member.AgentUserId, member.Id);
        // Held after 20 wrong codes: whoever was guessing has their password, so a reset that left it would
        // hand them the login (the review of 593). They get a new temporary password as well.
        var held = IPRO.DataAccess.TwoStepStore.IsCodeHeld(await IPRO.DataAccess.TwoStepStore.FindAsync(_uow.Context, account));
        // The new password first: two-step is only turned off once it is saved.
        string? temporaryPassword = null;
        if (held)
        {
            temporaryPassword = EncryptionService.GenerateToken(12);
            member.PasswordHash = _hasher.HashPassword(member, temporaryPassword);
            member.MustChangePassword = true;
            IPRO.Web.Infrastructure.TeamSignInLinks.Revoke(member);   // 683 (audit 2026-11-26, W12-10)
            await _uow.SaveChangesAsync();
            await IPRO.DataAccess.SignInLockout.ClearAsync(_uow.Context, account.SignIn, DateTime.UtcNow);
        }
        if (await IPRO.DataAccess.TwoStepStore.DisableAsync(_uow.Context, account))
        {
            _logger.LogWarning("Two-step sign-in reset by the account owner: TeamMember {Id}", member.Id);
            HttpContext.RequestServices.GetService<IPRO.Web.Infrastructure.ITwoStepNotices>()?
                .Queue(account, IPRO.Web.Infrastructure.TwoStepNotice.ResetByOwner);
            if (temporaryPassword != null)
            {
                TempData["TeamTempPassword"] = temporaryPassword;
                TempData["TeamTempPasswordFor"] = $"{member.FullName} ({member.Email})";
                TempData["Success"] = $"Two-step sign-in reset for {member.FullName}. It was locked after 20 wrong codes, so someone has their password: they also have a new temporary password, below. They have been emailed.";
            }
            else
            {
                TempData["Success"] = $"Two-step sign-in reset for {member.FullName}. Their password alone signs them in until they set it up again; they have been emailed.";
            }
        }
        else
        {
            TempData["Success"] = $"{member.FullName} does not have two-step sign-in on.";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(int id)
    {
        if (IsTeamMemberSession) return Redirect("/portal/Dashboard");
        var member = await GetOwnedMemberAsync(id);
        if (member == null) return NotFound();

        // 683 (audit 2026-11-26, W01-09): a reactivation counts the seats and saves in one transaction (as Add does). The
        // limit is read before it: the first plain read inside the transaction fixes what the count sees, so it must
        // come after the lock.
        var seatLimit = member.IsActive ? 0 : await ResolveSeatLimitAsync();
        await using var toggling = await _uow.Context.Database.BeginTransactionAsync();
        if (!member.IsActive)
        {
            await LockSeatsAsync();
            var activeCount = (await _uow.TeamMembers.FindAsync(t => t.AgentUserId == AgentId && t.IsActive)).Count();
            if (activeCount >= seatLimit)
            {
                TempData["Error"] = $"All {seatLimit} seat{(seatLimit == 1 ? " is" : "s are")} in use — deactivate another member first.";
                return RedirectToAction(nameof(Index));
            }
        }

        member.IsActive = !member.IsActive;
        // 683 (audit 2026-11-26, W12-10): a sign-in link sent before the deactivation must not work again if they are
        // reactivated within its hour.
        if (!member.IsActive) IPRO.Web.Infrastructure.TeamSignInLinks.Revoke(member);
        // Tracked: this column only (593: Update() wrote the whole row back, password hash included).
        await _uow.SaveChangesAsync();
        await toggling.CommitAsync();
        TempData["Success"] = member.IsActive
            ? $"{member.FullName} can sign in again."
            : $"{member.FullName} can no longer sign in. Their existing session ends within 8 hours; reset their password to be certain.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        if (IsTeamMemberSession) return Redirect("/portal/Dashboard");
        var member = await GetOwnedMemberAsync(id);
        if (member == null) return NotFound();

        _uow.TeamMembers.Remove(member);
        await _uow.SaveChangesAsync();
        // 593: their two-step sign-in and recovery codes go with them.
        await IPRO.DataAccess.TwoStepStore.ForgetAsync(_uow.Context, IPRO.DataAccess.TwoStepAccount.Member(member.AgentUserId, member.Id));
        TempData["Success"] = $"{member.FullName} removed.";
        return RedirectToAction(nameof(Index));
    }

    private async Task<TeamMember?> GetOwnedMemberAsync(int id)
    {
        var member = await _uow.TeamMembers.GetByIdAsync(id);
        return member != null && member.AgentUserId == AgentId ? member : null;
    }

    // 683 (audit 2026-11-26, W01-09): inside the caller's transaction, the owner's own row is locked, so two requests
    // counting this account's seats go one after the other and the second one sees the first one's member.
    private async Task LockSeatsAsync()
    {
        var lockedOwnerId = AgentId;
        await _uow.Context.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {lockedOwnerId} FOR UPDATE");
    }

    // 683 (audit 2026-11-26, W01-11): how often an owner may ask Add about an address, per account (WebsiteController.GuideLooks
    // is the model: the rate limiter runs before the sign-in is read, so it can only count per visitor address).
    internal static class AddTries
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Queue<DateTime>> Recent = new();
        internal const int PerWindow = 10;
        internal static readonly TimeSpan Window = TimeSpan.FromHours(1);
        internal const string Refusal = "You have tried to add 10 team members in the last hour. Please try again in an hour.";

        internal static bool Allow(int agentId, DateTime utcNow)
        {
            if (Recent.Count > 10000) Recent.Clear();
            var times = Recent.GetOrAdd(agentId, _ => new Queue<DateTime>());
            lock (times)
            {
                while (times.Count > 0 && utcNow - times.Peek() > Window) times.Dequeue();
                if (times.Count >= PerWindow) return false;
                times.Enqueue(utcNow);
                return true;
            }
        }
    }

    private async Task<int> ResolveSeatLimitAsync()
    {
        // Same resolution the Profile page uses: the ACTIVE billing row is the authority on the
        // agent's current package, with the signup-time PackageId as the fallback.
        var activeBilling = await _uow.Billings.FirstOrDefaultAsync(b =>
            b.AgentUserId == AgentId && b.Status == BillingStatus.Active);
        var agent = await _uow.AgentUsers.GetByIdAsync(AgentId);
        var billingRuleId = activeBilling?.BillingRuleId ?? agent?.PackageId ?? 0;
        if (billingRuleId == 0) return 0;

        var feature = await _uow.PackageFeatures.FirstOrDefaultAsync(f =>
            f.BillingRuleId == billingRuleId && f.FeatureCode == PackageFeatureCodes.TeamMembers);
        return feature is { IsIncluded: true } ? feature.LimitValue ?? 0 : 0;
    }
}
