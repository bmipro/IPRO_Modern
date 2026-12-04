using System.ComponentModel.DataAnnotations;

namespace IPRO.Web.Models;

public class AgentProfileViewModel
{
    // 683 (audit 2026-11-26, W01-16 and W10-17): each text field the form saves is limited to its column's size
    // (IPRODbContext), so an over-long value sent past the page's own limits is a message on the form, not an error page.
    public int Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string DomainName { get; set; } = string.Empty;
    public string PackageName { get; set; } = string.Empty;

    [Required, StringLength(80, ErrorMessage = "First name can be at most 80 characters.")]
    public string FirstName { get; set; } = string.Empty;

    [Required, StringLength(80, ErrorMessage = "Last name can be at most 80 characters.")]
    public string LastName { get; set; } = string.Empty;

    [StringLength(80, ErrorMessage = "Designation can be at most 80 characters.")]
    public string? Designation { get; set; }

    [Required, EmailAddress, StringLength(200, ErrorMessage = "Email can be at most 200 characters.")]
    public string Email { get; set; } = string.Empty;

    [Required, StringLength(150, ErrorMessage = "Company name can be at most 150 characters.")]
    public string CompanyName { get; set; } = string.Empty;

    [StringLength(200, ErrorMessage = "Company address can be at most 200 characters.")]
    public string? CompanyAddress { get; set; }

    // 570: printed on the business's invoices and estimates. Free text: businesses write it in more
    // than one way, and some carry a second number (Quebec's QST) beside it.
    [StringLength(60)]
    public string? TaxRegistrationNumber { get; set; }

    [Required, StringLength(80, ErrorMessage = "City can be at most 80 characters.")]
    public string City { get; set; } = string.Empty;

    [Required, StringLength(80, ErrorMessage = "Province/state can be at most 80 characters.")]
    public string Province { get; set; } = string.Empty;

    [Required, StringLength(20, ErrorMessage = "Postal code can be at most 20 characters.")]
    public string PostalCode { get; set; } = string.Empty;

    [Required, StringLength(80, ErrorMessage = "Country can be at most 80 characters.")]
    public string Country { get; set; } = string.Empty;

    [StringLength(120, ErrorMessage = "Time zone can be at most 120 characters.")]
    public string? TimeZone { get; set; }

    // 498: "Email me my follow-ups each morning" (AgentFollowUpReminder; no row means on).
    public bool FollowUpReminderEmails { get; set; } = true;

    // 661: the Google review link and "Ask for a Google review" (AgentGoogleReviewSettings). A form that
    // does not carry them (an older page, a test) leaves the saved values alone: GoogleReviewPosted is the
    // hidden field that says the card was on the page.
    public string? GoogleReviewUrl { get; set; }
    public bool GoogleReviewAsk { get; set; }
    public bool GoogleReviewPosted { get; set; }

    [Required, StringLength(40, ErrorMessage = "Business phone can be at most 40 characters.")]
    public string Phone { get; set; } = string.Empty;

    [StringLength(40, ErrorMessage = "Fax can be at most 40 characters.")]
    public string? BusinessFax { get; set; }
    [StringLength(40, ErrorMessage = "Mobile can be at most 40 characters.")]
    public string? CellPhone { get; set; }

    [Required, StringLength(80, ErrorMessage = "Business type can be at most 80 characters.")]
    public string BusinessType { get; set; } = string.Empty;

    public string? PromotionCode { get; set; }
    public string? DefaultPaymentLink { get; set; }
    public string? PhotoUrl { get; set; }

    // 593: needed only to change the login email (the address password resets and emailed codes go to).
    public string? CurrentPassword { get; set; }
    public string? TwoStepCode { get; set; }
}
