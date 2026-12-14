using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.Business.SiteImport;
using IPRO.Admin.Infrastructure;
using IPRO.Admin.Models;
using IPRO.Billing;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Admin.Controllers;

[Authorize(Policy = "AdminAccess")]
public class AgentsController : Controller
{
    private readonly IAgentService _agents;
    private readonly IWebsiteService _websites;
    private readonly IUnitOfWork _uow;
    private readonly IBillingService _billing;
    private readonly IPasswordHasher<AgentUser> _hasher;
    private readonly ILogger<AgentsController> _logger;
    private readonly IAdminAuditLogService _auditLog;
    private readonly IPRO.DataAccess.IPRODbContext _db;
    // Resolved lazily, never in the constructor: AzureBlobStorageService is a singleton whose
    // constructor reads Azure:StorageConnectionString, which the admin app does not configure. Taking
    // it as a constructor dependency made EVERY action on this controller throw
    // ArgumentNullException('connectionString') -- it took down the whole agent list. Same reason
    // ECardDesignsController resolves it through the service provider inside the action.
    private readonly IServiceProvider _services;

    public AgentsController(IAgentService agents, IWebsiteService websites,
        IUnitOfWork uow, IBillingService billing, IPasswordHasher<AgentUser> hasher, ILogger<AgentsController> logger, IAdminAuditLogService auditLog, IPRO.DataAccess.IPRODbContext db, IServiceProvider services)
    { _agents = agents; _websites = websites; _uow = uow; _billing = billing; _hasher = hasher; _logger = logger; _auditLog = auditLog; _db = db; _services = services; }

    private int CurrentAdminId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
    private string CurrentAdminUsername => User.Identity?.Name ?? "unknown";

    // Matches the "SuperAdmin" policy in Program.cs exactly (RequireClaim("Role", "SuperAdmin")).
    // Used where an action is available to all admins but individual FIELDS are not -- see Edit.
    private bool IsSuperAdmin => User.HasClaim("Role", "SuperAdmin");

    public async Task<IActionResult> Index(string? search, string? status, int page = 1)
    {
        var all = await _agents.GetAllAsync();
        if (!string.IsNullOrWhiteSpace(search))
        {
            all = int.TryParse(search, out var searchId)
                ? all.Where(a => a.Id == searchId)
                : all.Where(a => a.UserName.Contains(search, StringComparison.OrdinalIgnoreCase)
                              || a.Email.Contains(search, StringComparison.OrdinalIgnoreCase)
                              || a.FirstName.Contains(search, StringComparison.OrdinalIgnoreCase)
                              || a.LastName.Contains(search, StringComparison.OrdinalIgnoreCase));
        }
        if (status == "active")   all = all.Where(a => a.IsActive);
        if (status == "inactive") all = all.Where(a => !a.IsActive);
        // 683 (audit 2026-11-26, O02-07; the owner's decision 25): nothing listed the accounts cancelled more than 30
        // days ago, which the privacy policy says are then deleted. This filter shows them with Delete beside each (the
        // erasure preview, which keeps iPro's invoices); the nightly CancelledAccountsDueJob emails iPro about new ones.
        if (status == IPRO.Scheduler.CancelledAccountsDueJob.StatusFilter)
        {
            var due = await IPRO.Scheduler.CancelledAccountsDueJob.ListAsync(_db, DateTime.UtcNow);
            var shown = all.Select(a => a.Id).ToHashSet();
            var dueShown = due.Where(d => shown.Contains(d.AgentUserId)).ToList();
            var dueIds = dueShown.Select(d => d.AgentUserId).ToHashSet();
            all = all.Where(a => dueIds.Contains(a.Id));
            ViewBag.CancelledDue = dueShown;
        }

        // 683 (TODO 738 (7), decision 52): the list shows a package's name only, so only the id and the name are read
        // (the whole rows carry prices and PayPal plan ids, which this page is open to a Support account without).
        ViewBag.PackageNames = await _db.BillingRules.AsNoTracking()
            .Select(p => new { p.Id, p.PackageName })
            .ToDictionaryAsync(p => p.Id, p => p.PackageName);   // 518: the name, not "Package 3"
        ViewBag.Search     = search;
        ViewBag.Status     = status;
        ViewBag.TotalCount = all.Count();
        return View(PaginationHelper.Paginate(all.OrderByDescending(a => a.CreatedAt), page, 20));
    }

    public async Task<IActionResult> Details(int id)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();
        // 518: times on this page in the platform's zone, as the support screens since 502.
        ViewBag.Zone = AdminClock.Zone(HttpContext.RequestServices.GetRequiredService<IConfiguration>());

        var warnings = new List<string>();
        var website = await LoadDetailsPanelAsync(
            () => _websites.GetByAgentIdAsync(id),
            "Website details",
            warnings);
        ViewBag.Website = website;
        // 584: a start-again that "Put the previous pages back" undoes, while it is the site's newest
        // change of pages, and how many pages that brings back.
        var startedAgain = website == null
            ? null
            : await LoadDetailsPanelAsync(() => SiteStartAgainService.PutBackableAsync(_db, website.Id), "Start again", warnings);
        ViewBag.StartedAgain = startedAgain;
        ViewBag.StartedAgainPages = startedAgain == null
            ? 0
            : await LoadDetailsPanelAsync(() => SiteStartAgainService.PagesKeptAsync(_db, startedAgain.Id), "Start again", warnings);
        // Decision 52 (2026-12-07): an adviser's amounts, invoices and PayPal ids are for the Super Admin role, as
        // Revenue is (decision 47). For another admin account none of them is read: the page gets the plan's name and
        // status only (PlanSummaryAsync), and the view leaves the money panels out.
        var showsMoney = IsSuperAdmin;
        if (!showsMoney)
            ViewBag.PlanSummary = await LoadDetailsPanelAsync(() => PlanSummaryAsync(_db, id), "Subscription details", warnings);
        var activeSubscription = !showsMoney ? null : await LoadDetailsPanelAsync(
            () => _uow.Billings.FirstOrDefaultAsync(b => b.AgentUserId == id && b.Status == BillingStatus.Active),
            "Subscription details",
            warnings);
        ViewBag.Subscription = activeSubscription;
        // 607: the suspended note says what the suspension did to billing, read from its own log entry (Deactivate
        // writes "PayPal billing cancelled" or "no active PayPal subscription"). It said "Billing cancelled"
        // for an account that had no subscription (the owner's 599 test, 2026-10-26).
        if (!agent.IsActive && agent.SuspendedAt.HasValue)
        {
            var suspensionEntry = await LoadDetailsPanelAsync(
                () => _db.OperateLogs.AsNoTracking()
                    .Where(l => l.AgentUserId == id && l.Module == "Agents" && l.Action == "Deactivate")
                    .OrderByDescending(l => l.CreatedAt)
                    .Select(l => l.Description)
                    .FirstOrDefaultAsync(),
                "Suspension",
                warnings);
            ViewBag.SuspensionBilling = SuspensionBillingNote(suspensionEntry);
        }
        // 503: the same next charge the agent's own Billing page shows (see NextCharge), so the
        // owner answering "what will I be billed?" reads the number the customer is reading.
        ViewBag.NextCharge = activeSubscription == null
            ? null
            : await LoadDetailsPanelAsync(
                async () => (NextCharge?)await NextCharge.ForAsync(_db, activeSubscription, DateTime.UtcNow),
                "Next charge",
                warnings);
        ViewBag.Billings = !showsMoney ? new List<IPRO.Entities.Billing>() : await LoadDetailsPanelAsync(
            async () => (await _uow.Billings.FindAsync(b => b.AgentUserId == id)).OrderByDescending(b => b.CreatedAt).ToList(),
            "Billing history",
            warnings) ?? new List<IPRO.Entities.Billing>();
        ViewBag.SubscriptionChanges = !showsMoney ? new List<SubscriptionChange>() : await LoadDetailsPanelAsync(
            async () => (await _uow.SubscriptionChanges.FindAsync(c => c.AgentUserId == id)).OrderByDescending(c => c.CreatedAt).ToList(),
            "Subscription changes",
            warnings) ?? new List<SubscriptionChange>();
        // 683 (audit 2026-11-26, D02-12): the ten shown are the ten read. Every invoice the adviser ever had was
        // loaded and tracked to show ten; the list grows with each month billed. The page reads the subscription's
        // status for an unpaid invoice ("Failed" or "Unpaid"), so each invoice is handed its subscription here, read
        // on its own and not joined (review A-1): production has no foreign key from Invoices to Billings, and an
        // invoice whose subscription row is not there must still be listed, as it always was.
        ViewBag.Invoices = !showsMoney ? Enumerable.Empty<Invoice>() : await LoadDetailsPanelAsync(
            async () =>
            {
                var shown = await _db.Invoices.AsNoTracking()
                    .Where(i => i.AgentUserId == id)
                    .OrderByDescending(i => i.IssuedAt).ThenByDescending(i => i.Id)
                    .Take(10)
                    .ToListAsync();
                var subscriptionIds = shown.Select(i => i.BillingId).Distinct().ToList();   // a List: EF cannot translate an array's Contains (C# 14)
                var subscriptions = await _db.Billings.AsNoTracking().Where(b => subscriptionIds.Contains(b.Id)).ToDictionaryAsync(b => b.Id);
                foreach (var invoice in shown) if (subscriptions.TryGetValue(invoice.BillingId, out var subscription)) invoice.Billing = subscription;
                return shown;
            },
            "Invoices",
            warnings) ?? Enumerable.Empty<Invoice>();
        ViewBag.OpenInvoices = !showsMoney ? new List<Invoice>() : await LoadDetailsPanelAsync(
            async () => (await _uow.Invoices.FindAsync(i => i.AgentUserId == id && !i.IsPaid)).OrderByDescending(i => i.IssuedAt).ToList(),
            "Open invoices",
            warnings) ?? new List<Invoice>();
        ViewBag.FailedPaymentInvoices = !showsMoney ? new List<Invoice>() : await LoadDetailsPanelAsync(
            async () => (await _uow.Invoices.FindAsync(i =>
                    i.AgentUserId == id &&
                    !i.IsPaid &&
                    i.PayPalTransactionId.StartsWith("PAYPAL_FAILED:")))
                .OrderByDescending(i => i.IssuedAt)
                .ToList(),
            "Failed payment invoices",
            warnings) ?? new List<Invoice>();
        // 683 (TODO 738 (7), decision 52): for an admin account that is not a Super Admin the page uses a package's
        // name only (the Profile card), so only ids and names are read for it: no price and no PayPal plan id.
        ViewBag.PackageLookup = (await LoadDetailsPanelAsync(
            async () => showsMoney
                ? (await _uow.BillingRules.GetAllAsync()).ToDictionary(p => p.Id)
                : (await _db.BillingRules.AsNoTracking().Select(p => new { p.Id, p.PackageName }).ToListAsync())
                    .ToDictionary(p => p.Id, p => new BillingRule { Id = p.Id, PackageName = p.PackageName }),
            "Packages",
            warnings)) ?? new Dictionary<int, BillingRule>();
        // 595: the agent's custom domains, each with the step its guide on My Website is on.
        ViewBag.DomainGuides = await LoadDetailsPanelAsync(async () =>
            {
                var rows = await _db.AgentDomains.AsNoTracking().Where(d => d.AgentUserId == id).OrderByDescending(d => d.IsPrimary).ThenBy(d => d.DomainName).ToListAsync();
                var guides = await DomainsController.GuidesAsync(_services.GetRequiredService<IPRO.Utility.IDomainCheckService>(), _services.GetService<IConfiguration>(),
                    _services.GetService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), rows);
                return rows.Select(d => new AgentDomainViewModel { Domain = d, Guide = guides[d.Id] }).ToList();
            },
            "Custom domains",
            warnings) ?? new List<AgentDomainViewModel>();
        ViewBag.ClientCount = await LoadDetailsPanelAsync(
            () => _uow.Clients.CountAsync(c => c.AgentUserId == id),
            "Client count",
            warnings);
        // Decision 52: the billing entries (invoice numbers, amounts, PayPal ids in their text) are left out of the
        // activity log for an admin account that is not a Super Admin.
        // 683 (audit 2026-11-26, D02-12): the twenty shown are the twenty read, untracked. Every activity entry the
        // adviser ever made was loaded and tracked to show twenty (and again for the billing entries below).
        ViewBag.Logs = await LoadDetailsPanelAsync(
            () => (showsMoney
                    ? _db.OperateLogs.AsNoTracking().Where(l => l.AgentUserId == id)
                    : _db.OperateLogs.AsNoTracking().Where(l => l.AgentUserId == id
                        && !(l.Module == "Billing" || l.Action.Contains("Invoice") || l.Action.Contains("Billing"))))
                .OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id).Take(20).ToListAsync(),
            "Activity log",
            warnings) ?? Enumerable.Empty<OperateLog>();
        ViewBag.BillingLogs = !showsMoney ? new List<OperateLog>() : await LoadDetailsPanelAsync(
            () => _db.OperateLogs.AsNoTracking().Where(l =>
                    l.AgentUserId == id &&
                    (l.Module == "Billing" || l.Action.Contains("Invoice") || l.Action.Contains("Billing")))
                .OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id)
                .Take(25)
                .ToListAsync(),
            "Billing activity log",
            warnings) ?? new List<OperateLog>();
        // 683 (audit 2026-11-26, A01-21): the Email column reads the email entries of the invoices it shows, not
        // whatever of them was among the newest 25 billing entries, so an older invoice's status does not drop away.
        var shownInvoiceIds = ((ViewBag.Invoices as IEnumerable<Invoice>) ?? Enumerable.Empty<Invoice>()).Select(i => i.Id).ToList();
        ViewBag.InvoiceEmailLogs = await LoadDetailsPanelAsync(
            () => InvoiceEmailLogsAsync(_db, id, shownInvoiceIds),
            "Invoice email status",
            warnings) ?? new List<OperateLog>();
        // 583: sign-ins locked right now under this agent -- their team members' and their clients' (the
        // agent's own lock is on the agent row the page already has).
        var lockNow = DateTime.UtcNow;
        ViewBag.LockedTeamMembers = await LoadDetailsPanelAsync(
            async () => await _db.TeamMembers.AsNoTracking()
                .Where(t => t.AgentUserId == id && t.SignInLockedUntil != null && t.SignInLockedUntil > lockNow)
                .OrderBy(t => t.FullName).ToListAsync(),
            "Locked team member sign-ins",
            warnings) ?? new List<TeamMember>();
        ViewBag.LockedClients = await LoadDetailsPanelAsync(
            async () => await _db.Clients.AsNoTracking()
                .Where(c => c.AgentUserId == id && c.SignInLockedUntil != null && c.SignInLockedUntil > lockNow)
                .OrderBy(c => c.LastName).ThenBy(c => c.FirstName).ToListAsync(),
            "Locked client portal sign-ins",
            warnings) ?? new List<Client>();
        // 593: two-step sign-in -- the agent's own, whether it is required, and their team members' that are on.
        ViewBag.TwoStep = await LoadDetailsPanelAsync(() => TwoStepStore.FindAsync(_db, TwoStepAccount.Adviser(id)), "Two-step sign-in", warnings);
        ViewBag.TwoStepRequired = await LoadDetailsPanelAsync(() => TwoStepStore.IsRequiredAsync(_db, id), "Two-step sign-in", warnings);
        ViewBag.TwoStepTeam = await LoadDetailsPanelAsync(
            async () => await (from t in _db.TwoStepSignIns.AsNoTracking()
                               join m in _db.TeamMembers.AsNoTracking() on t.TeamMemberId equals m.Id
                               where t.AgentUserId == id && t.TeamMemberId != 0 && m.AgentUserId == id
                               orderby m.FullName
                               select new TwoStepTeamRow(m.Id, m.FullName, m.Email, t.Method, t.CodeLockedUntil, t.WrongCodes)).ToListAsync(),
            "Two-step sign-in", warnings) ?? new List<TwoStepTeamRow>();
        ViewBag.DetailsWarnings = warnings;
        return View(agent);
    }

    // 583: 5 wrong passwords in a row lock a sign-in for 15 minutes. SuperAdmin clears the agent's own,
    // or one of their team members' or clients' (the account must be this agent's). Recorded in the
    // audit log, and at Warning in the container log as the lock was.
    [Authorize(Policy = "SuperAdmin")]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UnlockSignIn(int id, SignInAccountKind kind = SignInAccountKind.Adviser, int accountId = 0)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();

        string who;
        SignInAccount account;
        switch (kind)
        {
            case SignInAccountKind.Adviser:
                account = new SignInAccount(SignInAccountKind.Adviser, agent.Id);
                who = $"agent '{agent.UserName}'";
                break;
            case SignInAccountKind.TeamMember:
                var member = await _db.TeamMembers.AsNoTracking().FirstOrDefaultAsync(t => t.Id == accountId && t.AgentUserId == id);
                if (member == null) return NotFound();
                account = new SignInAccount(SignInAccountKind.TeamMember, member.Id);
                who = $"team member {member.Email} of agent '{agent.UserName}'";
                break;
            case SignInAccountKind.Client:
                var client = await _db.Clients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == accountId && c.AgentUserId == id);
                if (client == null) return NotFound();
                account = new SignInAccount(SignInAccountKind.Client, client.Id);
                who = $"client {client.Email} (client portal) of agent '{agent.UserName}'";
                break;
            default:
                return NotFound();
        }

        var wasLocked = await SignInLockout.ClearAsync(_db, account, DateTime.UtcNow);
        // 593: and a lock after 5 wrong two-step codes (its own lock: a new password does not end it).
        if (account.Kind != SignInAccountKind.Client
            && await TwoStepStore.ClearCodeLockAsync(_db, account.Kind == SignInAccountKind.Adviser ? TwoStepAccount.Adviser(agent.Id) : TwoStepAccount.Member(agent.Id, account.Id), DateTime.UtcNow))
            wasLocked = true;
        if (wasLocked) SignInLockout.LogCleared(_logger, account, $"unlocked by {CurrentAdminUsername}");
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "SignInUnlocked", wasLocked
            ? $"Unlocked sign-in for {who}."
            : $"Cleared the wrong-password count for {who} (sign-in was not locked).");
        TempData["Success"] = wasLocked
            ? "Sign-in unlocked. They can sign in again now."
            : "That sign-in was not locked; the count of wrong passwords is back to 0.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // 593: two-step sign-in is optional, and SuperAdmin can require it for one adviser's account: the
    // adviser and each of their team members then set it up before using the portal (the portal sends
    // them to its set-up page). Recorded in the audit log.
    [Authorize(Policy = "SuperAdmin")]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RequireTwoStep(int id, bool required)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();
        var changed = await TwoStepStore.SetRequiredAsync(_db, id, required, CurrentAdminUsername, DateTime.UtcNow);
        if (changed)
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, required ? "TwoStepRequired" : "TwoStepNotRequired",
                required ? $"Required two-step sign-in for agent '{agent.UserName}' and their team members."
                         : $"Two-step sign-in is optional again for agent '{agent.UserName}' and their team members.");
        TempData["Success"] = required
            ? "Two-step sign-in is required for this account: the adviser and each team member set it up the next time they use the portal."
            : "Two-step sign-in is optional again for this account. Anyone who has it on keeps it.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // 683 (audit 2026-11-26, L01-06; TODO 702 item 6): the "AI off" switch for one account. The privacy page offers
    // "ask us to disable them on your account" and nothing in the code could. When it is on, nothing of the account's
    // goes to the AI service: no "Draft with AI" (AiDraftAllowance.TryTakeAsync refuses, and the adviser is told AI
    // is switched off for the account) and no nightly "why" sentence (AiDailyDigestJob). SuperAdmin only, written by
    // its own statement and only when the value changes, and each change is in the audit log.
    [Authorize(Policy = "SuperAdmin")]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetAiOff(int id, bool off = false)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();
        var changed = await _db.Database.ExecuteSqlRawAsync(
            "UPDATE `AgentUsers` SET `AiDisabled` = {0} WHERE `Id` = {1} AND `AiDisabled` <> {0}", off ? 1 : 0, id) > 0;
        if (changed)
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, off ? "AgentAiOff" : "AgentAiOn",
                off ? $"Switched AI features off for agent '{agent.UserName}' (id {id}): nothing of this account's is sent to the AI service."
                    : $"Switched AI features back on for agent '{agent.UserName}' (id {id}), as their package allows.");
        TempData["Success"] = !changed
            ? (off ? "AI features were already off for this account." : "AI features were already on for this account.")
            : off
                ? "AI features are off for this account: nothing of theirs is sent to the AI service, and they are told so when they try to draft with AI."
                : "AI features are back on for this account, as their package allows.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // 593: someone lost their phone and their recovery codes. Their two-step sign-in is turned off (every
    // session of theirs ends at the next page), the reset is in the audit log, and they are emailed. The
    // account must be this agent's, as for UnlockSignIn.
    [Authorize(Policy = "SuperAdmin")]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetTwoStep(int id, SignInAccountKind kind = SignInAccountKind.Adviser, int accountId = 0)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();

        TwoStepAccount account;
        TwoStepLetters.Person person;
        TeamMember? member = null;
        string who;
        switch (kind)
        {
            case SignInAccountKind.Adviser:
                account = TwoStepAccount.Adviser(agent.Id);
                person = TwoStepLetters.ForAdviser(agent);
                who = $"agent '{agent.UserName}'";
                break;
            case SignInAccountKind.TeamMember:
                member = await _db.TeamMembers.FirstOrDefaultAsync(t => t.Id == accountId && t.AgentUserId == id);
                if (member == null) return NotFound();
                account = TwoStepAccount.Member(agent.Id, member.Id);
                person = TwoStepLetters.ForTeamMember(member, agent);
                who = $"team member {member.Email} of agent '{agent.UserName}'";
                break;
            default:
                return NotFound();
        }

        var row = await TwoStepStore.FindAsync(_db, account);
        if (row == null)
        {
            TempData["Success"] = "Two-step sign-in was not on for that sign-in; nothing to reset.";
            return RedirectToAction(nameof(Details), new { id });
        }
        // Held after 20 wrong codes: whoever was guessing has the password. The reset gives a temporary
        // password in the same action (as My Team does), and FIRST: a reset that left the password would
        // hand the login to the guesser between two clicks (the second re-check of 593).
        string? temporaryPassword = null;
        if (TwoStepStore.IsCodeHeld(row))
        {
            temporaryPassword = BuildTemporaryPassword();
            if (member != null)
            {
                member.PasswordHash = new PasswordHasher<TeamMember>().HashPassword(member, temporaryPassword);
                member.MustChangePassword = true;
                // 683 (audit 2026-11-26, ACC-3): a sign-in link the owner emailed earlier would set a password over this one
                // within its hour (My Team's own reset already ends it, TeamSignInLinks.Revoke).
                member.SignInLinkHash = null;
                member.SignInLinkExpiresAt = null;
                await _db.SaveChangesAsync();   // tracked: these columns only
            }
            else
            {
                agent.PasswordHash = _hasher.HashPassword(agent, temporaryPassword);
                agent.MustChangePassword = true;
                agent.PasswordChangedAt = null;
                // X04-04: a reset link asked for before this (perhaps by whoever was guessing the codes) would set a
                // password over the temporary one within its hour; it ends here, as it does at every other password change.
                agent.PasswordResetToken = null;
                agent.PasswordResetTokenExpiresAt = null;
                await _agents.UpdateAsync(agent);
            }
            await SignInLockout.ClearAsync(_db, account.SignIn, DateTime.UtcNow);
        }
        await TwoStepStore.DisableAsync(_db, account);
        _logger.LogWarning("Two-step sign-in reset by {Admin}: {Kind} {Id}", CurrentAdminUsername, kind, kind == SignInAccountKind.Adviser ? agent.Id : accountId);
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "TwoStepReset", temporaryPassword == null
            ? $"Reset two-step sign-in for {who}."
            : $"Reset two-step sign-in for {who}; it was locked after 20 wrong codes, so a temporary password was issued too.");

        var sent = false;
        if (!string.IsNullOrWhiteSpace(person.Email) && _services.GetService<IPRO.Email.IEmailService>() is { } email)
        {
            var letter = TwoStepLetters.Reset(person, byOwner: false);
            try
            {
                sent = (await email.SendDetailedAsync(letter.To, letter.ToName, letter.Subject, letter.Html)).Success;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The two-step reset email for {Kind} {Id} failed", kind, accountId);
            }
        }
        TempData["Success"] = (sent
            ? "Two-step sign-in reset. Their password alone signs them in until they set it up again; they have been emailed."
            : "Two-step sign-in reset. Their password alone signs them in until they set it up again. The email to them could not be sent: tell them yourself.")
            + (temporaryPassword == null ? "" :
                $" It was locked after 20 wrong codes, so someone has their password: their temporary password is now {temporaryPassword} (give it to them securely; they choose a new one when they sign in).");
        return RedirectToAction(nameof(Details), new { id });
    }

    // Resources provisioning only runs when the agent has no page with the "resources" slug, so an
    // agent provisioned before three-tier navigation keeps the old flat shape forever. Deleting the
    // subtree lets WebsiteStarterResourcesHelper rebuild it the next time they open Website Pages;
    // their Article rows are reused by title rather than duplicated, so nothing they wrote is lost.
    // ADMIN-10 / A5-M-REBUILDRES (2026-08-20): this deletes the agent's Resources pages INCLUDING
    // any content blocks they customised, so it is SuperAdmin-only -- a support-role admin could
    // previously destroy agent content with a button whose confirm text did not say anything would
    // be lost. The button stays VISIBLE but disabled for support admins (the owner's standing rule:
    // disable, don't hide -- people should see what the role gates).
    [Authorize(Policy = "SuperAdmin")]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RebuildResources(int id)
    {
        var website = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .FirstOrDefaultAsync(_db.AgentWebsites, w => w.AgentUserId == id);
        if (website == null)
        {
            TempData["Error"] = "This agent has no website yet, so there is nothing to rebuild.";
            return RedirectToAction(nameof(Details), new { id });
        }

        var pages = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .ToListAsync(_db.WebsitePages.Where(p => p.AgentWebsiteId == website.Id));
        var resources = pages.FirstOrDefault(p => p.Slug == "resources");
        if (resources == null)
        {
            // Not a failure: there is simply nothing to delete. Resources is built by the agent portal
            // (WebsitePagesController calls EnsureResourcesAsync on both Index and Navigation), so this
            // agent will get the current three-level structure automatically. Reported as a neutral
            // message rather than a red error, which read as "the button is broken".
            // 683 (W12-04): Resources is built once, so an adviser who removed it does not get it back by
            // themselves; this button is how SuperAdmin gives it back.
            await IPRO.DataAccess.WebsiteStarterResourcesHelper.BuildAgainAsync(_db, website.Id);
            TempData["Warning"] = "This agent has no Resources section (never built, or they removed it), so there was nothing to rebuild. " +
                                  "They will get the current three-level structure automatically the next time they " +
                                  "open Website Pages or Menu & Header Settings in their portal.";
            return RedirectToAction(nameof(Details), new { id });
        }

        var byParent = pages.ToLookup(p => p.ParentPageId);
        var doomed = new List<WebsitePage> { resources };
        var pending = new Queue<int>();
        pending.Enqueue(resources.Id);
        while (pending.Count > 0)
        {
            foreach (var child in byParent[pending.Dequeue()])
            {
                doomed.Add(child);
                pending.Enqueue(child.Id);
            }
        }

        var doomedIds = doomed.Select(p => p.Id).ToList();
        var blocks = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .ToListAsync(_db.WebsiteContentBlocks.Where(b => doomedIds.Contains(b.WebsitePageId)));
        _db.WebsiteContentBlocks.RemoveRange(blocks);
        _db.WebsitePages.RemoveRange(doomed);
        await _db.SaveChangesAsync();
        // 683 (W12-04): Resources is built once; this is what lets the next portal visit build it again.
        await IPRO.DataAccess.WebsiteStarterResourcesHelper.BuildAgainAsync(_db, website.Id);

        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentRebuildResources",
            $"Removed {doomed.Count} Resources pages for agent #{id} so they rebuild at three levels");
        TempData["Success"] = $"Removed {doomed.Count} Resources page{(doomed.Count == 1 ? "" : "s")}. They rebuild with the three-level structure the next time this agent opens Website Pages.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // Unlike Resources, Request Meeting has no lazy rebuild path to lean on -- starter-page
    // provisioning only runs for agents with ZERO pages -- so this does the work directly, the same
    // way signup provisioning does since 2026-08-15: copy the vertical's "Request a Meeting" starter
    // form into a real form the agent owns, then point the page's block at it. If the agent already
    // owns a form with that title (a prior rebuild, or self-adopted from the template gallery), it is
    // REUSED so their edits survive; only the page's blocks are replaced.
    // M2 (launch runway Phase 2, 2026-08-27): same RemoveRange destruction as RebuildResources
    // sixty lines up -- every block the agent customised on that page is deleted -- so it takes
    // the same SuperAdmin gate. A support-role admin could destroy an agent's page content with a
    // confirm that (until the same fix) claimed their edits survived.
    [Authorize(Policy = "SuperAdmin")]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RebuildRequestMeeting(int id)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();
        var website = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .FirstOrDefaultAsync(_db.AgentWebsites, w => w.AgentUserId == id);
        if (website == null)
        {
            TempData["Error"] = "This agent has no website yet, so there is nothing to rebuild.";
            return RedirectToAction(nameof(Details), new { id });
        }

        // 683 (audit 2026-11-26, A03-06): the starter meeting form is found by its key, as sign-up finds it, no
        // longer by the title "Request a Meeting": SuperAdmin may rename it.
        var template = await IPRO.DataAccess.WebsiteStarterPagesHelper.MeetingFormAsync(_db, agent.BusinessType);
        if (template == null)
        {
            TempData["Error"] = "No active meeting form exists in Starter Forms for this agent's business type (or \"All\"): it is the one marked \"Meeting form for new sites\".";
            return RedirectToAction(nameof(Details), new { id });
        }
        var meetingTitle = template.Title;
        var shippedMeetingTitle = IPRO.DataAccess.WebsiteStarterFormSeeder.MeetingFormTitle;

        // 584: the form the page's Form section already shows comes first. After "Start the website
        // again" an adviser can own two forms of that title (the old business type's and the new one's);
        // the oldest would be the old business type's.
        var currentPage = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .FirstOrDefaultAsync(_db.WebsitePages, p => p.AgentWebsiteId == website.Id && p.Slug == "request-meeting");
        var shownFormIds = currentPage == null
            ? new List<int>()
            : (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
                    .ToListAsync(_db.WebsiteContentBlocks.Where(b => b.WebsitePageId == currentPage.Id && b.BlockType == WebsiteBlockTypes.Form).Select(b => b.SettingsJson)))
                .Select(json => WebsiteFormSettings.FromJson(json).WebsiteFormId)
                .ToList();
        var form = (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
                .ToListAsync(_db.WebsiteForms.Where(f => f.AgentUserId == id && f.IsActive && (f.Title == meetingTitle || f.Title == shippedMeetingTitle))))
            .OrderByDescending(f => shownFormIds.Contains(f.Id))
            .ThenBy(f => f.Id)
            .FirstOrDefault();
        var reusedExistingForm = form != null;
        form ??= await IPRO.DataAccess.WebsiteFormTemplateCopier.CopyToAgentAsync(_db, template, id);

        // The starter page definition supplies the page/block wording so a rebuilt page matches what
        // a fresh signup gets; fall back to plain defaults if that seed row is ever deactivated.
        var starterPage = (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
                .ToListAsync(Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
                    .Include(_db.WebsiteStarterPages.Where(p => p.IsActive && p.Slug == "request-meeting" &&
                        (p.BusinessType == agent.BusinessType || p.BusinessType == "All")), p => p.Blocks)))
            .OrderByDescending(p => p.BusinessType == agent.BusinessType)
            .FirstOrDefault();
        var starterBlock = starterPage?.Blocks.OrderBy(b => b.SortOrder).FirstOrDefault();

        var page = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .FirstOrDefaultAsync(_db.WebsitePages, p => p.AgentWebsiteId == website.Id && p.Slug == "request-meeting");
        var createdPage = page == null;
        var galleryFiles = new List<string>();
        if (page == null)
        {
            page = new WebsitePage
            {
                AgentWebsiteId = website.Id,
                Title = starterPage?.Title ?? "Request Meeting",
                Slug = "request-meeting",
                NavigationLabel = starterPage?.NavigationLabel ?? "Request Meeting",
                MetaTitle = starterPage?.MetaTitle ?? "Request Meeting",
                MetaDescription = starterPage?.MetaDescription ?? "Request a meeting - professional service and support.",
                IsHomePage = false,
                ShowInNavigation = true,
                IsPublished = true,
                SortOrder = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
                    .CountAsync(_db.WebsitePages.Where(p => p.AgentWebsiteId == website.Id))
            };
            _db.WebsitePages.Add(page);
            await _db.SaveChangesAsync();
        }
        else
        {
            var oldBlocks = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
                .ToListAsync(_db.WebsiteContentBlocks.Where(b => b.WebsitePageId == page.Id));
            // TODO 708 (decision 13): a photo gallery on that page goes with the rest, and there is no undo.
            galleryFiles = GalleryPhotos.Files(oldBlocks);
            _db.WebsiteContentBlocks.RemoveRange(oldBlocks);
        }

        _db.WebsiteContentBlocks.Add(new WebsiteContentBlock
        {
            WebsitePageId = page.Id,
            BlockType = WebsiteBlockTypes.Form,
            Heading = starterBlock?.Heading ?? "Request a meeting",
            Subheading = starterBlock?.Subheading ?? string.Empty,
            Body = starterBlock?.Body ?? string.Empty,
            SettingsJson = new WebsiteFormSettings { WebsiteFormId = form.Id }.ToJson(),
            SortOrder = 0,
            IsVisible = true
        });
        await _db.SaveChangesAsync();

        // TODO 708: after the save, so the removed gallery no longer counts as a user of its own photos.
        var photos = new GalleryPhotos.Outcome(0, 0, 0, Array.Empty<string>());
        if (galleryFiles.Count > 0 && _services.GetService(typeof(IBlobStorageService)) is IBlobStorageService storage)
        {
            photos = await GalleryPhotos.DeleteUnusedAsync(_db, storage, galleryFiles, _logger, $"Agent {id}'s Request Meeting page was rebuilt");
        }
        var photoNote = galleryFiles.Count == 0 ? string.Empty
            : $" The page had a photo gallery: {photos.Deleted} of its {galleryFiles.Count} photo file(s) deleted from storage, {photos.StillUsed} kept (still used elsewhere)"
              + (galleryFiles.Count - photos.Deleted - photos.StillUsed > 0 ? $", {galleryFiles.Count - photos.Deleted - photos.StillUsed} not confirmed as deleted (see the log)." : ".");

        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentRebuildRequestMeeting",
            Short($"Agent #{id}: request-meeting page {(createdPage ? "created" : "blocks replaced")}, wired to form #{form.Id} ({(reusedExistingForm ? "existing form reused" : $"copied from starter template #{template.Id}")}).{photoNote}"));
        TempData["Success"] = $"Request Meeting page now carries the \"{meetingTitle}\" form " +
            $"({(reusedExistingForm ? "reused the form this agent already had, edits intact" : $"created their own copy of the {template.BusinessType} template")}). Live immediately.{photoNote}";
        return RedirectToAction(nameof(Details), new { id });
    }

    // 584 (2026-10-16): start the adviser's website again from the starter pack of their CURRENT
    // business type (SiteStartAgainService). Changing the business type under Edit changes no page --
    // starter pages are made only for a site with none -- so a demo account built from one pack could
    // not show another. Every page goes and the new pack's pages are written in the same transaction,
    // so the public site is never empty; the site as it was is kept, and "Put the previous pages back"
    // on Details undoes it. SuperAdmin only like the two Rebuild buttons (a support admin sees the
    // button disabled); the screen says what goes and what comes, and the username must be typed.
    [Authorize(Policy = "SuperAdmin")]
    public async Task<IActionResult> StartAgain(int id)
    {
        if (!IsSuperAdmin) return Forbid();
        var plan = await SiteStartAgainService.PlanAsync(_db, id);
        if (plan == null) return await NoWebsiteToStartAgainAsync(id);
        return View(new AgentStartAgainViewModel { Plan = plan, Zone = AdminZone() });
    }

    // plan: what the screen showed, posted back with the button; the site is written only when it is
    // still so. unpublishOtherPackArticles: the tick box (an unticked box posts nothing).
    [Authorize(Policy = "SuperAdmin")]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> StartAgain(int id, string? confirmUserName, bool unpublishOtherPackArticles = false, string? plan = null)
    {
        if (!IsSuperAdmin) return Forbid();
        SiteStartAgainService.Result result;
        try
        {
            result = await SiteStartAgainService.ApplyAsync(_db, id, confirmUserName, unpublishOtherPackArticles, plan, CurrentAdminUsername);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex)
        {
            // The database refused a row (the site changed at the same moment). The transaction went
            // with it: nothing was written.
            _logger.LogWarning(ex, "Agent {AgentId}'s website was not started again", id);
            _db.ChangeTracker.Clear();
            result = SiteStartAgainService.Result.Failed("The website was being changed at the same moment, so nothing was changed. Read the screen again, then confirm.");
        }

        if (result.AlreadyDone)
        {
            TempData["Success"] = result.Problems.FirstOrDefault();
            return RedirectToAction(nameof(Details), new { id });
        }
        if (!result.Ok)
        {
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentWebsiteNotStartedAgain",
                Short($"Agent #{id}'s website was NOT started again: {result.Problems.FirstOrDefault()}"));
            var again = await SiteStartAgainService.PlanAsync(_db, id);
            if (again == null) return await NoWebsiteToStartAgainAsync(id);
            return View(new AgentStartAgainViewModel
            {
                Plan = again,
                Problems = result.Problems,
                TypedUserName = (confirmUserName ?? string.Empty).Trim(),
                UnpublishOtherPackArticles = unpublishOtherPackArticles,
                Zone = AdminZone()
            });
        }

        _logger.LogWarning(
            "Admin {Admin} started agent {AgentId}'s website again from the {BusinessType} starter pack: {PagesRemoved} pages ({SectionsRemoved} sections) removed, " +
            "{PagesAdded} pages ({SectionsAdded} sections) written, {ArticlesUnpublished} articles unpublished, {ArticlesPublished} published, {ArticlesAdded} articles and {FormsAdded} forms added; the previous pages are kept as import {ImportId}",
            CurrentAdminUsername, id, result.BusinessType, result.PagesRemoved, result.SectionsRemoved,
            result.PagesAdded, result.SectionsAdded, result.ArticlesUnpublished, result.ArticlesPublished, result.ArticlesAdded, result.FormsAdded, result.ImportId);
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentWebsiteStartedAgain",
            Short($"Started agent #{id}'s website again from the {result.BusinessType} starter pack: removed {result.PagesRemoved} page(s) with {result.SectionsRemoved} section(s), " +
                 $"wrote {result.PagesAdded} page(s) with {result.SectionsAdded} section(s), unpublished {result.ArticlesUnpublished} article(s) of another pack, " +
                 $"published {result.ArticlesPublished} article(s) the new pages show, added {result.ArticlesAdded} article(s) and {result.FormsAdded} form(s). " +
                 (result.ImportId > 0 ? $"The previous pages are kept (import id {result.ImportId}) and can be put back." : "The website had no pages before, so there is nothing to put back.")));
        TempData["Success"] = $"The website now has the {result.BusinessType} starter pages ({result.PagesAdded} pages)" +
            (result.SitePublished ? ", live now. " : ". The website is not published, so visitors see them once it is. ") +
            (result.ImportId > 0
                ? $"{result.PagesRemoved} old page{(result.PagesRemoved == 1 ? " was" : "s were")} removed and kept: \"Put the previous pages back\" below undoes this."
                : "It had no pages before, so there is nothing to put back.") +
            (result.ArticlesUnpublished > 0 ? $" {result.ArticlesUnpublished} article{(result.ArticlesUnpublished == 1 ? " of another pack was" : "s of another pack were")} taken off the website (still in the adviser's Articles)." : string.Empty);
        return RedirectToAction(nameof(Details), new { id });
    }

    // 584: undoes a start-again while it is the site's newest change of pages
    // (BuilderImportService.RestoreAsync: the pages as they were; the logo and design stay as they are).
    [Authorize(Policy = "SuperAdmin")]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> PutBackStartAgain(int id, int importId)
    {
        if (!IsSuperAdmin) return Forbid();
        var import = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .FirstOrDefaultAsync(_db.WebsiteBuilderImports, i => i.Id == importId && i.AgentUserId == id);
        if (import == null || !SiteStartAgainService.IsStartAgain(import)) return NotFound();

        BuilderImportService.ApplyResult result;
        try
        {
            // TODO 708: with storage, so the photos of galleries the put-back removes go too.
            result = await BuilderImportService.RestoreAsync(_db, import, _services.GetService(typeof(IBlobStorageService)) as IBlobStorageService, _logger);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Agent {AgentId}'s previous pages (import {ImportId}) were not put back", id, importId);
            _db.ChangeTracker.Clear();
            result = BuilderImportService.ApplyResult.Failed("The website was being changed at the same moment, so nothing was put back. Try again.");
        }

        if (!result.Ok)
        {
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentWebsiteStartAgainNotPutBack",
                Short($"Agent #{id}'s previous pages (import id {importId}) were NOT put back: {result.Problems.FirstOrDefault()}"));
            // RestoreAsync speaks of packages; on this screen it is a start-again.
            var problem = result.Problems.FirstOrDefault() ?? string.Empty;
            TempData["Error"] = problem.StartsWith("This package is not on the site", StringComparison.Ordinal)
                ? "The previous pages are already back (the button was pressed twice, or they were put back already). Nothing more was changed."
                : "The previous pages were not put back. " + (problem.StartsWith("A newer package has been brought in since", StringComparison.Ordinal)
                    ? "A Template Builder package was brought in after the website was started again: put that back first, on the Template Builder screen."
                    : string.Join(" ", result.Problems));
            return RedirectToAction(nameof(Details), new { id });
        }

        var published = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .AnyAsync(_db.AgentWebsites, w => w.Id == import.AgentWebsiteId && w.IsPublished);
        _logger.LogWarning("Admin {Admin} put agent {AgentId}'s previous pages back, undoing the start-again kept as import {ImportId}",
            CurrentAdminUsername, id, importId);
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentWebsiteStartAgainPutBack",
            Short($"Put agent #{id}'s website back to the pages it had before it was started again from the {import.TemplateName} (import id {importId}); the starter pages written then were removed."));
        TempData["Success"] = "The website has its previous pages back" + (published ? ", live now." : " (the website is not published, so visitors see them once it is).") +
            " Its logo, design and business type are as they are now.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // The platform's time zone, as the details screen reads it; Eastern when nothing says otherwise.
    private string? AdminZone()
    {
        var configuration = _services.GetService(typeof(IConfiguration)) as IConfiguration;
        return configuration == null ? null : AdminClock.Zone(configuration);
    }

    private async Task<IActionResult> NoWebsiteToStartAgainAsync(int id)
    {
        if (await _agents.GetByIdAsync(id) == null) return NotFound();
        TempData["Error"] = "This agent has no website yet, so there is nothing to start again. A website is made when they sign up or publish.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // The audit row's length, as BuilderImportsController keeps it.
    private static string Short(string details) => details.Length <= 480 ? details : details[..480] + "...";

    // Decision 35 (2026-12-06): the security notice to the PREVIOUS sign-in address when iPro support changes it here, the
    // letter the portal's Profile sends when the adviser changes it (TwoStepLetters.EmailChanged): when, the new address
    // masked, and to call support if they did not ask for it. Sent while the page waits, as ResetTwoStep's email is (this
    // app runs no background jobs); a failure is logged and never undoes the save. True when it went.
    private async Task<bool> SendEmailChangedNoticeAsync(AgentUser agent, string previousEmail)
    {
        try
        {
            if (_services.GetService<IPRO.Email.IEmailService>() is not { } email)
            {
                _logger.LogWarning("The login email change notice for agent {AgentId} was not sent: no email service", agent.Id);
                return false;
            }
            var letter = TwoStepLetters.EmailChanged(TwoStepLetters.ForAdviser(agent), previousEmail, DateTime.UtcNow, bySupport: true);
            var result = await email.SendDetailedAsync(letter.To, letter.ToName, letter.Subject, letter.Html);
            // TODO 748 (X04-03): the log gets the provider's own answer, not the sentence an adviser reads.
            if (!result.Success)
                _logger.LogWarning("The login email change notice for agent {AgentId} was not sent: {Message}", agent.Id, result.DetailOrMessage);
            return result.Success;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The login email change notice for agent {AgentId} failed", agent.Id);
            return false;
        }
    }

    public async Task<IActionResult> Edit(int id)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();
        await LoadActivePackagesAsync(agent.PackageId);
        ViewBag.BilledPackage = (await BilledPackageAsync(id))?.Name;
        return View(ToEditModel(agent));
    }

    // 683 (audit 2026-11-26, A01-18): the package the adviser's PayPal subscription bills, or null when nothing bills them.
    // While one does, it decides what the adviser gets (PackageEntitlementService reads the active billing row first, then
    // one cancelled but paid through), and the package chosen on Edit was saved and shown in the lists but changed nothing.
    // 683 (TODO 738 (7), decision 52): only the package's id is read from the subscription row. Edit is open to a
    // Support account, and the whole row carries the amount and the PayPal subscription id.
    internal async Task<(int RuleId, string Name)?> BilledPackageAsync(int agentId)
    {
        var billing = await _db.Billings.AsNoTracking()
            .Where(b => b.AgentUserId == agentId && b.Status == BillingStatus.Active)
            .OrderByDescending(b => b.Id)
            .Select(b => new { b.BillingRuleId })
            .FirstOrDefaultAsync();
        if (billing == null)
        {
            var now = DateTime.UtcNow;
            billing = await _db.Billings.AsNoTracking()
                .Where(b => b.AgentUserId == agentId
                            && (b.Status == BillingStatus.Cancelled || b.Status == BillingStatus.Expired)
                            && b.PaidThroughAt != null && b.PaidThroughAt > now)
                .OrderByDescending(b => b.Id)
                .Select(b => new { b.BillingRuleId })
                .FirstOrDefaultAsync();
        }
        if (billing == null) return null;
        var name = await _db.BillingRules.AsNoTracking().Where(r => r.Id == billing.BillingRuleId).Select(r => r.PackageName).FirstOrDefaultAsync();
        return (billing.BillingRuleId, string.IsNullOrWhiteSpace(name) ? $"package {billing.BillingRuleId}" : name);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, AgentEditViewModel model)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();

        NormalizeAgent(model);

        // Support-role admins may edit an agent's profile, but not the fields that ARE the account.
        //
        // This action is only gated by AdminAccess, which is RequireAuthenticatedUser() -- every
        // signed-in admin. ApplyEditModel writes Email and UserName, so a Support admin could change
        // an agent's email to one they control and then use the public password-reset flow to take
        // the account over. That routes straight around the SuperAdmin gate on ResetPassword (M-2)
        // and makes it decorative. PackageId is here too because it grants paid entitlements to an
        // adviser no subscription bills (while one does, the subscription decides: A01-18 below),
        // IsActive/MustChangePassword because they control whether the agent can get in at all, and
        // DomainName because public host resolution reads it (review H-6) -- a colliding value
        // makes another agent's website ambiguous.
        //
        // Restored BEFORE validation, deliberately (review H-5): the protected inputs are disabled
        // in the view and disabled controls never post, so the model arrives with them empty --
        // validating first meant "Email is required" made the form unsaveable for every
        // non-SuperAdmin. An empty value means "not posted", not an attempted change, so only
        // non-empty differences are reported as blocked.
        var blockedFields = new List<string>();
        if (!IsSuperAdmin)
        {
            if (!string.IsNullOrWhiteSpace(model.Email) && !string.Equals(model.Email, agent.Email, StringComparison.OrdinalIgnoreCase)) blockedFields.Add("email address");
            if (!string.IsNullOrWhiteSpace(model.UserName) && !string.Equals(model.UserName, agent.UserName, StringComparison.OrdinalIgnoreCase)) blockedFields.Add("username");
            if (model.PackageId != 0 && model.PackageId != agent.PackageId) blockedFields.Add("package");
            if (model.IsActive && !agent.IsActive) blockedFields.Add("active status");
            if (model.MustChangePassword && !agent.MustChangePassword) blockedFields.Add("must-change-password flag");
            if (!string.IsNullOrWhiteSpace(model.DomainName) && !string.Equals(model.DomainName, agent.DomainName, StringComparison.OrdinalIgnoreCase)) blockedFields.Add("setup domain");
            // 678 (audit 2026-11-24 B-2/C-5): a promotion code is priced into the adviser's next checkout, so it grants
            // money's worth like the package does; only a SuperAdmin sets it.
            if (!string.IsNullOrWhiteSpace(model.PromotionCode) && !string.Equals(model.PromotionCode, agent.PromotionCode, StringComparison.OrdinalIgnoreCase)) blockedFields.Add("promotion code");

            // Put the stored values back so ApplyEditModel cannot write the attempted ones. Reverting
            // the model rather than skipping the save keeps every other edit on the form working.
            model.Email = agent.Email;
            model.UserName = agent.UserName;
            model.PackageId = agent.PackageId;
            model.IsActive = agent.IsActive;
            model.MustChangePassword = agent.MustChangePassword;
            model.DomainName = agent.DomainName;
            model.PromotionCode = agent.PromotionCode;

            if (blockedFields.Count > 0)
            {
                await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentEditBlocked",
                    $"Non-SuperAdmin attempted to change {string.Join(", ", blockedFields)} on agent '{agent.UserName}'. Change was not applied.");
            }
        }

        // 683 (audit 2026-11-26, A01-02): Active is shown on this form and not taken from it, for anyone.
        // Unticking it here blocked the sign-in and took the site offline with none of what Suspend does (no
        // PayPal cancellation, so a locked-out customer kept being charged: the fault 599 removed from
        // Deactivate), and ticking it on a suspended adviser left the suspension's dates behind. Suspend and
        // Activate on the adviser's page are the only doors.
        model.IsActive = agent.IsActive;

        // 683 (audit 2026-11-26, A01-18): while a PayPal subscription bills the adviser, the package is the subscription's
        // and is not changed here (the select is shown disabled with the billed package, so it posts nothing). A Super Admin's
        // "upgrade" was saved and shown in the lists, but the adviser kept what they pay for and the next billing sync wrote
        // it back. Restored before validation, as the fields above: a disabled select arrives empty.
        var billed = await BilledPackageAsync(id);
        var billedPackage = billed?.Name;
        var packageRefused = false;
        if (billed is { } bills)
        {
            packageRefused = model.PackageId != 0 && model.PackageId != agent.PackageId;
            // An older record with no package takes the billed one, so the form can still be saved.
            model.PackageId = agent.PackageId > 0 ? agent.PackageId : bills.RuleId;
        }

        ValidateAgentEdit(model, agent.Country);
        await ValidateUniqueAgentFieldsAsync(id, model);
        if (!ModelState.IsValid)
        {
            await LoadActivePackagesAsync(agent.PackageId);
            ViewBag.BilledPackage = billedPackage;
            return View(model);
        }

        // 683 (audit 2026-11-26, A01-11): every save was logged as "profile updated", so a sign-in email changed and put
        // back (the way to take an account over) left two lines that said nothing. The fields that ARE the account are
        // listed with their old and new values, read before ApplyEditModel writes them.
        var accountChanges = AccountFieldChanges(agent, model);
        // Decision 35 (2026-12-06): the address the adviser signed in with until this save, for the notice below.
        var previousEmail = (agent.Email ?? string.Empty).Trim();
        var packageChanged = agent.PackageId != model.PackageId;

        ApplyEditModel(agent, model);
        var emailChanged = previousEmail.Length > 0
            && !string.Equals(previousEmail, (agent.Email ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
        if (emailChanged)
        {
            // Decision 35 (2026-12-06), as the portal's Profile does since W01-08: a reset link already sent to the previous
            // address (perhaps a mailbox someone else now reads, the reason to move) must not still set a new password.
            agent.PasswordResetToken = null;
            agent.PasswordResetTokenExpiresAt = null;
        }

        await _agents.UpdateAsync(agent);
        if (packageChanged)
        {
            // 683 (TODO 735 item 4): a new package counts the team member seats afresh. The 14 days of decision 36 started
            // under the old package; a later shortfall under this one starts its own (TeamSeats sets the date again when it
            // next sees the account over the limit). Its own statement: a whole-row save never writes the column.
            await _db.AgentUsers.Where(a => a.Id == id && a.TeamOverLimitSince != null)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.TeamOverLimitSince, (DateTime?)null));
        }
        await LogAsync(id, "Edit", "Agent profile updated");
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentEdit", accountChanges.Count == 0
            ? $"Agent '{agent.UserName}' profile updated"
            : Short($"Agent '{agent.UserName}' profile updated; {string.Join("; ", accountChanges)}"));

        // Say what was refused. Silently discarding an edit is its own bug: the admin believes the
        // change took, and finds out later from a confused agent.
        TempData["Success"] = $"Agent {agent.UserName} updated.";
        // Decision 35 (2026-12-06): a new sign-in email is told to the previous address, which cannot be turned off. After
        // the save, and a notice that could not go changes nothing that was saved: the page says so instead.
        if (emailChanged)
        {
            TempData["Success"] = await SendEmailChangedNoticeAsync(agent, previousEmail)
                ? $"Agent {agent.UserName} updated. A security notice went to their previous email address."
                : $"Agent {agent.UserName} updated. The security notice to their previous email address could not be sent: tell them yourself.";
        }
        if (blockedFields.Count > 0)
        {
            TempData["Warning"] = $"Your other changes were saved, but the {string.Join(", ", blockedFields)} " +
                                  "can only be changed by a Super Admin. Please ask one to make that change.";
        }
        else if (packageRefused)
        {
            TempData["Warning"] = $"Your other changes were saved, but not the package: their PayPal subscription bills {billedPackage}, " +
                                  "and that decides what they get. They change it themselves on their Billing page.";
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    // 683 (audit 2026-11-26, A01-05): the adviser's paid invoices that count as revenue, newest first. The same
    // positive match the Revenue report uses: only an invoice on a hidden test package is left out, so one whose
    // billing row is missing still counts.
    private async Task<List<Invoice>> PaidRealInvoicesAsync(int agentId)
    {
        var testBillingIds = await _db.Billings.AsNoTracking()
            .Where(b => b.AgentUserId == agentId && b.BillingRule.IsHiddenTestPackage)
            .Select(b => b.Id)
            .ToListAsync();
        return await _db.Invoices.AsNoTracking()
            .Where(i => i.AgentUserId == agentId && i.IsPaid && i.Total > 0 && !testBillingIds.Contains(i.BillingId))
            .OrderByDescending(i => i.IssuedAt).ThenByDescending(i => i.Id)
            .ToListAsync();
    }

    // Read-only "what would be deleted" view. Deliberately the same predicates the erasure runs, so the
    // preview can never claim something different from what deletion actually does.
    [Authorize(Policy = "SuperAdmin")]
    public async Task<IActionResult> ErasurePreview(int id)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();
        ViewBag.Agent = agent;
        ViewBag.PaidInvoices = await PaidRealInvoicesAsync(id);   // 683 (A01-05): what "also erase the financial records" would take
        return View(await IPRO.DataAccess.AgentDataEraser.PreviewAsync(_db, id));
    }

    [HttpPost, ValidateAntiForgeryToken, Authorize(Policy = "SuperAdmin")]
    public async Task<IActionResult> Delete(int id, bool eraseFinancialRecords = false, string? confirmUserName = null)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();
        var userName = agent.UserName;

        // M15 (erasure wave 2026-08-26): a person the business OWES money cannot be deleted.
        // The refund queue is worked manually; deleting the agent either buried the Pending row
        // among retained records nobody revisits, or (eraseFinancialRecords) destroyed it
        // outright -- and the billing waves WIDENED this by minting refund rows from more doors.
        // Refused before anything is attempted: no lockout, no PayPal call, nothing.
        var unresolvedRefunds = (await _uow.SubscriptionChanges.FindAsync(c =>
            c.AgentUserId == id && c.RefundStatus == RefundStatus.Pending)).ToList();
        if (unresolvedRefunds.Count > 0)
        {
            var owedGross = unresolvedRefunds.Sum(c => c.RefundGrossAmount);
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentDeleteRefused",
                $"Agent '{userName}' (id {id}) NOT deleted: {unresolvedRefunds.Count} unresolved refund(s) " +
                $"totalling {owedGross:0.00} sit in the Refunds queue. Resolve them (Refunded or Waived) first.");
            TempData["Error"] = $"{userName} is owed {owedGross:0.00} across {unresolvedRefunds.Count} unresolved " +
                                "refund(s). Resolve them in the Refunds queue (mark Refunded or Waived) before " +
                                "deleting — deleting now would bury money the business owes.";
            return RedirectToAction(nameof(Details), new { id });
        }

        // 683 (audit 2026-11-26, A01-05; the owner's decision of 2026-11-28): erasing the financial records as well
        // takes the agent's username typed, and it is checked HERE. The only guards were the tick box's label and
        // the browser's "are you sure": a tick by mistake erased invoices the business keeps six years for tax,
        // with no way back. A real paid invoice does not stop the erase (the owner's own test accounts have paid
        // real money); the page lists what would go, and the name must be typed. Refused before anything is
        // attempted, as the refund check above is: no PayPal call, nothing deleted.
        var paidInvoices = eraseFinancialRecords ? await PaidRealInvoicesAsync(id) : new List<Invoice>();
        if (eraseFinancialRecords && !string.Equals((confirmUserName ?? string.Empty).Trim(), userName, StringComparison.Ordinal))
        {
            var wouldGo = paidInvoices.Count > 0
                ? $" {paidInvoices.Count} paid invoice(s) totalling {paidInvoices.Sum(i => i.Total):0.00} would have been erased."
                : string.Empty;
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentDeleteRefused",
                $"Agent '{userName}' (id {id}) NOT deleted: erasing the financial records was asked without the username typed.{wouldGo}");
            TempData["Error"] = $"Nothing was deleted. To erase {userName}'s financial records as well, type their username exactly " +
                                $"in the box under the tick.{wouldGo}";
            return RedirectToAction(nameof(ErasurePreview), new { id });
        }

        // Blob storage is resolved up front and treated as required, for the same reason billing is:
        // once the rows are deleted, the URLs of the agent's uploaded files are gone with them, so
        // proceeding without working storage would strand every file permanently and unrecoverably.
        IBlobStorageService blobs;
        try
        {
            blobs = _services.GetRequiredService<IBlobStorageService>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Blob storage unavailable; refusing to delete agent {AgentId}", id);
            TempData["Error"] = $"File storage isn't configured for the admin app, so {userName}'s uploaded files " +
                                "(logo, photo, documents, gallery) could not be deleted. The account was NOT deleted -- " +
                                "deleting the rows first would strand those files permanently. Set Azure__StorageConnectionString " +
                                "and Azure__StorageAccountName on the admin app, then retry.";
            return RedirectToAction(nameof(Details), new { id });
        }

        // Billing next, and fatal if it fails. Deleting the account while the PayPal subscription is
        // still live would keep charging a customer who no longer exists in the system, with no record
        // left to trace the charge back to -- strictly worse than refusing to delete.
        //
        // The active-subscription check has to happen here rather than relying on the return value:
        // CancelSubscriptionAsync returns false both when cancellation fails AND when there is simply
        // nothing to cancel. Treating those the same makes free/promo agents, and any agent whose
        // billing rows are already gone, permanently undeletable.
        var hasActiveSubscription = (await _uow.Billings.FindAsync(
            b => b.AgentUserId == id && b.Status == BillingStatus.Active)).Any();
        try
        {
            if (hasActiveSubscription && !await _billing.CancelSubscriptionAsync(id))
            {
                TempData["Error"] = $"Could not cancel {userName}'s PayPal subscription, so the account was NOT deleted. " +
                                    "Cancel the subscription in PayPal first, then retry -- otherwise billing would continue with no account attached.";
                return RedirectToAction(nameof(Details), new { id });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PayPal cancellation failed for agent {AgentId}; deletion aborted", id);
            TempData["Error"] = $"PayPal cancellation errored ({ex.Message}). Agent {userName} was NOT deleted.";
            return RedirectToAction(nameof(Details), new { id });
        }

        // 683 (the audit of 2026-11-26, A01-01): the cancellation just made can itself OWE a refund (an annual plan
        // cancelled early writes a Pending refund), and the check above ran before it. The erasure then went on in
        // the same request: the refund row lost its adviser (the Refunds list no longer showed it) or was erased with
        // the financial records. The same refusal as above, asked again now that the cancellation is done.
        var owedAfterCancel = await _db.SubscriptionChanges.AsNoTracking()
            .Where(c => c.AgentUserId == id && c.RefundStatus == RefundStatus.Pending)
            .Select(c => c.RefundGrossAmount)
            .ToListAsync();
        if (owedAfterCancel.Count > 0)
        {
            var owedGross = owedAfterCancel.Sum();
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentDeleteRefused",
                $"Agent '{userName}' (id {id}) NOT deleted: cancelling the subscription for the deletion left {owedAfterCancel.Count} refund(s) " +
                $"totalling {owedGross:0.00} in the Refunds queue. The subscription IS cancelled. Resolve the refund (Refunded or Waived), then delete.");
            TempData["Error"] = $"{userName}'s PayPal subscription was cancelled, and that cancellation owes them {owedGross:0.00} " +
                                "(now in the Refunds queue). The account was NOT deleted: resolve the refund (mark Refunded or Waived) first, " +
                                "then delete: deleting now would bury money the business owes.";
            return RedirectToAction(nameof(Details), new { id });
        }

        // Values needed after the rows are gone must be read while they still exist.
        var domainName = agent.DomainName;
        _db.ChangeTracker.Clear();

        // ROWS BEFORE FILES, since 2026-08-24 (audit finding C1). This ordering was the OPPOSITE
        // until today, and the reversal is deliberate:
        //
        //   The shared-file check can only tell "another agent still uses this" from "this was
        //   only ever mine" once this agent's own rows are gone. Deleting files first therefore
        //   made that check structurally impossible -- it ran inside EraseAsync, produced a
        //   correct filtered list, and the caller had already deleted the unfiltered one. A5-H12
        //   was shipped, tested and green on 2026-08-18 and never protected production once.
        //
        //   The old ordering existed for a real reason: rows are the only record of where an
        //   agent's files live, so a crash between the two once stranded 10 files permanently
        //   (2026-08-04). That risk is now carried by the log line below -- written before
        //   anything is destroyed, listing every candidate URL -- which makes stranding
        //   recoverable by hand. A wrongly deleted file that another agent still displays is not
        //   recoverable at all, so the trade goes this way.
        var plan = await IPRO.DataAccess.AgentDataEraser.PreviewAsync(_db, id);

        // The recovery record: even an unexpected crash mid-erasure leaves exactly which files
        // belonged to this agent, in the log, before a single byte is deleted.
        if (plan.Blobs.Count > 0)
        {
            // 700: at Warning. This line is the only record of the adviser's files if the erasure stops half-way,
            // and production's log does not keep Information.
            _logger.LogWarning("Deleting agent {AgentId} ({UserName}); candidate files: {BlobUrls}",
                id, userName, string.Join(" | ", plan.Blobs));
        }

        // ADMIN-6, reordered by the erasure wave (H11, 2026-08-26): the domain LIST is read here
        // -- it dies with the rows -- but the Azure unbind itself now runs AFTER the shred
        // commits. The old order unbound first, so a shred failure rolled back the rows while the
        // customer's live domain and certificate were already gone: their site dark, their
        // account "intact", and rebinding a manual DNS-and-cert crawl. The reversed trade: a
        // post-shred unbind failure leaves only a dangling binding on the Azure app (the site
        // already serves the not-published page), logged for manual cleanup -- annoying,
        // recoverable, and invisible to the customer. Same reasoning as ROWS BEFORE FILES.
        // 592: the list is no longer read here. The shred writes the domains' addresses down (DomainCleanups) in
        // its own transaction, and the domain job asks Azure again for any that do not go through below -- the
        // "manual cleanup" of a dangling binding never happened, and www.411trades.com was taken over that way.
        // Lazily resolved for the same reason the blob service is (see the _services comment above).
        var _azureDomains = _services.GetService<IPRO.Utility.IAzureDomainAutomationService>();

        // 683 (audit 2026-11-26, A01-20): PayPal was cancelled above, before the erasure. A failed or vetoed erasure said
        // "deactivated only, Activate restores it", and the owner pressed Activate believing billing carried on. The audit
        // line says it near its start, because the log keeps 500 characters and the error text can be long.
        var cancelledNote = hasActiveSubscription
            ? " Their PayPal subscription WAS cancelled before the erasure and stays cancelled: Activate does not start billing again (they subscribe again from Billing)."
            : string.Empty;
        var cancelledAudit = hasActiveSubscription ? " (their PayPal subscription WAS cancelled and stays cancelled after Activate)" : string.Empty;

        // M14 (erasure wave): an erase failure must never surface as a raw 500 with no audit
        // trail. The lockout inside EraseAsync precedes its transaction, so a failure here leaves
        // exactly the promised state -- locked out but intact, Activate restores -- and the admin
        // is told so, in the audit log and on screen.
        IPRO.DataAccess.AgentErasureReport report;
        try
        {
            report = await IPRO.DataAccess.AgentDataEraser.EraseAsync(_db, id, eraseFinancialRecords);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "EraseAsync failed for agent {AgentId}; rows rolled back, nothing external touched", id);
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentDeleteFailed",
                $"Agent '{userName}' (id {id}) NOT deleted{cancelledAudit}: the erasure failed ({ex.Message}). The transaction " +
                "rolled back — rows intact, no files deleted, domains still bound. The account is deactivated " +
                "only; use Activate to restore it, and investigate before retrying.");
            TempData["Error"] = $"Deletion FAILED for {userName}: {ex.Message}. Nothing was deleted — the account " +
                                "is deactivated only (Activate restores it). Their files and domains are untouched. " +
                                "Investigate before retrying." + cancelledNote;
            return RedirectToAction(nameof(Details), new { id });
        }

        // H10: the eraser VETOES a shred that would lose retained financial rows -- it rolls back
        // and returns nothing to delete. Stop here: the agent is locked out but otherwise intact
        // (Admin -> Activate restores them), and no file may be touched.
        if (report.RetentionViolated)
        {
            _logger.LogError(
                "RETENTION VIOLATION deleting agent {AgentId}: {Shortfall} retained financial rows would have been lost; erasure rolled back, no files deleted.",
                id, report.RetentionShortfallRows);
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentDeleteAborted",
                $"Agent '{userName}' (id {id}) NOT deleted{cancelledAudit}: {report.RetentionShortfallRows} retained financial row(s) " +
                "would have been destroyed by the shred. Transaction rolled back; no files deleted. The account is " +
                "deactivated -- use Activate to restore it. Investigate the FK cascade before retrying.");
            TempData["Error"] = $"Deletion ABORTED for {userName}: the shred would have destroyed " +
                                $"{report.RetentionShortfallRows} retained financial row(s), so nothing was deleted. " +
                                "The account has been deactivated only; use Activate to restore it. " +
                                "This needs investigation before any further deletions." + cancelledNote;
            return RedirectToAction(nameof(Details), new { id });
        }

        // H11: the shred has committed -- NOW the Azure bindings may go: the addresses the shred wrote down,
        // each once (553's short address only when it was ever pointed straight at the platform). 591: a host
        // another agent's row still names is that agent's site and stays. 592: whatever Azure does not confirm
        // now -- or everything, when the automation is not available here -- the domain job asks for again
        // until it does.
        if (_azureDomains != null)
        {
            var released = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
                .ToListAsync(_db.DomainCleanups.Where(c => c.FormerAgentUserId == id && c.DoneAt == null));
            await IPRO.Scheduler.DomainCleanupQueue.AttemptAsync(_db, _azureDomains, _services.GetService<IConfiguration>(), _logger, released);
        }

        // ONLY the eraser's filtered list may be deleted -- report.Blobs excludes files another
        // agent still references (report.SharedBlobsKept). Never plan.Blobs.
        var blobsDeleted = 0;
        foreach (var url in report.Blobs)
        {
            try
            {
                if (await blobs.DeleteAsync(url)) blobsDeleted++;
            }
            catch (Exception ex)
            {
                // A single unreachable blob shouldn't block the erasure; the URL is in the log above.
                _logger.LogError(ex, "Failed deleting blob {BlobUrl} for agent {AgentId}", url, id);
            }
        }

        // 683 (D01-03): files the eraser could not check are left in storage and named where they will be found
        // (Warning is captured in production's log; Information is not).
        var notCheckedNote = string.Empty;
        if (report.BlobsNotChecked.Count > 0)
        {
            _logger.LogWarning("Agent {AgentId} deleted; {Count} file(s) could not be checked for other users and were LEFT in storage: {Files}",
                id, report.BlobsNotChecked.Count, string.Join(" ", report.BlobsNotChecked));
            notCheckedNote = $" {report.BlobsNotChecked.Count} file(s) could not be checked and were left in storage; they are listed in the log.";
        }

        // 607: said "PayPal subscription cancelled" every time, also for an account that had none (the owner's
        // deletion of the 599 test account, 2026-10-26).
        var paypalNote = hasActiveSubscription ? "PayPal subscription cancelled" : "no PayPal subscription to cancel";
        var financialNote = eraseFinancialRecords
            ? "Financial records erased too (the username was typed to confirm): " + (paidInvoices.Count > 0
                ? $"{paidInvoices.Count} paid invoice(s) totalling {paidInvoices.Sum(i => i.Total):0.00} on real packages are gone from the books."
                : "no paid invoice on a real package among them.")
            : $"Financial records retained: {report.RetainedInvoices} invoices ({report.RetainedRows} rows).";
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentDelete",
            $"Agent '{userName}' (id {id}) permanently deleted; {paypalNote}. " +
            $"{report.TotalRows} rows across {report.TableCount} tables; {blobsDeleted}/{report.Blobs.Count} files removed; " +
            $"{report.SharedBlobsKept.Count} file(s) kept because another agent still references them.{notCheckedNote} {financialNote}");

        TempData["Warning"] = $"Agent {userName} deleted: {report.TotalRows} rows across {report.TableCount} tables, " +
                              $"{blobsDeleted} uploaded files, {paypalNote}. {financialNote}{notCheckedNote}";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken, Authorize(Policy = "SuperAdmin")]
    public async Task<IActionResult> ResetPassword(int id)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();

        var temporaryPassword = BuildTemporaryPassword();
        agent.PasswordHash = _hasher.HashPassword(agent, temporaryPassword);
        agent.MustChangePassword = true;
        agent.PasswordChangedAt = null;
        // X04-04: a reset link already waiting in a mailbox (perhaps one someone else reads, the reason for this reset)
        // would set a password over the temporary one within its hour; it ends here, as it does at every other
        // password change (AgentService.ChangePasswordAsync).
        agent.PasswordResetToken = null;
        agent.PasswordResetTokenExpiresAt = null;

        await _agents.UpdateAsync(agent);
        // 583: a new password unlocks sign-in at once.
        var signIn = new SignInAccount(SignInAccountKind.Adviser, agent.Id);
        if (await SignInLockout.ClearAsync(_db, signIn, DateTime.UtcNow))
            SignInLockout.LogCleared(_logger, signIn, $"temporary password by {CurrentAdminUsername}");
        await LogAsync(id, "ResetPassword", "Temporary password reset by Super Admin");
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentResetPassword", $"Temporary password reset for agent '{agent.UserName}'");

        TempData["Success"] = $"Temporary password for {agent.UserName} reset to: {temporaryPassword}";
        return RedirectToAction(nameof(Details), new { id });
    }

    // Decision 52 (2026-12-07): the invoices on this page are shown to the Super Admin role only, so sending one is too.
    [HttpPost, ValidateAntiForgeryToken, Authorize(Policy = "SuperAdmin")]
    public async Task<IActionResult> EmailInvoice(int id, int invoiceId)
    {
        var invoice = await _uow.Invoices.GetByIdAsync(invoiceId);
        if (invoice == null || invoice.AgentUserId != id)
        {
            return NotFound();
        }

        var result = await _billing.EmailPaidInvoiceAsync(invoiceId, force: true);
        if (result.Success)
        {
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentEmailInvoice", $"Invoice {invoice.InvoiceNumber} resent to agent id {id}");
        }
        TempData[result.Success ? "Success" : "Error"] = result.Success
            ? $"Invoice {invoice.InvoiceNumber} emailed to the agent's current email address."
            : result.Message;

        return RedirectToAction(nameof(Details), new { id });
    }

    // Pre-launch audit (2026-08-30): these carried no policy while every sensitive sibling
    // (Delete, ResetPassword, ErasurePreview, both Rebuilds) is SuperAdmin-only, and the
    // class-level AdminAccess policy is literally "is signed in". A Support admin could sign an
    // agent AND their whole team out instantly -- and Edit already blocks this same IsActive field
    // for non-SuperAdmins, so the buttons contradicted the documented intent.
    [Authorize(Policy = "SuperAdmin")]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Activate(int id)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();
        var wasSuspended = agent.SuspendedAt.HasValue;
        agent.IsActive = true;
        // 599: Activate ends a suspension. Billing stays cancelled; the adviser subscribes again from Billing.
        agent.SuspendedAt = null;
        agent.DataReviewDueAt = null;
        agent.DataReviewNoticeSentAt = null;
        await _agents.UpdateAsync(agent);
        await LogAsync(id, "Activate", "Agent activated");
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentActivate", $"Agent '{agent.UserName}' activated");
        TempData["Success"] = wasSuspended
            ? $"Agent {agent.UserName} is active again and can sign in. Their PayPal billing stays cancelled: they subscribe again from Billing, and their website comes back once they have a plan."
            : $"Agent {agent.UserName} activated.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // Pre-launch audit (2026-08-30): these carried no policy while every sensitive sibling
    // (Delete, ResetPassword, ErasurePreview, both Rebuilds) is SuperAdmin-only, and the
    // class-level AdminAccess policy is literally "is signed in". A Support admin could sign an
    // agent AND their whole team out instantly -- and Edit already blocks this same IsActive field
    // for non-SuperAdmins, so the buttons contradicted the documented intent.
    [Authorize(Policy = "SuperAdmin")]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Deactivate(int id)
    {
        var agent = await _agents.GetByIdAsync(id);
        if (agent == null) return NotFound();

        // 599 (the owner's decision of 2026-10-24): Deactivate is a SUSPENSION. It used to block sign-in
        // only, while PayPal kept charging and the website stayed up. Billing is cancelled FIRST, the same
        // way the adviser's own Cancel does it (any refund owed goes to the Refunds queue); if PayPal
        // refuses, nothing changes. Then sign-in is blocked (adviser, team, clients) and the public site
        // goes offline. Every row is kept; a year on the owner is emailed to keep or delete.
        var hasActiveSubscription = (await _uow.Billings.FindAsync(
            b => b.AgentUserId == id && b.Status == BillingStatus.Active)).Any();
        if (hasActiveSubscription)
        {
            bool cancelled;
            try { cancelled = await _billing.CancelSubscriptionAsync(id); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PayPal cancellation failed for agent {AgentId}; suspension aborted", id);
                cancelled = false;
            }
            if (!cancelled)
            {
                TempData["Error"] = $"Could not cancel {agent.UserName}'s PayPal subscription, so the account was NOT suspended and nothing changed. " +
                                    "Cancel the subscription in PayPal first, then retry.";
                return RedirectToAction(nameof(Details), new { id });
            }
        }

        await _agents.DeactivateAsync(id);
        var suspended = await _db.AgentUsers.FirstAsync(a => a.Id == id);
        var now = DateTime.UtcNow;
        suspended.SuspendedAt = now;
        suspended.DataReviewDueAt = now.AddYears(1);
        suspended.DataReviewNoticeSentAt = null;
        await _db.SaveChangesAsync();

        var billingNote = hasActiveSubscription ? "PayPal billing cancelled" : "no active PayPal subscription";
        await LogAsync(id, "Deactivate", $"Agent suspended ({billingNote})");
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentDeactivate",
            $"Agent '{agent.UserName}' suspended: {billingNote}, website offline, sign-in blocked; data kept, review due {suspended.DataReviewDueAt:yyyy-MM-dd}");
        TempData["Warning"] = $"{agent.UserName} is suspended: {billingNote}" +
            (hasActiveSubscription ? " (any refund owed is in Refunds)" : "") +
            $", website offline, sign-in blocked for them, their team and their clients. All data is kept; you'll be emailed on {suspended.DataReviewDueAt:MMMM d, yyyy} to keep it another year or delete it.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // 599: the yearly review's "keep" answer -- another year before the next email.
    [Authorize(Policy = "SuperAdmin")]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> KeepSuspendedData(int id)
    {
        var agent = await _db.AgentUsers.FirstOrDefaultAsync(a => a.Id == id);
        if (agent == null) return NotFound();
        if (agent.IsActive || agent.SuspendedAt == null)
        {
            TempData["Error"] = $"{agent.UserName} is not suspended.";
            return RedirectToAction(nameof(Details), new { id });
        }
        agent.DataReviewDueAt = DateTime.UtcNow.AddYears(1);
        agent.DataReviewNoticeSentAt = null;
        await _db.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "AgentKeepSuspendedData",
            $"Agent '{agent.UserName}': suspended data kept another year, next review {agent.DataReviewDueAt:yyyy-MM-dd}");
        TempData["Success"] = $"{agent.UserName}'s data is kept for another year; you'll be asked again on {agent.DataReviewDueAt:MMMM d, yyyy}.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // ProvisionHosting/PleskLogin removed 2026-08-04 along with the rest of the Plesk integration:
    // agent sites are hosted on Azure now, so there is no control panel to provision against or log
    // into. Agent domains are managed through AgentDomain + the domain automation job instead.

    // 607: the billing half of a suspension's log entry, in the suspended note's words; null when unknown.
    internal static string? SuspensionBillingNote(string? logEntry) =>
        logEntry == null ? null
        : logEntry.Contains("PayPal billing cancelled") ? "PayPal billing cancelled"
        : logEntry.Contains("no active PayPal subscription") ? "No subscription to cancel"
        : null;

    private async Task LogAsync(int agentId, string action, string desc)
    {
        await _uow.OperateLogs.AddAsync(new OperateLog { AgentUserId = agentId, Action = action, Module = "Agents", Description = desc, CreatedAt = DateTime.UtcNow });
        await _uow.SaveChangesAsync();
    }

    // Decision 52 (2026-12-07): what an admin account that is not a Super Admin reads about an adviser's plan: the
    // name and the status of the subscription that bills them, or of their newest one when none is active. No amount,
    // no PayPal id and no invoice is read for it.
    public sealed record PlanSummary(string PackageName, BillingStatus Status);

    public static async Task<PlanSummary?> PlanSummaryAsync(IPRODbContext db, int agentId)
    {
        var plan = await db.Billings.AsNoTracking()
            .Where(b => b.AgentUserId == agentId && b.Status == BillingStatus.Active)
            .OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id)
            .Select(b => new { b.BillingRuleId, b.Status })
            .FirstOrDefaultAsync();
        plan ??= await db.Billings.AsNoTracking()
            .Where(b => b.AgentUserId == agentId)
            .OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id)
            .Select(b => new { b.BillingRuleId, b.Status })
            .FirstOrDefaultAsync();
        if (plan == null) return null;
        var name = await db.BillingRules.AsNoTracking().Where(r => r.Id == plan.BillingRuleId).Select(r => r.PackageName).FirstOrDefaultAsync();
        return new PlanSummary(string.IsNullOrWhiteSpace(name) ? $"Package {plan.BillingRuleId}" : name, plan.Status);
    }

    // 683 (audit 2026-11-26, A01-21): every "InvoiceEmail" / "InvoiceEmailFailed" entry of these invoices.
    public static async Task<List<OperateLog>> InvoiceEmailLogsAsync(IPRODbContext db, int agentId, IReadOnlyCollection<int> invoiceIds)
    {
        if (invoiceIds.Count == 0) return new List<OperateLog>();
        var logs = await db.OperateLogs.AsNoTracking()
            .Where(l => l.AgentUserId == agentId && (l.Action == "InvoiceEmail" || l.Action == "InvoiceEmailFailed"))
            .ToListAsync();
        return logs.Where(l => invoiceIds.Any(invoiceId => IsInvoiceEmailFor(l, invoiceId))).ToList();
    }

    // 683 (audit 2026-11-26, A01-21): the newest email entry of one invoice. The page said "Email failed" whenever
    // any failure was logged, even when a resend after it went through; the latest attempt is what happened.
    public static OperateLog? NewestInvoiceEmail(IEnumerable<OperateLog> logs, int invoiceId) =>
        logs.Where(l => IsInvoiceEmailFor(l, invoiceId))
            .OrderByDescending(l => l.CreatedAt)
            .ThenByDescending(l => l.Id)
            .FirstOrDefault();

    // PayPalBillingService.SendPaidInvoiceEmailAsync writes "Invoice:<id>" for a sent email and
    // "Invoice:<id>:Email:...:Reason:..." for a failed one.
    private static bool IsInvoiceEmailFor(OperateLog log, int invoiceId) =>
        log.Action == "InvoiceEmail"
            ? log.Description == $"Invoice:{invoiceId}"
            : log.Action == "InvoiceEmailFailed" && log.Description.StartsWith($"Invoice:{invoiceId}:", StringComparison.OrdinalIgnoreCase);

    private async Task<T?> LoadDetailsPanelAsync<T>(Func<Task<T>> load, string panelName, List<string> warnings)
    {
        try
        {
            return await load();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load {PanelName} on agent details page.", panelName);
            warnings.Add($"{panelName} could not be loaded because some legacy data needs cleanup.");
            return default;
        }
    }

    // DeleteAgentOwnedDataAsync/RemoveEach removed 2026-08-04: they covered 15 entity types and had
    // fallen ~25 behind the schema, silently orphaning everything added since. Replaced by
    // IPRO.DataAccess.AgentDataEraser, which drives deletion from one declarative table map that also
    // powers the preview screen. Add new agent-owned tables there, not here.

    private static string BuildTemporaryPassword() => EncryptionService.GenerateToken(12);

    // 593: a team member with two-step sign-in on, for the agent record's Two-step card.
    public sealed record TwoStepTeamRow(int Id, string FullName, string Email, string Method, DateTime? CodeLockedUntil, int WrongCodes)
    {
        public bool Held => WrongCodes >= TwoStepStore.WrongCodesBeforeHold;
    }

    private static AgentEditViewModel ToEditModel(AgentUser agent) => new()
    {
        Id = agent.Id,
        UserName = agent.UserName ?? "",
        Email = agent.Email ?? "",
        FirstName = agent.FirstName ?? "",
        LastName = agent.LastName ?? "",
        Designation = agent.Designation ?? "",
        CompanyName = agent.CompanyName ?? "",
        CompanyAddress = agent.CompanyAddress ?? "",
        City = agent.City ?? "",
        Province = agent.Province ?? "",
        PostalCode = agent.PostalCode ?? "",
        Country = agent.Country ?? "",
        TimeZone = agent.TimeZone ?? "",
        Phone = agent.Phone ?? "",
        BusinessFax = agent.BusinessFax ?? "",
        CellPhone = agent.CellPhone ?? "",
        BusinessType = agent.BusinessType ?? "",
        DomainName = agent.DomainName ?? "",
        PackageId = agent.PackageId,
        PromotionCode = agent.PromotionCode ?? "",
        IsActive = agent.IsActive,
        MustChangePassword = agent.MustChangePassword
    };

    // 683 (audit 2026-11-26, A01-11): the account's own fields this save changes, "email a -> b", for the audit line.
    // Active is not among them: this form no longer changes it (A01-02).
    internal static List<string> AccountFieldChanges(AgentUser agent, AgentEditViewModel model)
    {
        var changes = new List<string>();
        void Compare(string field, string? before, string? after)
        {
            before ??= string.Empty;
            after ??= string.Empty;
            if (!string.Equals(before, after, StringComparison.Ordinal))
                changes.Add($"{field} '{before}' -> '{after}'");
        }
        Compare("email", agent.Email, model.Email);
        Compare("username", agent.UserName, model.UserName);
        Compare("setup domain", agent.DomainName, model.DomainName);
        Compare("promotion code", agent.PromotionCode, model.PromotionCode);
        if (agent.PackageId != model.PackageId) changes.Add($"package id {agent.PackageId} -> {model.PackageId}");
        if (agent.MustChangePassword != model.MustChangePassword)
            changes.Add(model.MustChangePassword ? "must change password: on" : "must change password: off");
        return changes;
    }

    private static void ApplyEditModel(AgentUser agent, AgentEditViewModel model)
    {
        agent.UserName = model.UserName;
        agent.Email = model.Email;
        agent.FirstName = model.FirstName;
        agent.LastName = model.LastName;
        agent.Designation = model.Designation ?? "";
        agent.CompanyName = model.CompanyName;
        agent.CompanyAddress = model.CompanyAddress ?? "";
        agent.City = model.City;
        agent.Province = model.Province;
        agent.PostalCode = model.PostalCode;
        agent.Country = model.Country;
        agent.TimeZone = model.TimeZone ?? "";
        agent.Phone = model.Phone;
        agent.BusinessFax = model.BusinessFax ?? "";
        agent.CellPhone = model.CellPhone ?? "";
        agent.BusinessType = model.BusinessType;
        agent.DomainName = model.DomainName ?? "";
        agent.PackageId = model.PackageId;
        agent.PromotionCode = model.PromotionCode ?? "";
        // 683 (A01-02): IsActive is not written here. Suspend (Deactivate) and Activate change it.
        agent.MustChangePassword = model.MustChangePassword;
    }

    private static void NormalizeAgent(AgentEditViewModel agent)
    {
        agent.UserName = agent.UserName?.Trim() ?? "";
        agent.Email = (agent.Email?.Trim() ?? "").ToLowerInvariant();
        agent.FirstName = agent.FirstName?.Trim() ?? "";
        agent.LastName = agent.LastName?.Trim() ?? "";
        agent.Designation = agent.Designation?.Trim() ?? "";
        agent.CompanyName = agent.CompanyName?.Trim() ?? "";
        agent.CompanyAddress = agent.CompanyAddress?.Trim() ?? "";
        agent.City = agent.City?.Trim() ?? "";
        agent.Province = agent.Province?.Trim() ?? "";
        agent.PostalCode = agent.PostalCode?.Trim() ?? "";
        agent.Country = agent.Country?.Trim() ?? "";
        agent.TimeZone = agent.TimeZone?.Trim() ?? "";
        agent.Phone = agent.Phone?.Trim() ?? "";
        agent.BusinessFax = agent.BusinessFax?.Trim() ?? "";
        agent.CellPhone = agent.CellPhone?.Trim() ?? "";
        agent.BusinessType = agent.BusinessType?.Trim() ?? "";
        agent.DomainName = CanonicalizeDomain(agent.DomainName);
        agent.PromotionCode = agent.PromotionCode?.Trim() ?? "";
    }

    // Canonical hostname form (audit #2, A2-H7): trimmed, lowercase, no trailing dot, IDN mapped
    // to punycode so visually-identical Unicode hostnames cannot dodge the ownership checks.
    // Malformed input is passed through unchanged; validation rejects it with a clear message.
    private static string CanonicalizeDomain(string? raw)
    {
        var value = (raw ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (value.Length == 0) return "";
        try
        {
            return new System.Globalization.IdnMapping().GetAscii(value);
        }
        catch (ArgumentException)
        {
            return value;
        }
    }

    // 683 (audit 2026-11-26, A01-06): the adviser's country and province decide iPro's own sales tax, and this form took
    // any text for both: "CAN" was sold tax-free, and Canada with "Ontaro" saved here and was refused only at the
    // adviser's next checkout. The owner's decision (2026-12-03, entry 32): a fixed list on this form. These are the
    // sign-up form's own choices (Register and Profile); a stored value not on them is kept, shown "(as typed)".
    public static readonly string[] AdviserCountryOptions = { "Canada", "United States", "Other" };

    public static readonly string[] AdviserProvinceOptions =
    {
        "Alberta", "British Columbia", "Manitoba", "New Brunswick", "Newfoundland", "Northwest Territories", "Nova Scotia",
        "Nunavut", "Ontario", "Prince Edward Island", "Quebec", "Saskatchewan", "Yukon Territory"
    };

    private void ValidateAgentEdit(AgentEditViewModel agent, string? storedCountry)
    {
        if (string.IsNullOrWhiteSpace(agent.UserName)) ModelState.AddModelError("", "Username is required.");
        if (string.IsNullOrWhiteSpace(agent.Email)) ModelState.AddModelError("", "Email is required.");
        if (string.IsNullOrWhiteSpace(agent.FirstName)) ModelState.AddModelError("", "First name is required.");
        if (string.IsNullOrWhiteSpace(agent.LastName)) ModelState.AddModelError("", "Last name is required.");
        if (string.IsNullOrWhiteSpace(agent.CompanyName)) ModelState.AddModelError("", "Company name is required.");
        if (string.IsNullOrWhiteSpace(agent.City)) ModelState.AddModelError("", "City is required.");
        if (string.IsNullOrWhiteSpace(agent.Province)) ModelState.AddModelError("", "Province is required.");
        if (string.IsNullOrWhiteSpace(agent.PostalCode)) ModelState.AddModelError("", "Postal code is required.");
        if (string.IsNullOrWhiteSpace(agent.Country)) ModelState.AddModelError("", "Country is required.");
        // 683 (A01-06): a new country comes from the list; the stored one may stay as it is.
        else if (!AdviserCountryOptions.Contains(agent.Country, StringComparer.OrdinalIgnoreCase)
                 && !string.Equals(agent.Country, storedCountry?.Trim(), StringComparison.OrdinalIgnoreCase))
            ModelState.AddModelError("", "Choose the country from the list.");
        // 683 (A01-06): a Canadian address needs a real province, as checkout asks (TaxAddress).
        if (TaxAddress.Problem(agent.Country, agent.Province) != null)
            ModelState.AddModelError("", "Choose a Canadian province or territory from the list: iPro charges its sales tax by province.");
        if (string.IsNullOrWhiteSpace(agent.Phone)) ModelState.AddModelError("", "Business phone is required.");
        if (string.IsNullOrWhiteSpace(agent.BusinessType)) ModelState.AddModelError("", "Business type is required.");
        if (agent.PackageId <= 0) ModelState.AddModelError("", "Package is required.");
    }

    private async Task ValidateUniqueAgentFieldsAsync(int id, AgentEditViewModel agent)
    {
        var existingUserName = await _uow.AgentUsers.FirstOrDefaultAsync(a => a.UserName == agent.UserName && a.Id != id);
        if (existingUserName != null) ModelState.AddModelError("", "Username is already used by another agent.");

        var existingEmail = await _uow.AgentUsers.FirstOrDefaultAsync(a => a.Email == agent.Email && a.Id != id);
        if (existingEmail != null) ModelState.AddModelError("", "Email is already used by another agent.");

        var stored = await _uow.AgentUsers.FirstOrDefaultAsync(a => a.Id == id);

        // 683 (audit 2026-11-26, A01-19): the portal's one sign-in form tries an adviser and a team member for the same
        // name, so an adviser given a team member's email counted each of their own wrong passwords against that member
        // and locked them out. TeamController keeps an email unique across both; so does this form when the email changes.
        if (!string.IsNullOrWhiteSpace(agent.Email)
            && !string.Equals(agent.Email, stored?.Email, StringComparison.OrdinalIgnoreCase)
            && await _uow.TeamMembers.FirstOrDefaultAsync(t => t.Email == agent.Email) != null)
            ModelState.AddModelError("", "Email is already used by a team member's sign-in. Each sign-in needs its own email address.");

        // 683 (audit 2026-11-26, A01-16): a cleared Setup Domain took the site's free address away (and a second one failed
        // with an error page, the column being unique). Refused when it clears a value; an older blank record still saves.
        if (string.IsNullOrWhiteSpace(agent.DomainName) && !string.IsNullOrWhiteSpace(stored?.DomainName))
        {
            var freeZone = (_services.GetService<IConfiguration>()?["App:TemporarySiteRootDomain"] ?? "247advisers.com").Trim().ToLowerInvariant();
            ModelState.AddModelError("", $"Setup domain is required: it is the website's free address (like agentname.{freeZone}).");
        }

        if (!string.IsNullOrWhiteSpace(agent.DomainName))
        {
            var domain = agent.DomainName;

            // Audit #2 (A2-H7): the value must be a bare canonical hostname before any comparison
            // means anything. CanonicalizeDomain already lowercased, stripped a trailing dot and
            // punycoded it; anything still carrying URL machinery is rejected outright.
            if (domain.IndexOfAny(new[] { '/', ':', '?', '#', '@', ' ' }) >= 0)
            {
                ModelState.AddModelError("", "Setup domain must be a bare domain name (like agentname.247advisers.com) - no http://, paths, ports or spaces.");
                return;
            }
            // 592: the setup domain is the free site's address. Any other name set here would be served as this
            // agent's site with no proof that the agent owns it (a binding left behind in Azure is enough); an
            // agent's own domain is added on their My Website page, where they prove it. Checked only when the
            // value changes, so an older record is not refused for an unrelated edit.
            var zone = (_services.GetService<IConfiguration>()?["App:TemporarySiteRootDomain"] ?? "247advisers.com").Trim().ToLowerInvariant();
            var current = stored?.DomainName ?? string.Empty;
            if (!string.Equals(current, domain, StringComparison.OrdinalIgnoreCase) &&
                !domain.EndsWith("." + zone, StringComparison.Ordinal))
            {
                ModelState.AddModelError("", $"Setup domain must be under {zone} (like agentname.{zone}). An agent's own domain is added on their My Website page, where they prove it is theirs.");
                return;
            }
            // 683 (audit 2026-11-26, A01-16): one name, then the zone. The free-address certificate covers *.{zone} only,
            // so "a.b.{zone}" saved here had no certificate. Asked only when the value changes, like the rule above.
            if (!string.Equals(current, domain, StringComparison.OrdinalIgnoreCase) &&
                !IsFreeAddressLabel(domain[..^(zone.Length + 1)]))
            {
                ModelState.AddModelError("", $"Setup domain must be one name before .{zone}, of letters, digits and dashes (like agentname.{zone}).");
                return;
            }
            // 683 (W07-08): nor a name the platform keeps under the free-site domain (www, app, support, mail...).
            // Asked only when the value changes, like the rule above, so an older record is not refused for an
            // unrelated edit.
            if (!string.Equals(current, domain, StringComparison.OrdinalIgnoreCase) &&
                domain.EndsWith("." + zone, StringComparison.Ordinal) &&
                IPRO.Utility.FreeAddressNames.IsReserved(domain[..^(zone.Length + 1)]))
            {
                ModelState.AddModelError("", "That hostname is reserved by the platform.");
                return;
            }
            // 675: and the two names the free-address certificate uses: the one the certificate check reads, and the
            // Azure DNS zone Let's Encrypt's record lives in (a sign-up name is letters and digits only; these have a dash).
            if (domain is "247advisers.com" or "www.247advisers.com" or "iproadvisers.com"
                || domain.EndsWith(".iproadvisers.com", StringComparison.Ordinal)
                || domain.EndsWith(".azurewebsites.net", StringComparison.Ordinal)
                || domain == "certificate-check." + zone
                || domain == FreeAddressCertificateService.ZoneName(zone)
                || domain.EndsWith("." + FreeAddressCertificateService.ZoneName(zone), StringComparison.Ordinal))
            {
                ModelState.AddModelError("", "That hostname is reserved by the platform.");
                return;
            }

            // Public resolution treats root and www forms of a hostname as the same site, so the
            // ownership check must too -- an exact-string comparison let www.victim.example be
            // assigned while another agent owned victim.example (A2-H7).
            var root = domain.StartsWith("www.", StringComparison.Ordinal) ? domain[4..] : domain;
            var www = "www." + root;

            var existingDomain = await _uow.AgentUsers.FirstOrDefaultAsync(a =>
                (a.DomainName == domain || a.DomainName == root || a.DomainName == www) && a.Id != id);
            if (existingDomain != null) ModelState.AddModelError("", "Domain is already used by another agent.");

            var websiteClash = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
                .AnyAsync(_db.AgentWebsites, w => w.AgentUserId != id &&
                    (w.CustomDomain == domain || w.CustomDomain == root || w.CustomDomain == www));
            var domainClash = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
                .AnyAsync(_db.AgentDomains, d => d.AgentUserId != id &&
                    (d.DomainName == domain || d.DomainName == root || d.DomainName == www
                     || d.RootDomain == root || d.WwwDomain == www));
            if (websiteClash || domainClash)
            {
                ModelState.AddModelError("", "Domain is already claimed by another agent's website or domain binding.");
            }
        }
    }

    // 683 (audit 2026-11-26, A01-16): one DNS label: letters, digits and dashes, not starting or ending with a dash.
    internal static bool IsFreeAddressLabel(string label) =>
        label.Length is > 0 and <= 63
        && label[0] != '-' && label[^1] != '-'
        && label.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    // 683 (audit 2026-11-26, A01-17): the adviser's own package is offered too when it is no longer active. The list had
    // only active packages, so for an adviser on a retired one nothing was chosen and the form could not be saved until
    // another package was picked, which was then written to the adviser.
    private async Task LoadActivePackagesAsync(int currentPackageId = 0)
    {
        var packages = await _uow.BillingRules.FindAsync(p => p.IsActive || (currentPackageId > 0 && p.Id == currentPackageId));
        ViewBag.Packages = packages
            .OrderBy(GetPackageRank)
            .ThenBy(p => p.MonthlyPrice <= 0 ? decimal.MaxValue : p.MonthlyPrice)
            .ThenBy(p => p.PackageName)
            .ToList();
    }

    private static int GetPackageRank(BillingRule package) => package.PackageName switch
    {
        "IPro Silver" => 1,
        "IPro Gold" => 2,
        "IPro Platinum" => 3,
        "Broker Package" => 4,
        _ => 50
    };
}
