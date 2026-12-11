using System.Security.Claims;
using System.Text.Json;
using IPRO.Billing;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace IPRO.Web.Controllers;

[Authorize]
public class BillingController : Controller
{
    private readonly IBillingService _billing;
    private readonly IUnitOfWork _uow;
    private readonly IConfiguration _configuration;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IPRODbContext _db;
    private readonly ILogger<BillingController> _logger;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    // IPRODbContext, not IUnitOfWork: the session-host check needs AgentDomains and IUnitOfWork has
    // no repository for it.
    public BillingController(IBillingService billing, IUnitOfWork uow, IConfiguration configuration, IPackageEntitlementService entitlements, IPRODbContext db, ILogger<BillingController> logger)
    {
        _billing = billing;
        _uow = uow;
        _configuration = configuration;
        _entitlements = entitlements;
        _db = db;
        _logger = logger;
    }

    // 683 (audit 2026-11-26, W11-12): billing is the account owner's alone, and this controller says so itself, as
    // Payments, Google Calendar and Team do. Only the path list in Program.cs (OwnerOnlyAreas, "/Billing") kept a team
    // member out: a Billing action given a route of its own, or the controller renamed, would have let an assistant
    // subscribe, cancel or change the package with nothing failing. Every action here is refused for a team member's
    // sign-in; PayPal's webhook carries no sign-in at all, so it is never one.
    [NonAction]
    public override void OnActionExecuting(Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext context)
    {
        if (OwnerOnlyAreas.IsTeamMember(User))
        {
            TempData["Error"] = OwnerOnlyAreas.Message;
            context.Result = Redirect("/portal/Dashboard");
            return;
        }
        base.OnActionExecuting(context);
    }

    // Session-host-aware (WEB-H-1): the PayPal return/cancel URLs must come back to the host the
    // buyer's host-only auth cookie lives on, or CapturePaymentAsync never runs. The literals live
    // in PortalUrlHelper — one producer, so the AccountController signup path cannot drift again.
    private Task<string> BuildBillingActionUrlAsync(string action) =>
        PortalUrlHelper.BuildBillingActionUrlAsync(Request, _configuration, _db, action, _logger);

    public async Task<IActionResult> Index()
    {
        // 683 (W01-03): a subscription PayPal's own message started (the buyer never came back to this site) is
        // welcomed when its holder next opens Billing or the Dashboard. Nothing is owed almost always: one look-up.
        await SignupWelcome.SendIfOwedAsync(HttpContext, AgentId);
        ViewBag.Packages     = await _billing.GetPackagesAsync();
        // Unfiltered, unlike ViewBag.Packages: resolving the agent's OWN current/pending package by id
        // must never depend on whether that package is still offered for browsing (IsHiddenTestPackage,
        // and in principle any future package retired from sale) -- only what to offer new subscribers
        // should be filtered, not what an existing subscriber already has.
        ViewBag.AllPackages  = await _uow.BillingRules.GetAllAsync();
        var activeSubscription = await _billing.GetActiveSubscriptionAsync(AgentId);
        ViewBag.Subscription = activeSubscription;
        // 638 (found 2026-11-20 checking DOCS/06): an adviser who keeps their own website pays no setup fee (646), but the
        // package cards still said "+ $X one-time setup".
        ViewBag.KeepsOwnWebsite = await IPRO.DataAccess.OwnWebsitePreference.IsChosenAsync(_db, AgentId);
        // 503: the stored amount is not the next charge while a limited promotion is running out
        // (see NextCharge) -- the page printed "$3.00" for a charge PayPal made at $60.00 plus tax.
        ViewBag.NextCharge = activeSubscription == null
            ? null
            : await NextCharge.ForAsync(_db, activeSubscription, DateTime.UtcNow);
        // AUDIT H2: a cancelled agent still owns everything up to PaidThroughAt, but nothing on
        // this page knew that -- so it showed no current package, suppressed the lock banner, fell
        // through to a stale "Trial active" line, and offered Subscribe buttons that billed for
        // time already paid for. The row is surfaced so the page can tell the truth.
        ViewBag.PaidThroughBilling = await _db.Billings.AsNoTracking()
            .Where(b => b.AgentUserId == AgentId
                        && (b.Status == BillingStatus.Cancelled || b.Status == BillingStatus.Expired)
                        && b.PaidThroughAt != null
                        && b.PaidThroughAt > DateTime.UtcNow)
            .OrderByDescending(b => b.PaidThroughAt)
            .FirstOrDefaultAsync();
        ViewBag.PendingChange = await _billing.GetPendingChangeAsync(AgentId);
        ViewBag.Invoices     = await _billing.GetInvoicesAsync(AgentId);
        ViewBag.PackageFeatures = await _uow.PackageFeatures.GetAllAsync();
        var isAccessGated = await _entitlements.IsAccessGatedAsync(AgentId);
        ViewBag.IsAccessGated = isAccessGated;
        var agent = await _uow.AgentUsers.GetByIdAsync(AgentId);
        ViewBag.TrialEndsAt = agent?.TrialEndsAt;
        ViewBag.AgentTimeZone = agent?.TimeZone;

        if (isAccessGated)
        {
            // Distinguishes "just downgraded, pick your new package back up" from an otherwise
            // identical-looking generic lapsed-billing gate (H-7 follow-up, second-opinion audit
            // 2026-07-25) - without this, an agent who scheduled a downgrade has no on-page cue
            // that they're here to finish that specific switch, only the email that was sent.
            var appliedDowngrades = await _uow.SubscriptionChanges.FindAsync(c =>
                c.AgentUserId == AgentId && c.ChangeType == SubscriptionChangeType.Downgrade && c.Status == SubscriptionChangeStatus.Applied);
            var mostRecentDowngrade = appliedDowngrades.OrderByDescending(c => c.AppliedAt).FirstOrDefault();
            if (mostRecentDowngrade != null)
            {
                ViewBag.PendingDowngradeCompletionPackage = await _uow.BillingRules.GetByIdAsync(mostRecentDowngrade.RequestedBillingRuleId);
                // The term the agent originally asked for ("Silver ANNUALLY") used to be stored on
                // the change and then forgotten at completion; surfacing it here lets the banner
                // remind them which billing period they picked.
                ViewBag.PendingDowngradeCompletionPeriod = mostRecentDowngrade.Period;
            }
        }

        return View();
    }

    public async Task<IActionResult> Invoice(int id)
    {
        var invoice = await _uow.Invoices.FirstOrDefaultAsync(i => i.Id == id && i.AgentUserId == AgentId);
        if (invoice == null)
        {
            return NotFound();
        }

        invoice.Billing = await _uow.Billings.GetByIdAsync(invoice.BillingId) ?? invoice.Billing;
        invoice.LineItems = (await _uow.InvoiceLineItems.FindAsync(i => i.InvoiceId == invoice.Id))
            .OrderBy(i => i.SortOrder)
            .ToList();

        ViewBag.Agent = await _uow.AgentUsers.GetByIdAsync(AgentId);
        ViewBag.Package = invoice.Billing == null
            ? null
            : await _uow.BillingRules.GetByIdAsync(invoice.Billing.BillingRuleId);
        // 514: the supplier's details come from SuperAdmin -> Company Details (BillingCompanyProfiles),
        // each blank field falling back to the setting that served before; nothing is hardcoded here.
        var company = await BillingCompanyDetails.LoadAsync(_db, key => _configuration[key]);
        ViewBag.CompanyName = company.Name;
        ViewBag.CompanyEmail = company.Email;
        ViewBag.CompanyWebsite = company.Website;
        ViewBag.CompanyTaxNumber = company.TaxRegistrationNumber;
        ViewBag.CompanyAddressLines = company.AddressLines;

        return View(invoice);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Subscribe(int billingRuleId, BillingPeriod period, string? downgradeMode = null)
    {
        var result = await _billing.CreateSubscriptionAsync(
            AgentId,
            billingRuleId,
            period,
            await BuildBillingActionUrlAsync(nameof(PayPalReturn)),
            await BuildBillingActionUrlAsync(nameof(Cancel)),
            downgradeMode);

        if (!result.Success)
        {
            TempData["Error"] = result.Message;
            return RedirectToAction(nameof(Index));
        }

        if (result.RequiresPayment && !string.IsNullOrWhiteSpace(result.ApprovalUrl))
        {
            return Redirect(result.ApprovalUrl);
        }

        TempData["Success"] = result.Message;
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> PayPalReturn(string token, string subscription_id)
    {
        var result = await _billing.CapturePaymentAsync(AgentId, !string.IsNullOrWhiteSpace(subscription_id) ? subscription_id : token);
        if (result.Success)
        {
            // 683 (W01-03): the welcome email a sign-up was owed goes now that its subscription has started.
            await SignupWelcome.SendIfOwedAsync(HttpContext, AgentId);
            TempData["Success"] = result.Message;
        }
        else
        {
            TempData["Error"] = result.Message;
        }

        return RedirectToAction(nameof(Index));
    }

    // 683 (audit 2026-11-26, W04-20): the unused Success action is gone; it told anyone who opened /Billing/Success that a
    // subscription was activated, checking nothing. PayPal comes back to PayPalReturn.
    public async Task<IActionResult> Cancel(string? token, string? subscription_id = null)
    {
        // 683 (audit 2026-11-26, B01-26): a subscription checkout's invoice holds the I- id, which PayPal sends as
        // subscription_id; token alone never matched it, so the checkout stayed Pending (its promotion slot held and a
        // "payment pending" email to come). The subscription id first, as PayPalReturn does, then the token.
        var cancelled = !string.IsNullOrWhiteSpace(subscription_id)
                        && await _billing.CancelPendingPaymentByOrderAsync(AgentId, subscription_id);
        cancelled = cancelled || await _billing.CancelPendingPaymentByOrderAsync(AgentId, token ?? string.Empty);
        TempData[cancelled ? "Warning" : "Error"] = cancelled
            ? "PayPal checkout was cancelled. You can choose a package again when you are ready."
            : "PayPal checkout was cancelled, but we could not find the pending checkout to close.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResumePayment(int invoiceId)
    {
        var result = await _billing.ResumePaymentAsync(
            AgentId,
            invoiceId,
            await BuildBillingActionUrlAsync(nameof(PayPalReturn)),
            await BuildBillingActionUrlAsync(nameof(Cancel)));

        if (!result.Success)
        {
            TempData["Error"] = result.Message;
            return RedirectToAction(nameof(Index));
        }

        if (result.RequiresPayment && !string.IsNullOrWhiteSpace(result.ApprovalUrl))
        {
            return Redirect(result.ApprovalUrl);
        }

        TempData["Success"] = result.Message;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelPendingPayment(int invoiceId)
    {
        var cancelled = await _billing.CancelPendingPaymentAsync(AgentId, invoiceId);
        TempData[cancelled ? "Success" : "Error"] = cancelled
            ? "Pending payment cancelled. You can choose a package again when you are ready."
            : "We could not cancel that pending payment.";

        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelScheduledChange()
    {
        var result = await _billing.CancelScheduledChangeAsync(AgentId);
        TempData[result.Success ? "Success" : "Error"] = result.Message;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelSubscription()
    {
        // The result used to be discarded and "Subscription cancelled." shown unconditionally. If
        // PayPal refused the cancellation the agent was told it had worked and kept being charged,
        // with the portal agreeing with them. Telling someone their billing has stopped is a promise
        // about their money; it has to be true.
        // 683 (audit 2026-11-26, W04-10): the service answers false both when PayPal refuses and when nothing is active
        // (a second tab, a double click). With nothing active the adviser was told billing "may continue"; and the
        // outcome below was read from the newest Cancel row, not the one this cancel made. The subscription is read
        // first, so the answer and the outcome both belong to it.
        var active = await _billing.GetActiveSubscriptionAsync(AgentId);
        if (active == null)
        {
            TempData["Warning"] = NothingActiveToCancel;
            return RedirectToAction(nameof(Index));
        }
        if (await _billing.CancelSubscriptionAsync(AgentId))
        {
            // The cancel just wrote its outcome (DOCS/22); read it back so the promise on screen
            // is the computed one, not a generic line.
            var outcome = await _db.SubscriptionChanges.AsNoTracking()
                .Where(c => c.AgentUserId == AgentId && c.ChangeType == SubscriptionChangeType.Cancel && c.BillingId == active.Id)
                .OrderByDescending(c => c.Id)
                .FirstOrDefaultAsync();
            var paidThrough = await _db.Billings.AsNoTracking()
                .Where(b => b.Id == active.Id && b.AgentUserId == AgentId && b.Status == BillingStatus.Cancelled && b.PaidThroughAt != null)
                .Select(b => b.PaidThroughAt)
                .FirstOrDefaultAsync();

            var msg = "Subscription cancelled. You will not be billed again.";
            // 683 (audit 2026-11-26, W04-22): the last day of access in the adviser's own zone, not the UTC date.
            if (paidThrough != null)
            {
                var lastDay = AgentTimeZoneHelper.FromUtc(paidThrough.Value, await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId));
                msg += $" You keep full access until {lastDay:MMMM d, yyyy}.";
            }
            // H15: refunds are MANUAL (DOCS/22 -- no code moves money; the owner works a queue),
            // and PayPal's ~180-day portal-refund window can already be closed by the time a
            // month 6-9 annual cancel lands here. The old copy promised "will be sent ... within
            // a few business days" unconditionally -- a promise about a process that does not
            // exist. Say what actually happens, in both window states.
            if (outcome != null && outcome.RefundGrossAmount > 0m)
            {
                msg += outcome.RefundWindowEndsAt == null || outcome.RefundWindowEndsAt > DateTime.UtcNow
                    ? $" A refund of ${outcome.RefundGrossAmount:N2} {outcome.Currency} (incl. tax) for your unused prepaid time has been queued; our team processes refunds manually to your original PayPal payment, usually within a few business days."
                    : $" A refund of ${outcome.RefundGrossAmount:N2} {outcome.Currency} (incl. tax) for your unused prepaid time is owed to you. Because the original payment is past PayPal's refund window, our team will contact you to arrange it.";
            }
            TempData["Success"] = msg;
        }
        else if (await _billing.GetActiveSubscriptionAsync(AgentId) == null)
        {
            // Cancelled meanwhile by another tab or by PayPal's own notice: nothing is left to bill.
            TempData["Warning"] = NothingActiveToCancel;
        }
        else
        {
            TempData["Error"] = "We could not confirm the cancellation with PayPal, so your subscription " +
                                "has NOT been cancelled and billing may continue. Please try again in a few " +
                                "minutes, and contact support if it keeps failing.";
        }

        return RedirectToAction(nameof(Index));
    }

    internal const string NothingActiveToCancel =
        "There is no active subscription to cancel, so nothing was changed. It may already have been cancelled, for example in another tab; this page shows where your plan stands.";

    // The single seam PayPal money strings enter through (LOW-2, wave 5). PayPal always sends
    // invariant "678.00"; parsing with the HOST culture read that as 67800 on any comma-decimal
    // culture ("." = thousands separator) -- a $60,000-class invoice plus a poisoned
    // Billing.Amount the day the hosting culture ever changes. Invariant, like every other money
    // parse in the service layer.
    internal static bool TryParsePayPalAmount(string? raw, out decimal amount)
        => decimal.TryParse(raw, System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out amount);

    // 691: the body has a size, and a body that is not JSON is answered 400; it used to be a server error (500, with
    // a stack trace in the log) for anything a stranger posted here.
    [RequestSizeLimit(IPRO.Web.Infrastructure.WebhookBodies.MostBytes)]
    [AllowAnonymous, HttpPost("/billing/webhook")]
    // X02-06: PayPal is the caller, with no browser and no form token; PayPal's signature, checked by the service, is the key.
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Webhook()
    {
        // 683 (the sweeps of 2026-12-10, X02-02): a post PayPal does not vouch for is counted per address, and past
        // MissLimit.WrongSecretsAMinute in a minute that address is answered 429 before anything is read or PayPal is
        // asked. A genuine notice is never counted, so PayPal's own addresses are never refused. (A stranger who
        // copies the header shapes from PayPal's documentation passes the cheap checks in the billing service and
        // would otherwise cost one signed call to PayPal per post.)
        var notAddressed = HttpContext.Connection.RemoteIpAddress == null;   // nothing to count per address
        var visitor = IPRO.Web.Infrastructure.MissLimit.KeyFor(WebhookDoor, HttpContext);
        if (!notAddressed && IPRO.Web.Infrastructure.MissLimit.IsOver(visitor, IPRO.Web.Infrastructure.MissLimit.WrongSecretsAMinute, DateTime.UtcNow))
            return IPRO.Web.Infrastructure.MissLimit.Refused(Response);

        string payload;
        try
        {
            using var reader = new StreamReader(Request.Body);
            payload = await reader.ReadToEndAsync();
        }
        catch (BadHttpRequestException tooLarge)
        {
            return StatusCode(tooLarge.StatusCode);   // 413: larger than any notice PayPal sends
        }
        if (string.IsNullOrWhiteSpace(payload))
        {
            return BadRequest();
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return BadRequest();
        }
        using var parsed = document;
        if (document.RootElement.ValueKind != JsonValueKind.Object) return BadRequest();
        // 683 (audit 2026-11-26, W04-11): a field read only when it is text. GetString on a number or an object threw,
        // and a stranger's body with "event_type": 1 or "total": 5 was a server error with a stack trace in the log.
        var eventType = document.RootElement.TryGetProperty("event_type", out var eventTypeElement) && eventTypeElement.ValueKind == JsonValueKind.String
            ? eventTypeElement.GetString() ?? string.Empty
            : string.Empty;
        var resource = document.RootElement.TryGetProperty("resource", out var resourceElement)
            ? resourceElement
            : default;
        var amount = 0m;
        if (resource.ValueKind == JsonValueKind.Object &&
            resource.TryGetProperty("amount", out var amountElement) &&
            amountElement.ValueKind == JsonValueKind.Object &&
            amountElement.TryGetProperty("total", out var totalElement) && totalElement.ValueKind == JsonValueKind.String)
        {
            TryParsePayPalAmount(totalElement.GetString(), out amount);
        }
        else if (resource.ValueKind == JsonValueKind.Object &&
            resource.TryGetProperty("amount", out amountElement) &&
            amountElement.ValueKind == JsonValueKind.Object &&
            amountElement.TryGetProperty("value", out var valueElement) && valueElement.ValueKind == JsonValueKind.String)
        {
            TryParsePayPalAmount(valueElement.GetString(), out amount);
        }

        var headers = new PayPalWebhookHeaders
        {
            TransmissionId = Request.Headers["PayPal-Transmission-Id"].ToString(),
            TransmissionTime = Request.Headers["PayPal-Transmission-Time"].ToString(),
            TransmissionSignature = Request.Headers["PayPal-Transmission-Sig"].ToString(),
            CertificateUrl = Request.Headers["PayPal-Cert-Url"].ToString(),
            AuthenticationAlgorithm = Request.Headers["PayPal-Auth-Algo"].ToString()
        };

        var handled = await _billing.HandleWebhookAsync(eventType, payload, headers, amount);
        if (!handled && !notAddressed)
            IPRO.Web.Infrastructure.MissLimit.Miss(visitor, IPRO.Web.Infrastructure.MissLimit.WrongSecretsAMinute, DateTime.UtcNow);
        return handled ? Ok() : Unauthorized();
    }

    internal const string WebhookDoor = "paypal-webhook";
}
