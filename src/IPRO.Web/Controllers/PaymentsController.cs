using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

// 527 (2026-09-28): the adviser's payment methods. The adviser enters what each service gave them
// -- a PayPal.me name, a Stripe Payment Link, a Square link, an Interac e-Transfer email, any other
// link -- and every invoice they send shows a Pay button per method. No account on iPro's side.
// The Stripe Connect actions (slice 1, 2026-09-27) stay for the day the platform has keys; until
// then their card is not shown. Behind the client-invoicing entitlement, like the invoices.
[Authorize]
public class PaymentsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IStripeConnectService _stripe;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IConfiguration _configuration;
    private readonly IDataProtector _stateProtector;
    private readonly IPRO.Email.IEmailService _email;
    private readonly ILogger<PaymentsController> _logger;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public PaymentsController(IPRODbContext db, IStripeConnectService stripe, IPackageEntitlementService entitlements, IConfiguration configuration, IDataProtectionProvider dataProtectionProvider,
        IPRO.Email.IEmailService email, ILogger<PaymentsController> logger)
    {
        _db = db;
        _email = email;
        _logger = logger;
        _stripe = stripe;
        _entitlements = entitlements;
        _configuration = configuration;
        _stateProtector = dataProtectionProvider.CreateProtector("IPRO.Web.Payments.StripeState.v1");
    }

    public async Task<IActionResult> Index()
    {
        var gate = await RequireAccessAsync();
        if (gate != null) return gate;
        return View(await BuildModelAsync(null));
    }

    // Every method is checked before anything is written: one bad entry sends the whole form back
    // with the message beside that field and nothing changed.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(PaymentsForm form)
    {
        var gate = await RequireAccessAsync();
        if (gate != null) return gate;

        var values = new Dictionary<string, string>();
        Check(PaymentMethodKinds.PayPal, form.PayPal, "Form.PayPal", values);
        Check(PaymentMethodKinds.Stripe, form.StripeLink, "Form.StripeLink", values);
        Check(PaymentMethodKinds.Square, form.SquareLink, "Form.SquareLink", values);
        Check(PaymentMethodKinds.ETransfer, form.ETransferEmail, "Form.ETransferEmail", values);
        Check(PaymentMethodKinds.Other, form.OtherLink, "Form.OtherLink", values);
        var note = (form.ETransferNote ?? string.Empty).Trim();
        if (note.Length > PaymentMethodLinks.NoteMaxLength)
        {
            ModelState.AddModelError("Form.ETransferNote", $"Keep the note under {PaymentMethodLinks.NoteMaxLength} characters.");
        }
        if (!ModelState.IsValid) return View("Index", await BuildModelAsync(form));

        // 678 (audit A-1): what was there before, for the owner's change email.
        var before = (await _db.AgentPaymentMethods.AsNoTracking().Where(m => m.AgentUserId == AgentId).ToListAsync())
            .ToDictionary(m => m.Method, m => (m.Value, m.Note));

        foreach (var method in PaymentMethodKinds.All)
        {
            var value = values[method];
            if (value.Length == 0) await DeleteAsync(method);
            else await UpsertAsync(method, value, method == PaymentMethodKinds.ETransfer ? note : string.Empty);
        }

        // The Profile's single link from before 527 is retired for this adviser: this page is the one place now.
        var agentId = AgentId;
        var empty = string.Empty;
        await _db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.DefaultPaymentLink, empty));

        var after = PaymentMethodKinds.All.Where(m => values[m].Length > 0)
            .ToDictionary(m => m, m => (values[m], m == PaymentMethodKinds.ETransfer ? note : string.Empty));
        await NotifyOwnerAsync(PaymentChangeNotice.Compare(before, after));

        TempData["Success"] = values.Values.Any(v => v.Length > 0)
            ? "Saved. Your invoices now show a Pay button for each method you entered."
            : "Saved. Your invoices offer no payment method until you enter one here.";
        return RedirectToAction(nameof(Index));
    }

    // -- Stripe Connect (slice 1, 2026-09-27): dormant until the platform has keys -------------------

    // Stripe only redirects back to an address registered in the platform's Connect settings, so
    // the request first bounces to the canonical host (the Google Calendar precedent), then goes to
    // Stripe with a signed state that names the adviser and the minute.
    public async Task<IActionResult> StripeConnect()
    {
        var canonicalUrl = PortalUrlHelper.CanonicalRedirectUrlIfNeeded(Request, _configuration);
        if (canonicalUrl != null) return Redirect(canonicalUrl);

        var gate = await RequireAccessAsync();
        if (gate != null) return gate;

        if (!_stripe.IsConfigured)
        {
            TempData["Error"] = "Stripe is not set up on this platform yet.";
            return RedirectToAction(nameof(Index));
        }

        var state = _stateProtector.Protect($"{AgentId}|{DateTime.UtcNow.Ticks}");
        return Redirect(_stripe.BuildAuthorizationUrl(PortalUrlHelper.StripeRedirectUri(_configuration), state));
    }

    // The registered address, as a literal route (485's lesson with Google).
    [HttpGet("/Payments/StripeCallback")]
    public async Task<IActionResult> StripeCallback(string? code, string? state, string? error)
    {
        var gate = await RequireAccessAsync();
        if (gate != null) return gate;

        if (!string.IsNullOrWhiteSpace(error))
        {
            TempData["Error"] = "The Stripe connection was cancelled or refused.";
            return RedirectToAction(nameof(Index));
        }

        int agentIdFromState;
        try
        {
            var parts = _stateProtector.Unprotect(state ?? string.Empty).Split('|');
            agentIdFromState = int.Parse(parts[0]);
            if (DateTime.UtcNow.Ticks - long.Parse(parts[1]) > TimeSpan.FromMinutes(10).Ticks)
            {
                TempData["Error"] = "The Stripe connection request expired. Please try again.";
                return RedirectToAction(nameof(Index));
            }
        }
        catch
        {
            TempData["Error"] = "The Stripe connection request was invalid. Please try again.";
            return RedirectToAction(nameof(Index));
        }
        if (agentIdFromState != AgentId) return Forbid();

        if (string.IsNullOrWhiteSpace(code))
        {
            TempData["Error"] = "Stripe did not return an authorization code.";
            return RedirectToAction(nameof(Index));
        }

        try
        {
            var account = await _stripe.ExchangeCodeAsync(code);
            var connection = await _db.AgentPaymentConnections.FirstOrDefaultAsync(c => c.AgentUserId == AgentId && c.Provider == PaymentProviders.Stripe);
            if (connection == null)
            {
                connection = new AgentPaymentConnection { AgentUserId = AgentId, Provider = PaymentProviders.Stripe };
                await _db.AgentPaymentConnections.AddAsync(connection);
            }
            connection.ExternalAccountId = account.AccountId;
            connection.DisplayName = account.DisplayName;
            connection.IsLive = account.LiveMode;
            connection.IsActive = true;
            connection.ConnectedAt = DateTime.UtcNow;
            connection.DisconnectedAt = null;
            connection.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            TempData["Success"] = $"Stripe connected{(string.IsNullOrWhiteSpace(account.DisplayName) ? string.Empty : " as " + account.DisplayName)}.";
            await NotifyOwnerAsync(new[] { new PaymentChangeNotice.Line("Stripe account (card payments)", null,
                string.IsNullOrWhiteSpace(account.DisplayName) ? "connected" : $"connected: {account.DisplayName}") });
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
        }
        catch (Exception ex)
        {
            // 683 (audit 2026-11-26, W04-13): Stripe timing out, a dropped connection or an answer that is not JSON
            // ended on the error page in the middle of connecting, with no way back. Logged, said, and back to Payments.
            _logger.LogWarning(ex, "Stripe connection for agent {AgentId} could not be finished.", AgentId);
            TempData["Error"] = "Stripe could not be reached to finish the connection. Please try again in a few minutes.";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> StripeDisconnect()
    {
        var gate = await RequireAccessAsync();
        if (gate != null) return gate;

        var connection = await _db.AgentPaymentConnections.FirstOrDefaultAsync(c => c.AgentUserId == AgentId && c.Provider == PaymentProviders.Stripe && c.IsActive);
        if (connection == null)
        {
            TempData["Error"] = "Stripe is not connected.";
            return RedirectToAction(nameof(Index));
        }

        // 683 (audit 2026-11-26, D01-02; TODO 702 item 7): the page said "Stripe disconnected" whatever Stripe had
        // answered, and closed iPro's own record: a refusal or no answer left iPro authorised on the adviser's Stripe
        // account with nothing on the page to say so and no button left to try again. Now the record is closed only
        // when Stripe confirms (or says iPro is not connected any more). Otherwise NOTHING is changed: the connection
        // stays as it is, which is the truth (iPro is still connected, invoices still offer the card payment), and
        // the adviser is told it did not work and to try again.
        // 709 (2): two advisers can connect the same Stripe account, and one disconnect at Stripe ends iPro's access for
        // both: the other adviser's card payments would stop. As when an adviser is deleted (StripeDeauthorizationJob),
        // Stripe is then not asked: only this adviser's connection is closed, and the page says what stays.
        var accountId = connection.ExternalAccountId;
        var usedByAnother = await _db.AgentPaymentConnections.AsNoTracking()
            .AnyAsync(c => c.Id != connection.Id && c.Provider == PaymentProviders.Stripe && c.IsActive && c.ExternalAccountId == accountId);
        StripeDeauthorizeOutcome outcome;
        try
        {
            outcome = usedByAnother ? StripeDeauthorizeOutcome.Disconnected : await _stripe.TryDeauthorizeAsync(accountId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Stripe gave no answer to agent {AgentId}'s disconnect.", AgentId);
            outcome = StripeDeauthorizeOutcome.Unreachable;
        }
        if (outcome is not (StripeDeauthorizeOutcome.Disconnected or StripeDeauthorizeOutcome.AlreadyDisconnected))
        {
            _logger.LogWarning("Agent {AgentId}'s Stripe disconnect was not confirmed by Stripe ({Outcome}); the connection is left as it is.", AgentId, outcome);
            TempData["Error"] = "Stripe did not confirm the disconnection, so nothing was changed: iPro is still connected to your Stripe account and your invoices still offer card payment. " +
                                "Please try again in a few minutes. If it keeps happening, you can remove iPro's access in your own Stripe dashboard, then press Disconnect here again.";
            return RedirectToAction(nameof(Index));
        }
        connection.IsActive = false;
        connection.DisconnectedAt = DateTime.UtcNow;
        connection.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Stripe disconnected. Invoices go back to the payment methods you entered on this page." +
            (usedByAnother ? " Another iPro account still uses the same Stripe account, so iPro stays listed in that Stripe account's dashboard until it is disconnected there too." : "");
        await NotifyOwnerAsync(new[] { new PaymentChangeNotice.Line("Stripe account (card payments)", "connected", null) });
        return RedirectToAction(nameof(Index));
    }

    // -- helpers -------------------------------------------------------------------------------------

    private void Check(string method, string? raw, string field, Dictionary<string, string> values)
    {
        if (PaymentMethodLinks.TryNormalize(method, raw, out var value, out var error))
        {
            values[method] = value;
            return;
        }
        values[method] = string.Empty;
        ModelState.AddModelError(field, error);
    }

    // Set-based, like the reminder settings (523): an update when the row exists, else an insert
    // that a concurrent second save turns into an update.
    private async Task UpsertAsync(string method, string value, string note)
    {
        var agentId = AgentId;
        var now = DateTime.UtcNow;
        var updated = await _db.AgentPaymentMethods
            .Where(m => m.AgentUserId == agentId && m.Method == method)
            .ExecuteUpdateAsync(u => u
                .SetProperty(m => m.Value, value)
                .SetProperty(m => m.Note, note)
                .SetProperty(m => m.UpdatedAt, now));
        if (updated > 0) return;

        await _db.Database.ExecuteSqlInterpolatedAsync($@"INSERT INTO `AgentPaymentMethods`
            (`AgentUserId`, `Method`, `Value`, `Note`, `CreatedAt`, `UpdatedAt`)
            VALUES ({agentId}, {method}, {value}, {note}, {now}, {now})
            ON DUPLICATE KEY UPDATE `Value` = {value}, `Note` = {note}, `UpdatedAt` = {now}");
    }

    private async Task DeleteAsync(string method)
    {
        var agentId = AgentId;
        await _db.AgentPaymentMethods.Where(m => m.AgentUserId == agentId && m.Method == method).ExecuteDeleteAsync();
    }

    private async Task<PaymentsViewModel> BuildModelAsync(PaymentsForm? posted)
    {
        var agentId = AgentId;
        ViewBag.AgentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, agentId);   // 639: the dates on the page
        var saved = await _db.AgentPaymentMethods.AsNoTracking().Where(m => m.AgentUserId == agentId).ToListAsync();
        var legacy = saved.Count == 0
            ? await _db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.DefaultPaymentLink).FirstOrDefaultAsync()
            : null;
        legacy = string.IsNullOrWhiteSpace(legacy) ? null : legacy.Trim();
        var stripe = await _db.AgentPaymentConnections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.AgentUserId == agentId && c.Provider == PaymentProviders.Stripe && c.IsActive);
        return new PaymentsViewModel
        {
            Form = posted ?? FormFrom(saved, legacy),
            HasSavedMethods = saved.Count > 0,
            LegacyLink = legacy,
            StripeConfigured = _stripe.IsConfigured,
            Stripe = stripe
        };
    }

    private static PaymentsForm FormFrom(List<AgentPaymentMethod> saved, string? legacy)
    {
        string? Of(string method) => saved.FirstOrDefault(m => m.Method == method)?.Value;
        var form = new PaymentsForm
        {
            PayPal = Of(PaymentMethodKinds.PayPal),
            StripeLink = Of(PaymentMethodKinds.Stripe),
            SquareLink = Of(PaymentMethodKinds.Square),
            ETransferEmail = Of(PaymentMethodKinds.ETransfer),
            ETransferNote = saved.FirstOrDefault(m => m.Method == PaymentMethodKinds.ETransfer)?.Note,
            OtherLink = Of(PaymentMethodKinds.Other)
        };
        if (saved.Count == 0 && PaymentMethodLinks.FromLegacyLink(legacy) is { } legacyEntry)
        {
            switch (legacyEntry.Method)
            {
                case PaymentMethodKinds.PayPal: form.PayPal = legacyEntry.Value; break;
                case PaymentMethodKinds.Stripe: form.StripeLink = legacyEntry.Value; break;
                case PaymentMethodKinds.Square: form.SquareLink = legacyEntry.Value; break;
                default: form.OtherLink = legacyEntry.Value; break;
            }
        }
        return form;
    }

    // 678 (audit A-1): the owner hears of every change to where clients' money goes. A failed send is logged and
    // never undoes or blocks the save.
    private async Task NotifyOwnerAsync(IReadOnlyList<PaymentChangeNotice.Line> lines)
    {
        if (lines.Count == 0) return;
        var agentId = AgentId;
        try
        {
            var owner = await _db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId)
                .Select(a => new { a.Email, a.FirstName, a.LastName }).FirstOrDefaultAsync();
            if (owner == null || string.IsNullOrWhiteSpace(owner.Email)) return;
            // TODO 748 (X02-03): one save is one email, and nothing counted them: a script on the signed-in account
            // changing a link back and forth sent one each time from iPro's own address. Twenty an hour for the
            // account (PaymentChangeNoticesAnHour); by then the owner has twenty emails saying their payment
            // details are being changed. The save stands either way, as it does when the send fails.
            if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, agentId, AdviserSendAllowances.PaymentChangeNotice,
                    AdviserSendAllowances.PaymentChangeNoticesAnHour, DateTime.UtcNow))
            {
                _logger.LogWarning("Payment-details change notice to agent {AgentId} was not sent: the account has had {Most} of them in the last hour.",
                    agentId, AdviserSendAllowances.PaymentChangeNoticesAnHour);
                return;
            }
            var zone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, agentId);
            var local = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, zone);
            var when = $"on {local:MMMM d, yyyy} at {local:h:mm tt}";
            var url = $"{PortalUrlHelper.GetAgentPortalBaseUrl(_configuration)}/Payments";
            var result = await _email.SendDetailedAsync(owner.Email, $"{owner.FirstName} {owner.LastName}".Trim(),
                PaymentChangeNotice.Subject, PaymentChangeNotice.Html(owner.FirstName, lines, when, url));
            if (!result.Success)
            {
                // TODO 748 (X04-03): the log gets the provider's own answer, not the sentence an adviser reads.
                _logger.LogWarning("Payment-details change notice to agent {AgentId} was not sent: {Error}", agentId, result.DetailOrMessage);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Payment-details change notice to agent {AgentId} failed.", agentId);
        }
    }

    private async Task<IActionResult?> RequireAccessAsync()
    {
        // 678 (audit A-1): where clients' money goes is the owner's alone; the middleware refuses team members first.
        if (OwnerOnlyAreas.IsTeamMember(User))
        {
            TempData["Error"] = OwnerOnlyAreas.Message;
            return Redirect("/portal/Dashboard");
        }
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientInvoicing);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }
}
