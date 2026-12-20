namespace IPRO.Entities;

public class AgentUser
{
    public int Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Designation { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string CompanyAddress { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string Province { get; set; } = string.Empty;
    public string PostalCode { get; set; } = string.Empty;
    public string Country { get; set; } = "Canada";
    // 570 (2026-10-12): the business's GST/HST registration number, as the business writes it
    // ("123456789 RT0001"). Printed on its invoices and estimates to clients; empty when it is not
    // registered, and then nothing is printed.
    public string TaxRegistrationNumber { get; set; } = string.Empty;
    public string TimeZone { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string BusinessFax { get; set; } = string.Empty;
    public string CellPhone { get; set; } = string.Empty;
    public string BusinessType { get; set; } = string.Empty;
    // 730: what the person calls their own work ("Plumber"); BusinessType stays the edition. See Professions.
    public string Profession { get; set; } = string.Empty;
    public string? DefaultPaymentLink { get; set; } = string.Empty;
    public string? PortalAccentColor { get; set; }
    public string? PhotoUrl { get; set; }
    public string DomainName { get; set; } = string.Empty;
    public int PackageId { get; set; }
    public string PromotionCode { get; set; } = string.Empty;
    public DateTime? TermsAcceptedAt { get; set; }
    public string RegistrationIpAddress { get; set; } = string.Empty;
    public bool MustChangePassword { get; set; }
    public DateTime? PasswordChangedAt { get; set; }
    // 683 (audit 2026-11-26, D03-04): the SHA-256 of the reset token (64 hex characters), never the token:
    // the token is only in the email (AccountLinkTokens). The name is kept; the column is the same one.
    public string? PasswordResetToken { get; set; }
    public DateTime? PasswordResetTokenExpiresAt { get; set; }
    // 583: wrong passwords in a row, the end of a sign-in lock, and when the lock email last went out.
    // SignInLockout's own statements write these; a save of this row never does (IPRODbContext).
    public int FailedSignInCount { get; set; }
    public DateTime? SignInLockedUntil { get; set; }
    public DateTime? SignInLockNoticeAt { get; set; }
    public bool IsActive { get; set; } = true;
    // 599 (2026-10-24): SuperAdmin's Deactivate is a suspension -- billing cancelled, site offline, sign-in
    // blocked, every row kept. A year on (DataReviewDueAt) the owner is emailed once to keep the data
    // another year or delete the account; Activate clears all three.
    public DateTime? SuspendedAt { get; set; }
    public DateTime? DataReviewDueAt { get; set; }
    public DateTime? DataReviewNoticeSentAt { get; set; }
    // 683 (audit 2026-11-26, L01-06; TODO 702 item 6): SuperAdmin's "AI off" switch for this account (the privacy
    // page's "ask us to disable them on your account"). When set, nothing of the account's is sent to the AI
    // service: no drafts (AiDraftAllowance.TryTakeAsync) and no nightly "why" sentence (AiDailyDigestJob).
    // Written only by SuperAdmin's own statement (AgentsController.SetAiOff); a save of this row never writes it.
    public bool AiDisabled { get; set; }
    // Decision 36 (2026-12-06, W01-09): when the account was first seen with more active team members than its package's
    // seats; 14 days on, only the oldest members up to the seats sign in (TeamSeats). Cleared when it is within them again.
    // Written only by TeamSeats' own statements; a save of this row never writes it (IPRODbContext).
    public DateTime? TeamOverLimitSince { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAt { get; set; }
    // Null = not on a trial. Set at registration when the picked package is a trial package.
    public DateTime? TrialEndsAt { get; set; }
    public int TrialRemindersSentCount { get; set; }
    public ICollection<AgentWebsite> Websites { get; set; } = new List<AgentWebsite>();
    public ICollection<Client> Clients { get; set; } = new List<Client>();
    public ICollection<Billing> Billings { get; set; } = new List<Billing>();
    public ICollection<NewsLetter> NewsLetters { get; set; } = new List<NewsLetter>();

    public List<string> GetFormattedAddressLines()
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(CompanyAddress)) lines.Add(CompanyAddress);
        var cityLine = string.Join(" ", new[] { City, Province, PostalCode }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (!string.IsNullOrWhiteSpace(cityLine)) lines.Add(cityLine);
        if (!string.IsNullOrWhiteSpace(Country)) lines.Add(Country);
        return lines;
    }

    public string GetSingleLineAddress() => string.Join(", ", GetFormattedAddressLines());
}
