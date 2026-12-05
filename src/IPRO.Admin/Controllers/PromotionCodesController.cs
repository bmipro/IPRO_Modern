using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Admin.Controllers;

[Authorize(Policy = "SuperAdmin")]
public class PromotionCodesController : Controller
{
    private readonly IUnitOfWork _uow;
    private readonly IAdminAuditLogService _auditLog;
    private readonly IPRODbContext _db;

    public PromotionCodesController(IUnitOfWork uow, IAdminAuditLogService auditLog, IPRODbContext db)
    {
        _uow = uow;
        _auditLog = auditLog;
        _db = db;
    }

    private int CurrentAdminId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
    private string CurrentAdminUsername => User.Identity?.Name ?? "unknown";

    public async Task<IActionResult> Index()
    {
        var codes = (await _uow.PromotionCodes.GetAllAsync()).ToList();
        var packages = (await _uow.BillingRules.GetAllAsync()).ToDictionary(p => p.Id, p => p.PackageName);
        ViewBag.PackageNames = packages;
        // 508: which codes work with one billing period only (no row = both).
        ViewBag.PeriodLimits = (await _db.PromotionCodePeriodLimits.AsNoTracking().ToListAsync())
            .ToDictionary(l => l.PromotionCodeId, l => l.Period);
        return View(codes.OrderByDescending(c => c.CreatedAt));
    }

    public async Task<IActionResult> Create()
    {
        ViewBag.Packages = (await _uow.BillingRules.GetAllAsync()).OrderBy(p => p.PackageName).ToList();
        return View("Edit", new PromotionCode { IsActive = true });
    }

    public async Task<IActionResult> Edit(int id)
    {
        var code = await _uow.PromotionCodes.GetByIdAsync(id);
        if (code == null) return NotFound();

        ViewBag.Packages = (await _uow.BillingRules.GetAllAsync()).OrderBy(p => p.PackageName).ToList();
        ViewBag.AppliesTo = (await PromotionCodePeriod.LimitAsync(_db, code.Id))?.ToString() ?? "";
        return View(code);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(PromotionCode model, string? appliesTo = null)
    {
        model.Code = model.Code?.Trim().ToUpperInvariant() ?? string.Empty;
        model.Description = model.Description?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(model.Code))
        {
            ModelState.AddModelError(nameof(model.Code), "Code is required.");
        }
        else
        {
            var duplicate = await _uow.PromotionCodes.ExistsAsync(p => p.Id != model.Id && p.Code == model.Code);
            if (duplicate)
            {
                ModelState.AddModelError(nameof(model.Code), "That code is already in use.");
            }
            // 532: one field takes both kinds of code at sign-up, so a promotion code may never equal an
            // adviser's Refer a Friend code.
            else if (await _db.ReferralCodes.AnyAsync(r => r.Code == model.Code))
            {
                ModelState.AddModelError(nameof(model.Code), "That code is an adviser's Refer a Friend code. Choose another.");
            }
        }

        if (model.RecurringDiscountType != PromoDiscountType.None && model.RestrictedBillingRuleId == null)
        {
            ModelState.AddModelError(nameof(model.RestrictedBillingRuleId), "A recurring-price discount must be restricted to one package (PayPal plans are package-specific).");
        }

        if (model.RecurringDiscountType != PromoDiscountType.None && model.RecurringDiscountValue <= 0)
        {
            ModelState.AddModelError(nameof(model.RecurringDiscountValue), "Enter a discount value greater than zero.");
        }

        if (model.RecurringDiscountType != PromoDiscountType.None && model.RecurringDurationCycles == null && model.RestrictedBillingRuleId != null)
        {
            var restrictedPackage = await _uow.BillingRules.GetByIdAsync(model.RestrictedBillingRuleId.Value);
            if (restrictedPackage != null)
            {
                // 683 (audit 2026-11-26, A02-15): only the billing periods the package sells (a price above 0) and the
                // code's "Applies to" allows are tested. A package with no annual price failed this test for every
                // permanent discount, as its "annual price" of 0 was already at $0.
                var period = PromotionCodePeriod.Parse(appliesTo);
                var monthlyOffered = restrictedPackage.MonthlyPrice > 0 && period != BillingPeriod.Annually;
                var annualOffered = restrictedPackage.AnnualPrice > 0 && period != BillingPeriod.Monthly;
                var discountedMonthly = monthlyOffered ? ComputeDiscountedAmount(restrictedPackage.MonthlyPrice, model.RecurringDiscountType, model.RecurringDiscountValue) : 1m;
                var discountedAnnual = annualOffered ? ComputeDiscountedAmount(restrictedPackage.AnnualPrice, model.RecurringDiscountType, model.RecurringDiscountValue) : 1m;
                var effectiveSetupFee = model.SetupFeeDiscountType != PromoDiscountType.None
                    ? ComputeDiscountedAmount(restrictedPackage.SetupFee, model.SetupFeeDiscountType, model.SetupFeeDiscountValue)
                    : restrictedPackage.SetupFee;

                // A permanent discount that zeroes out the recurring price is only supported when the setup
                // fee is also fully discounted (a genuine "free forever" comp, activated without PayPal at all).
                // If a setup fee would still be due, there's no way to represent "one-time paid, then free
                // forever" as a single PayPal recurring plan.
                if ((discountedMonthly <= 0 || discountedAnnual <= 0) && effectiveSetupFee > 0)
                {
                    ModelState.AddModelError(nameof(model.RecurringDurationCycles),
                        "A permanent discount can't bring the recurring price to $0 or less while a setup fee is still due — PayPal doesn't support that combination. Either fully discount the setup fee too (a true free-forever comp), set a limited duration instead (e.g. 1 for \"first cycle free\"), or reduce the discount.");
                }
            }
        }

        if (model.SetupFeeDiscountType != PromoDiscountType.None && model.SetupFeeDiscountValue <= 0)
        {
            ModelState.AddModelError(nameof(model.SetupFeeDiscountValue), "Enter a setup fee discount value greater than zero.");
        }

        // 683 (audit 2026-11-26, A02-15): the ranges a code must be inside to work at checkout. A duration of 0 cycles
        // was saved and every customer who used the code was told it "can't be set up with PayPal"; a percent over 100
        // and a negative or zero cap made no sense either. Blank still means forever and unlimited.
        foreach (var (field, message) in RangeProblems(model))
        {
            ModelState.AddModelError(field, message);
        }

        if (!ModelState.IsValid)
        {
            ViewBag.Packages = (await _uow.BillingRules.GetAllAsync()).OrderBy(p => p.PackageName).ToList();
            ViewBag.AppliesTo = appliesTo ?? "";
            return View(model);
        }

        var isNew = model.Id == 0;
        var savedId = model.Id;
        PromotionCode? created = null;
        if (isNew)
        {
            // 631: the new code is the fields the form shows. Its redemption count, its cached PayPal plans and
            // any package the request names around it are the server's: a crafted post set them before.
            created = new PromotionCode
            {
                Code = model.Code,
                Description = model.Description,
                IsActive = model.IsActive,
                ExpiresAt = model.ExpiresAt,
                MaxRedemptions = model.MaxRedemptions,
                RestrictedBillingRuleId = model.RestrictedBillingRuleId,
                RecurringDiscountType = model.RecurringDiscountType,
                RecurringDiscountValue = model.RecurringDiscountValue,
                RecurringDurationCycles = model.RecurringDurationCycles,
                SetupFeeDiscountType = model.SetupFeeDiscountType,
                SetupFeeDiscountValue = model.SetupFeeDiscountValue,
                CreatedAt = DateTime.UtcNow
            };
            await _uow.PromotionCodes.AddAsync(created);
        }
        else
        {
            var existing = await _uow.PromotionCodes.GetByIdAsync(model.Id);
            if (existing == null) return NotFound();

            var pricingChanged =
                existing.RecurringDiscountType != model.RecurringDiscountType ||
                existing.RecurringDiscountValue != model.RecurringDiscountValue ||
                existing.RecurringDurationCycles != model.RecurringDurationCycles ||
                existing.RestrictedBillingRuleId != model.RestrictedBillingRuleId;

            existing.Code = model.Code;
            existing.Description = model.Description;
            existing.IsActive = model.IsActive;
            existing.ExpiresAt = model.ExpiresAt;
            existing.MaxRedemptions = model.MaxRedemptions;
            existing.RestrictedBillingRuleId = model.RestrictedBillingRuleId;
            existing.RecurringDiscountType = model.RecurringDiscountType;
            existing.RecurringDiscountValue = model.RecurringDiscountValue;
            existing.RecurringDurationCycles = model.RecurringDurationCycles;
            existing.SetupFeeDiscountType = model.SetupFeeDiscountType;
            existing.SetupFeeDiscountValue = model.SetupFeeDiscountValue;

            if (pricingChanged)
            {
                // Cached PayPal plan ids no longer match the new pricing/duration; clear so a fresh plan is created next use.
                existing.PayPalPromoPlanIdMonthly = string.Empty;
                existing.PayPalPromoPlanIdAnnual = string.Empty;
            }

            _uow.PromotionCodes.Update(existing);
        }

        await _uow.SaveChangesAsync();
        if (created != null) savedId = created.Id;
        // 508: the billing period the code works with, in its own table (no row = both). After the save,
        // so a new code has its id.
        var periodLimit = PromotionCodePeriod.Parse(appliesTo);
        await PromotionCodePeriod.SetAsync(_db, savedId, periodLimit);
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, isNew ? "PromotionCodeCreate" : "PromotionCodeEdit", $"Promotion code '{model.Code}' {(isNew ? "created" : "updated")} ({(periodLimit.HasValue ? PromotionCodePeriod.Words(periodLimit.Value) + " only" : "monthly and annual billing")})");
        TempData["Success"] = "Promotion code saved.";
        return RedirectToAction(nameof(Index));
    }

    internal static List<(string Field, string Message)> RangeProblems(PromotionCode model)
    {
        var problems = new List<(string Field, string Message)>();
        if (model.RecurringDiscountType != PromoDiscountType.None && model.RecurringDurationCycles is < 1)
            problems.Add((nameof(model.RecurringDurationCycles), "Enter a duration of 1 cycle or more, or leave it blank for a permanent discount."));
        if (model.RecurringDiscountType == PromoDiscountType.PercentOff && model.RecurringDiscountValue > 100)
            problems.Add((nameof(model.RecurringDiscountValue), "A percent off cannot be more than 100."));
        if (model.SetupFeeDiscountType == PromoDiscountType.PercentOff && model.SetupFeeDiscountValue > 100)
            problems.Add((nameof(model.SetupFeeDiscountValue), "A setup fee percent off cannot be more than 100."));
        if (model.MaxRedemptions is < 1)
            problems.Add((nameof(model.MaxRedemptions), "Enter a maximum of 1 use or more, or leave it blank for no limit. To stop a code, turn Active off."));
        return problems;
    }

    private static decimal ComputeDiscountedAmount(decimal original, PromoDiscountType type, decimal value) => type switch
    {
        PromoDiscountType.PercentOff => Math.Max(0, Math.Round(original * (1 - value / 100m), 2)),
        PromoDiscountType.FlatAmountOff => Math.Max(0, original - value),
        _ => original
    };

    public async Task<IActionResult> Redemptions(int id)
    {
        var code = await _uow.PromotionCodes.GetByIdAsync(id);
        if (code == null) return NotFound();

        var redemptions = (await _uow.PromotionCodeRedemptions.FindAsync(r => r.PromotionCodeId == id))
            .OrderByDescending(r => r.RedeemedAt)
            .ToList();
        var agents = (await _uow.AgentUsers.GetAllAsync()).ToDictionary(a => a.Id);
        var packageNames = (await _uow.BillingRules.GetAllAsync()).ToDictionary(p => p.Id, p => p.PackageName);

        ViewBag.Code = code;
        ViewBag.Agents = agents;
        ViewBag.PackageNames = packageNames;
        return View(redemptions);
    }
}
