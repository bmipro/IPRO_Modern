using System.ComponentModel.DataAnnotations;

namespace IPRO.Web.Models;

public class AgentRegistrationViewModel
{
    // 683 (audit 2026-11-26, W01-16 and W10-17): each text field is limited to its column's size (IPRODbContext), so an
    // over-long value sent past the page's own limits is a message on the form, not a failed save.
    [Required, StringLength(80)]
    public string FirstName { get; set; } = string.Empty;

    [Required, StringLength(80)]
    public string LastName { get; set; } = string.Empty;

    [StringLength(80, ErrorMessage = "Designation can be at most 80 characters.")]
    public string? Designation { get; set; }

    [Required, EmailAddress, StringLength(200, ErrorMessage = "Email can be at most 200 characters.")]
    public string Email { get; set; } = string.Empty;

    [Required, StringLength(150, ErrorMessage = "Company name can be at most 150 characters.")]
    public string CompanyName { get; set; } = string.Empty;

    [StringLength(200, ErrorMessage = "Company address can be at most 200 characters.")]
    public string? CompanyAddress { get; set; }

    [Required, StringLength(80, ErrorMessage = "City can be at most 80 characters.")]
    public string City { get; set; } = string.Empty;

    [Required, StringLength(80, ErrorMessage = "Province/state can be at most 80 characters.")]
    // 683 (W01-04): empty until the person chooses; it was "Alberta", the lowest sales tax in the list.
    public string Province { get; set; } = string.Empty;

    [Required, StringLength(20, ErrorMessage = "Postal code can be at most 20 characters.")]
    public string PostalCode { get; set; } = string.Empty;

    [Required, StringLength(80, ErrorMessage = "Country can be at most 80 characters.")]
    public string Country { get; set; } = "Canada";

    [StringLength(120, ErrorMessage = "Time zone can be at most 120 characters.")]
    public string? TimeZone { get; set; } = "(GMT-05:00) Eastern Time (US & Canada)";

    [Required, StringLength(40, ErrorMessage = "Business phone can be at most 40 characters.")]
    public string Phone { get; set; } = string.Empty;

    [StringLength(40, ErrorMessage = "Fax can be at most 40 characters.")]
    public string? BusinessFax { get; set; }

    [StringLength(40, ErrorMessage = "Mobile can be at most 40 characters.")]
    public string? CellPhone { get; set; }

    [Required, StringLength(80, ErrorMessage = "Business type can be at most 80 characters.")]
    public string BusinessType { get; set; } = string.Empty;

    // 816: asked when "Another profession" is chosen, so the account starts with the starter website written for
    // that kind of business (StarterPacks). Optional: without it the general set is used, as before.
    [StringLength(80, ErrorMessage = "Your line of work can be at most 80 characters.")]
    public string? Profession { get; set; }

    [Range(1, int.MaxValue, ErrorMessage = "Package is required.")]
    public int PackageId { get; set; }

    // Self-signups choose their own password at registration (signup v2, 2026-08-13). This replaced
    // the temp-password ceremony: the account is created with this password, the welcome email
    // carries no credentials, and the agent goes straight from Register into PayPal checkout.
    [DataType(DataType.Password)]
    public string Password { get; set; } = string.Empty;

    [DataType(DataType.Password)]
    public string ConfirmPassword { get; set; } = string.Empty;

    // "Monthly" or "Annually" -- chosen alongside the plan so checkout can begin immediately after
    // registration instead of re-asking on the Billing page.
    public string BillingPeriodChoice { get; set; } = "Monthly";

    // True when the visitor arrived from a pricing card (?package=): the form shows a locked plan
    // summary instead of the dropdown, and keeps doing so across validation-failure re-renders.
    public bool PlanLocked { get; set; }

    [StringLength(80, ErrorMessage = "Promotion code can be at most 80 characters.")]
    public string? PromotionCode { get; set; }

    // Set only when arriving via an invitation link (?trialCode=...); claims a trial package.
    public string? TrialCode { get; set; }

    // 646: "I already have a website": iPro for everything else (AgentOwnWebsite), no setup fee. Preselected by
    // ?website=own, the home page's "Keep my website" link.
    public bool KeepOwnWebsite { get; set; }
    public string? OwnWebsiteUrl { get; set; }
}
