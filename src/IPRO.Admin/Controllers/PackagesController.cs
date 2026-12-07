using System.Security.Claims;
using IPRO.Admin.Models;
using IPRO.Billing;
using IPRO.Business.Interfaces;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IPRO.Admin.Controllers;

[Authorize(Policy = "SuperAdmin")]
public class PackagesController : Controller
{
    private const int Unlimited = -1;
    private readonly IUnitOfWork _uow;
    private readonly IBillingService _billing;
    private readonly IAdminAuditLogService _auditLog;

    public PackagesController(IUnitOfWork uow, IBillingService billing, IAdminAuditLogService auditLog)
    {
        _uow = uow;
        _billing = billing;
        _auditLog = auditLog;
    }

    private int CurrentAdminId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
    private string CurrentAdminUsername => User.Identity?.Name ?? "unknown";

    public async Task<IActionResult> Index()
    {
        var packages = (await _uow.BillingRules.GetAllAsync()).ToList();
        var features = (await _uow.PackageFeatures.GetAllAsync()).ToList();
        var templates = (await _uow.WebsiteTemplates.GetAllAsync())
            .ToDictionary(t => t.Id, t => t.Name);

        var model = packages
            .OrderBy(p => p.MonthlyPrice <= 0 ? decimal.MaxValue : p.MonthlyPrice)
            .ThenBy(p => p.PackageName)
            .Select(p => new PackageListViewModel
            {
                Id = p.Id,
                PackageName = p.PackageName,
                Description = p.Description,
                MonthlyPrice = p.MonthlyPrice,
                AnnualPrice = p.AnnualPrice,
                SetupFee = p.SetupFee,
                SetupFeeWaived = p.SetupFeeWaived,
                SetupFeeWaivedUntil = p.SetupFeeWaivedUntil,
                SetupFeeWaivedNow = p.IsSetupFeeWaivedOn(DateTime.UtcNow),   // 683 (A02-07): the one rule, not a second copy in the view
                CheckoutPaused = p.IsActive && PlanPricesBehind(p).Count > 0,   // 683 (A02-05)
                ContactsLimit = FormatFeatureLimit(features.FirstOrDefault(f =>
                    f.BillingRuleId == p.Id &&
                    string.Equals(f.FeatureCode, PackageFeatureCodes.Contacts, StringComparison.OrdinalIgnoreCase)), p.MaxClients),
                DomainsLimit = FormatFeatureLimit(features.FirstOrDefault(f =>
                    f.BillingRuleId == p.Id &&
                    string.Equals(f.FeatureCode, PackageFeatureCodes.MultiDomainSupport, StringComparison.OrdinalIgnoreCase))),
                DefaultWebsiteTemplateName = p.DefaultWebsiteTemplateId.HasValue &&
                    templates.TryGetValue(p.DefaultWebsiteTemplateId.Value, out var templateName)
                        ? templateName
                        : "Global default",
                IsActive = p.IsActive,
                IsTrialPackage = p.IsTrialPackage
            })
            .ToList();

        return View(model);
    }

    public async Task<IActionResult> Create() =>
        View(await BuildPackageModelAsync(new BillingRule()));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(PackageEditViewModel model)
    {
        AddTrialFieldErrors(model);
        if (!ModelState.IsValid)
        {
            await EnsureFeatureRowsAsync(model);
            await LoadWebsiteTemplatesAsync();
            return View(model);
        }

        // PackageName is a natural key: the entitlement seeder (every startup, both apps), the
        // legacy package-number mapping and the QA seeder all resolve packages BY NAME. A second
        // "IPro Gold" would make agents resolve to whichever row MySQL returns first -- wrong
        // features, wrong price, wrong PayPal plan. The UX_BillingRules_PackageName unique index is
        // the backstop; this check gives the admin a message instead of an exception page.
        var newName = model.PackageName?.Trim() ?? string.Empty;
        if (await _uow.BillingRules.CountAsync(r => r.PackageName == newName) > 0)
        {
            ModelState.AddModelError(nameof(model.PackageName),
                $"A package named '{newName}' already exists. Package names must be unique -- billing and " +
                "entitlements resolve packages by name.");
            await EnsureFeatureRowsAsync(model);
            await LoadWebsiteTemplatesAsync();
            return View(model);
        }

        var rule = new BillingRule();
        ApplyRuleFields(rule, model);
        rule.CreatedAt = DateTime.UtcNow;

        await _uow.BillingRules.AddAsync(rule);
        await _uow.SaveChangesAsync();
        await SaveFeatureRowsAsync(rule.Id, model.Features);
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "PackageCreate", $"Package '{rule.PackageName}' created (monthly ${rule.MonthlyPrice}, annual ${rule.AnnualPrice}, setup ${rule.SetupFee}{DescribeWaiver(rule)})");

        TempData["Success"] = "Package created.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(int id)
    {
        var rule = await _uow.BillingRules.GetByIdAsync(id);
        if (rule == null) return NotFound();
        ViewBag.FixedPackageName = ShippedName(rule.PackageName);   // 683 (A02-08): the page says the name stays
        return View(await BuildPackageModelAsync(rule));
    }

    // 683 (audit 2026-11-26, A02-16): the Edit form's two hidden fields that say what the plan id boxes showed when the
    // page was opened.
    public const string ShownMonthlyPlanIdField = "ShownPayPalMonthlyPlanId";
    public const string ShownAnnualPlanIdField = "ShownPayPalAnnualPlanId";

    // Null when the request carries no such field (a form from before this change).
    private string? ShownOnForm(string field) =>
        Request.HasFormContentType && Request.Form.TryGetValue(field, out var shown) ? shown.ToString() : null;

    private static bool SamePlanId(string? one, string? other) =>
        string.Equals((one ?? string.Empty).Trim(), (other ?? string.Empty).Trim(), StringComparison.Ordinal);

    // 683 (audit 2026-11-26, A02-16): the plan id and its recorded price to save for one period.
    // - The box still holds what the page showed (nobody typed in it): the database's id and price stay, whatever
    //   Create / Replace PayPal Plans wrote since the page was opened.
    // - Anything else was typed by hand: it is saved without the spaces around it, and unless it is the id already
    //   stored, the recorded price goes (it described the plan that was replaced).
    // shownOnForm is null when the form did not say what it showed; the posted id is then compared with the stored one.
    public static (string PlanId, decimal? PlanPrice) PlanIdToSave(string? stored, decimal? storedPrice, string? posted, string? shownOnForm)
    {
        if (shownOnForm != null && SamePlanId(posted, shownOnForm)) return (stored ?? string.Empty, storedPrice);
        var typed = (posted ?? string.Empty).Trim();
        return (typed, SamePlanId(typed, stored) ? storedPrice : null);
    }

    // 683 (audit 2026-11-26, A02-08): the shipped name this package goes by, or null for a package the owner
    // made himself. Capitals are not looked at, as the database does not look at them when the start-up step
    // searches for a package by name.
    private static string? ShippedName(string? storedName) =>
        IPRO.DataAccess.PackageEntitlementSeeder.ShippedPackageNames
            .FirstOrDefault(name => string.Equals(name, (storedName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(PackageEditViewModel model)
    {
        AddTrialFieldErrors(model);
        if (!ModelState.IsValid)
        {
            await EnsureFeatureRowsAsync(model);
            await LoadWebsiteTemplatesAsync();
            return View(model);
        }

        var rule = await _uow.BillingRules.GetByIdAsync(model.Id);
        if (rule == null) return NotFound();

        // Same natural-key guard as Create: renaming onto another package's name collides too.
        var renamedTo = model.PackageName?.Trim() ?? string.Empty;

        // 683 (audit 2026-11-26, A02-08): the four packages iPro ships are found by their exact names at every
        // start of either app. Renaming one here made the next start create it again: a second, active package
        // at the default prices with no PayPal plan, on the pricing and registration pages, ending in a failed
        // checkout; and the tier order and upgrade rules lost the renamed one. The owner's decision of
        // 2026-12-01: those four names are fixed. Every other field of the package is saved as before, and a
        // package the owner made himself is renamed as before.
        // 683 (A02-08, review of batch 12): the name posted may be the one the row HAS (so a row stored with other
        // capitals, "iPro Silver", can still have its price or description saved; the first version refused every
        // save of such a row until the name was retyped) or the shipped spelling (so it can be put right). Anything
        // else is a rename and is refused.
        var storedName = (rule.PackageName ?? string.Empty).Trim();
        var shippedName = ShippedName(storedName);
        if (shippedName != null
            && !string.Equals(renamedTo, storedName, StringComparison.Ordinal)
            && !string.Equals(renamedTo, shippedName, StringComparison.Ordinal))
        {
            var whatToDo = string.Equals(storedName, shippedName, StringComparison.Ordinal)
                ? $"Put the name back to {shippedName} and save"
                : $"Leave the name as it is ({storedName}), or put it right as {shippedName}, and save";
            ModelState.AddModelError(nameof(model.PackageName),
                $"The name \"{shippedName}\" cannot be changed. It is one of the four packages iPro comes with, and billing, " +
                "upgrades and the check made at every start find it by that name: under another name " +
                $"it would be created again as a second package. {whatToDo}; " +
                "the description, prices, limits and features can all be changed.");
            ViewBag.FixedPackageName = shippedName;
            await EnsureFeatureRowsAsync(model);
            await LoadWebsiteTemplatesAsync();
            return View(model);
        }

        if (await _uow.BillingRules.CountAsync(r => r.PackageName == renamedTo && r.Id != model.Id) > 0)
        {
            ModelState.AddModelError(nameof(model.PackageName),
                $"Another package is already named '{renamedTo}'. Package names must be unique -- billing and " +
                "entitlements resolve packages by name.");
            await EnsureFeatureRowsAsync(model);
            await LoadWebsiteTemplatesAsync();
            return View(model);
        }

        // 683 (audit 2026-11-26, A02-16): the two PayPal plan ids were written back from the form on every save, with
        // the price recorded for the plan left as it was. A page opened before Create / Replace PayPal Plans (or Back
        // after it) put the old, switched-off plan ids back and checkout failed at PayPal; and an id pasted by hand kept
        // the old plan's recorded price, so the price check passed for a plan that may charge something else.
        // PlanIdToSave: a box left as the page showed it changes nothing; an id typed by hand is saved and its recorded
        // price is cleared (the page then says the plan's price is not known).
        var storedMonthlyPlanId = rule.PayPalMonthlyPlanId;
        var storedAnnualPlanId = rule.PayPalAnnualPlanId;
        ApplyRuleFields(rule, model);
        (rule.PayPalMonthlyPlanId, rule.PayPalMonthlyPlanPrice) = PlanIdToSave(
            storedMonthlyPlanId, rule.PayPalMonthlyPlanPrice, model.PayPalMonthlyPlanId, ShownOnForm(ShownMonthlyPlanIdField));
        (rule.PayPalAnnualPlanId, rule.PayPalAnnualPlanPrice) = PlanIdToSave(
            storedAnnualPlanId, rule.PayPalAnnualPlanPrice, model.PayPalAnnualPlanId, ShownOnForm(ShownAnnualPlanIdField));
        var planIdsTyped = new List<string>();
        if (!SamePlanId(storedMonthlyPlanId, rule.PayPalMonthlyPlanId)) planIdsTyped.Add("monthly");
        if (!SamePlanId(storedAnnualPlanId, rule.PayPalAnnualPlanId)) planIdsTyped.Add("annual");
        var planIdNote = planIdsTyped.Count == 0 ? string.Empty : $", PayPal {string.Join(" and ", planIdsTyped)} plan id typed by hand";
        _uow.BillingRules.Update(rule);
        await _uow.SaveChangesAsync();
        await SaveFeatureRowsAsync(rule.Id, model.Features);
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "PackageEdit", $"Package '{rule.PackageName}' pricing/features updated (monthly ${rule.MonthlyPrice}, annual ${rule.AnnualPrice}, setup ${rule.SetupFee}{DescribeWaiver(rule)}{planIdNote})");
        if (planIdsTyped.Count > 0)
        {
            TempData["Warning"] = $"The PayPal {string.Join(" and ", planIdsTyped)} plan id was typed by hand, so iPro no longer knows what that plan charges. " +
                                  "Check its price at PayPal, or press Create / Replace PayPal Plans on the package's page to make plans at the package's prices.";
        }

        // 683 (audit 2026-11-26, A02-05): a price that no longer matches its PayPal plan PAUSES checkout on the
        // package (PayPalBillingService refuses rather than charge one figure and invoice another), and this
        // action answered "Package updated." and went back to the list. The warning showed only when the Edit
        // page was opened again, so new sales stopped without a word for as long as the plans were forgotten.
        var behind = PlanPricesBehind(rule);
        if (behind.Count > 0)
        {
            TempData["Error"] = $"Saved, but CHECKOUT ON {rule.PackageName} IS PAUSED: its {string.Join(" and ", behind)} price no longer " +
                                "matches its PayPal plan, and nobody can subscribe to it until the plans are replaced. " +
                                "Press Create / Replace PayPal Plans on this page.";
            return RedirectToAction(nameof(Edit), new { id = rule.Id });
        }

        TempData["Success"] = "Package updated.";
        return RedirectToAction(nameof(Index));
    }

    // The periods whose price is no longer the one the package's PayPal plan was made with. Checkout is
    // refused for such a period (PayPalBillingService.HasDivergentPlanPrice); a plan with no recorded price
    // is from before prices were recorded, and is not counted.
    public static List<string> PlanPricesBehind(BillingRule rule)
    {
        var behind = new List<string>();
        if (rule.PayPalMonthlyPlanPrice.HasValue && rule.PayPalMonthlyPlanPrice.Value != rule.MonthlyPrice) behind.Add("monthly");
        if (rule.AnnualPrice > 0 && rule.PayPalAnnualPlanPrice.HasValue && rule.PayPalAnnualPlanPrice.Value != rule.AnnualPrice) behind.Add("annual");
        return behind;
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(int id)
    {
        var rule = await _uow.BillingRules.GetByIdAsync(id);
        if (rule == null) return NotFound();
        rule.IsActive = !rule.IsActive;
        _uow.BillingRules.Update(rule);
        await _uow.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "PackageToggle", $"Package '{rule.PackageName}' {(rule.IsActive ? "activated" : "deactivated")}");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SyncPayPalPlans(int id)
    {
        var result = await _billing.SyncPayPalPlansAsync(id);
        if (result.Success)
        {
            await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "PackageSyncPayPalPlans", $"Synced PayPal plans for package id {id}: Monthly {FormatPlanStatus(result.MonthlyPlanId)}, Annual {FormatPlanStatus(result.AnnualPlanId)}");
        }
        TempData[result.Success ? "Success" : "Error"] = result.Success
            ? $"{result.Message} Monthly: {FormatPlanStatus(result.MonthlyPlanId)} Annual: {FormatPlanStatus(result.AnnualPlanId)}"
            : result.Message;

        return RedirectToAction(nameof(Edit), new { id });
    }

    private async Task<PackageEditViewModel> BuildPackageModelAsync(BillingRule rule)
    {
        await LoadWebsiteTemplatesAsync();

        var features = rule.Id == 0
            ? await BuildDefaultFeatureRowsAsync()
            : await BuildExistingFeatureRowsAsync(rule.Id);

        return new PackageEditViewModel
        {
            Id = rule.Id,
            PackageName = rule.PackageName,
            Description = rule.Description,
            MonthlyPrice = rule.MonthlyPrice,
            SetupFee = rule.SetupFee,
            SetupFeeWaived = rule.SetupFeeWaived,
            SetupFeeWaivedUntil = rule.SetupFeeWaivedUntil?.Date,
            QuarterlyPrice = rule.QuarterlyPrice == 0 ? null : rule.QuarterlyPrice,
            AnnualPrice = rule.AnnualPrice == 0 ? null : rule.AnnualPrice,
            PayPalMonthlyPlanId = rule.PayPalMonthlyPlanId,
            PayPalAnnualPlanId = rule.PayPalAnnualPlanId,
            PayPalMonthlyPlanPrice = rule.PayPalMonthlyPlanPrice,
            PayPalAnnualPlanPrice = rule.PayPalAnnualPlanPrice,
            MaxClients = rule.MaxClients,
            MaxNewsletters = rule.MaxNewsletters == 0 ? null : rule.MaxNewsletters,
            DefaultWebsiteTemplateId = rule.DefaultWebsiteTemplateId,
            IsActive = rule.IsActive,
            IsTrialPackage = rule.IsTrialPackage,
            TrialDurationDays = rule.TrialDurationDays,
            TrialReminderDayOffsets = rule.TrialReminderDayOffsets,
            Features = features
        };
    }

    private async Task EnsureFeatureRowsAsync(PackageEditViewModel model)
    {
        if (model.Features.Count > 0) return;

        model.Features = model.Id == 0
            ? await BuildDefaultFeatureRowsAsync()
            : await BuildExistingFeatureRowsAsync(model.Id);
    }

    private async Task<List<PackageFeatureEditViewModel>> BuildExistingFeatureRowsAsync(int billingRuleId)
    {
        var existing = (await _uow.PackageFeatures.FindAsync(f => f.BillingRuleId == billingRuleId)).ToList();
        var catalog = await BuildDefaultFeatureRowsAsync();
        var existingByCode = existing.ToDictionary(f => f.FeatureCode, StringComparer.OrdinalIgnoreCase);

        foreach (var catalogFeature in catalog)
        {
            if (existingByCode.ContainsKey(catalogFeature.FeatureCode)) continue;

            existing.Add(new PackageFeature
            {
                BillingRuleId = billingRuleId,
                FeatureCode = catalogFeature.FeatureCode,
                FeatureName = catalogFeature.FeatureName,
                SortOrder = catalogFeature.SortOrder,
                IsIncluded = false
            });
        }

        return existing
            .OrderBy(f => f.SortOrder)
            .ThenBy(f => f.FeatureName)
            .Select(ToFeatureModel)
            .ToList();
    }

    private async Task<List<PackageFeatureEditViewModel>> BuildDefaultFeatureRowsAsync()
    {
        var allFeatures = (await _uow.PackageFeatures.GetAllAsync()).ToList();

        return allFeatures
            .GroupBy(f => f.FeatureCode)
            .Select(g =>
            {
                var feature = g.OrderBy(f => f.SortOrder).First();
                return new PackageFeatureEditViewModel
                {
                    FeatureCode = feature.FeatureCode,
                    FeatureName = feature.FeatureName,
                    SortOrder = feature.SortOrder,
                    IsIncluded = false
                };
            })
            .OrderBy(f => f.SortOrder)
            .ThenBy(f => f.FeatureName)
            .ToList();
    }

    private async Task SaveFeatureRowsAsync(int billingRuleId, IEnumerable<PackageFeatureEditViewModel> featureModels)
    {
        var existing = (await _uow.PackageFeatures.FindAsync(f => f.BillingRuleId == billingRuleId))
            .ToDictionary(f => f.FeatureCode, StringComparer.OrdinalIgnoreCase);

        foreach (var featureModel in featureModels)
        {
            if (string.IsNullOrWhiteSpace(featureModel.FeatureCode)) continue;

            if (!existing.TryGetValue(featureModel.FeatureCode, out var feature))
            {
                feature = new PackageFeature
                {
                    BillingRuleId = billingRuleId,
                    FeatureCode = featureModel.FeatureCode,
                    CreatedAt = DateTime.UtcNow
                };
                await _uow.PackageFeatures.AddAsync(feature);
            }

            feature.FeatureName = featureModel.FeatureName;
            feature.IsIncluded = featureModel.IsIncluded;
            feature.LimitValue = featureModel.LimitValue;
            feature.LimitLabel = featureModel.LimitLabel ?? string.Empty;
            feature.SortOrder = featureModel.SortOrder;
        }

        await _uow.SaveChangesAsync();
    }

    private static PackageFeatureEditViewModel ToFeatureModel(PackageFeature feature) => new()
    {
        Id = feature.Id,
        FeatureCode = feature.FeatureCode,
        FeatureName = feature.FeatureName,
        IsIncluded = feature.IsIncluded,
        LimitValue = feature.LimitValue,
        LimitLabel = feature.LimitLabel,
        SortOrder = feature.SortOrder
    };

    // Waiving a setup fee changes what customers are charged, so it belongs in the audit trail
    // alongside the price itself, not just in the row.
    private static string DescribeWaiver(BillingRule rule) => rule.SetupFeeWaived
        ? rule.SetupFeeWaivedUntil.HasValue
            ? $", setup fee WAIVED until {rule.SetupFeeWaivedUntil.Value:yyyy-MM-dd}"
            : ", setup fee WAIVED (no end date)"
        : string.Empty;

    private void AddTrialFieldErrors(PackageEditViewModel model)
    {
        foreach (var (field, message) in TrialFieldProblems(model))
        {
            ModelState.AddModelError(field, message);
        }
    }

    // 683 (audit 2026-11-26, A02-17): what the range on the form model cannot say for a trial package. A trial of
    // 0 days ended every new trial at sign-up (AccountController adds the days to the sign-up time; blank still means
    // 14). Reminder days are whole numbers from 1 to 365 separated by commas: anything else was saved and then
    // skipped without a word by the reminder job, and more than 120 characters did not fit the column.
    public static List<(string Field, string Message)> TrialFieldProblems(PackageEditViewModel model)
    {
        var problems = new List<(string Field, string Message)>();
        if (!model.IsTrialPackage) return problems;   // both fields are cleared on save for any other package
        if (model.TrialDurationDays is < 1)
            problems.Add((nameof(model.TrialDurationDays), "Enter a trial length of 1 day or more, or leave it blank for 14 days."));
        var offsets = model.TrialReminderDayOffsets;
        if (!string.IsNullOrWhiteSpace(offsets))
        {
            var parts = offsets.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (offsets.Length > 120 || parts.Any(p => !int.TryParse(p, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var day) || day < 1 || day > 3650))
                problems.Add((nameof(model.TrialReminderDayOffsets), "Enter the reminder days as whole numbers from 1 to 3650, separated by commas (for example 7,3,1)."));
        }
        return problems;
    }

    private static void ApplyRuleFields(BillingRule rule, PackageEditViewModel model)
    {
        // 683 (audit 2026-11-26, A02-08): saved without the spaces typed around it. The duplicate checks above
        // compare the trimmed name, and a name stored with a space would not be the name anything looks up.
        rule.PackageName = (model.PackageName ?? string.Empty).Trim();
        rule.Description = model.Description ?? string.Empty;
        rule.MonthlyPrice = model.MonthlyPrice;
        rule.SetupFee = model.SetupFee;
        rule.SetupFeeWaived = model.SetupFeeWaived;
        // The admin picks a date; store the last instant of it so "waived until Sept 30" includes
        // the 30th. Clearing the checkbox also clears the date, so an old date can't linger and
        // silently re-arm the waiver if someone ticks the box again later.
        rule.SetupFeeWaivedUntil = model.SetupFeeWaived && model.SetupFeeWaivedUntil.HasValue
            ? model.SetupFeeWaivedUntil.Value.Date.AddDays(1).AddTicks(-1)
            : null;
        rule.QuarterlyPrice = model.QuarterlyPrice ?? 0;
        rule.AnnualPrice = model.AnnualPrice ?? 0;
        rule.PayPalMonthlyPlanId = model.PayPalMonthlyPlanId ?? string.Empty;
        rule.PayPalAnnualPlanId = model.PayPalAnnualPlanId ?? string.Empty;
        rule.MaxClients = ResolveMaxClients(model);
        rule.MaxNewsletters = model.MaxNewsletters ?? 0;
        rule.DefaultWebsiteTemplateId = model.DefaultWebsiteTemplateId > 0 ? model.DefaultWebsiteTemplateId : null;
        rule.IsActive = model.IsActive;
        rule.IsTrialPackage = model.IsTrialPackage;
        rule.TrialDurationDays = model.IsTrialPackage ? model.TrialDurationDays : null;
        rule.TrialReminderDayOffsets = model.IsTrialPackage ? model.TrialReminderDayOffsets : null;
    }

    private async Task LoadWebsiteTemplatesAsync()
    {
        ViewBag.WebsiteTemplates = (await _uow.WebsiteTemplates.FindAsync(t => t.IsActive))
            .OrderByDescending(t => t.IsDefault)
            .ThenBy(t => t.Name)
            .ToList();
    }

    private static int ResolveMaxClients(PackageEditViewModel model)
    {
        var contacts = model.Features.FirstOrDefault(f =>
            string.Equals(f.FeatureCode, PackageFeatureCodes.Contacts, StringComparison.OrdinalIgnoreCase));

        if (contacts == null)
        {
            return model.MaxClients;
        }

        if (!contacts.IsIncluded)
        {
            return 0;
        }

        if (contacts.LimitValue.HasValue)
        {
            return contacts.LimitValue.Value;
        }

        if ((contacts.LimitLabel ?? string.Empty).Contains("unlimited", StringComparison.OrdinalIgnoreCase))
        {
            return Unlimited;
        }

        return model.MaxClients > 0 ? model.MaxClients : Unlimited;
    }

    private static string FormatFeatureLimit(PackageFeature? feature, int? fallbackValue = null)
    {
        if (feature?.IsIncluded != true)
        {
            return fallbackValue.HasValue ? FormatLimitNumber(fallbackValue.Value) : "-";
        }

        if (!string.IsNullOrWhiteSpace(feature.LimitLabel))
        {
            return feature.LimitLabel;
        }

        return feature.LimitValue.HasValue ? FormatLimitNumber(feature.LimitValue.Value) : "Included";
    }

    private static string FormatLimitNumber(int value) => value == Unlimited ? "Unlimited" : value.ToString("N0");

    private static string FormatPlanStatus(string planId) => string.IsNullOrWhiteSpace(planId) ? "not created." : planId;
}
