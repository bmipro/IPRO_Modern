using System.ComponentModel.DataAnnotations;

namespace IPRO.Admin.Models;

public class PackageEditViewModel
{
    public int Id { get; set; }

    [Required]
    public string PackageName { get; set; } = string.Empty;

    public string? Description { get; set; }

    // 683 (audit 2026-11-26, A01-28): no negative prices or limits. A setup fee of -50 was saved and priced into new
    // checkouts; -1 stays allowed for the two limits, where it means "not limited" (PackagesController.Unlimited).
    [Required]
    [Range(typeof(decimal), "0", "100000", ErrorMessage = "Enter a monthly price from 0 to 100,000.")]
    public decimal MonthlyPrice { get; set; }

    [Range(typeof(decimal), "0", "100000", ErrorMessage = "Enter a setup fee from 0 to 100,000.")]
    public decimal SetupFee { get; set; }
    public bool SetupFeeWaived { get; set; }
    // Date-only in the UI; the controller stores it as end-of-day so "until Sept 30" includes the 30th.
    [DataType(DataType.Date)]
    public DateTime? SetupFeeWaivedUntil { get; set; }
    [Range(typeof(decimal), "0", "100000", ErrorMessage = "Enter a quarterly price from 0 to 100,000.")]
    public decimal? QuarterlyPrice { get; set; }
    [Range(typeof(decimal), "0", "1000000", ErrorMessage = "Enter an annual price from 0 to 1,000,000.")]
    public decimal? AnnualPrice { get; set; }
    public string? PayPalMonthlyPlanId { get; set; }
    public string? PayPalAnnualPlanId { get; set; }
    // Read-only snapshots for the divergence warning (422b); not editable, set only by plan sync.
    public decimal? PayPalMonthlyPlanPrice { get; set; }
    public decimal? PayPalAnnualPlanPrice { get; set; }
    [Range(-1, int.MaxValue, ErrorMessage = "Max clients cannot be below -1 (-1 means not limited).")]
    public int MaxClients { get; set; } = 500;
    [Range(-1, int.MaxValue, ErrorMessage = "Max newsletters cannot be below -1 (-1 means not limited).")]
    public int? MaxNewsletters { get; set; } = 12;
    public int? DefaultWebsiteTemplateId { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsTrialPackage { get; set; }
    [Range(0, 3650, ErrorMessage = "Enter a trial length from 0 to 3650 days.")]
    public int? TrialDurationDays { get; set; }
    public string? TrialReminderDayOffsets { get; set; }
    public List<PackageFeatureEditViewModel> Features { get; set; } = new();
}

public class PackageFeatureEditViewModel : IValidatableObject
{
    public int Id { get; set; }
    public string FeatureCode { get; set; } = string.Empty;
    public string FeatureName { get; set; } = string.Empty;
    public bool IsIncluded { get; set; }
    public int? LimitValue { get; set; }
    public string? LimitLabel { get; set; }
    public int SortOrder { get; set; }

    // 683 (audit 2026-11-26, A01-28): the limits a person types are these, not the hidden MaxClients. -1 means
    // "not limited" (the seeded Unlimited rows); anything lower is a typing mistake. Storage has no "not limited":
    // a negative size refused every upload of the package's advisers.
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (LimitValue < -1)
            yield return new ValidationResult($"{FeatureName}: enter a limit of 0 or more, or -1 for no limit.", new[] { nameof(LimitValue) });
        else if (LimitValue < 0 && string.Equals(FeatureCode, IPRO.Entities.PackageFeatureCodes.FileUploadCapacity, StringComparison.OrdinalIgnoreCase))
            yield return new ValidationResult($"{FeatureName}: enter a size in MB (0 or more); leave it blank for the {IPRO.DataAccess.AgentStorage.DefaultLimitMb} MB default.", new[] { nameof(LimitValue) });
    }
}

public class PackageListViewModel
{
    public int Id { get; set; }
    public string PackageName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public decimal AnnualPrice { get; set; }
    public decimal SetupFee { get; set; }
    public bool SetupFeeWaived { get; set; }
    public DateTime? SetupFeeWaivedUntil { get; set; }
    public bool SetupFeeWaivedNow { get; set; }
    public bool CheckoutPaused { get; set; }
    public string ContactsLimit { get; set; } = string.Empty;
    public string DomainsLimit { get; set; } = string.Empty;
    public string DefaultWebsiteTemplateName { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public bool IsTrialPackage { get; set; }
}
