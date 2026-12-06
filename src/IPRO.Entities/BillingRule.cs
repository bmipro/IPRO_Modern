namespace IPRO.Entities;

public class BillingRule
{
    public int Id { get; set; }
    public string PackageName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public decimal QuarterlyPrice { get; set; }
    public decimal AnnualPrice { get; set; }
    public decimal SetupFee { get; set; }
    // Setup-fee waiver, controlled per package from Super Admin -> Packages -> Edit. Set on the
    // packages you want people to choose (e.g. waive on Gold and Platinum but not Silver, so the
    // saving is a reason to move up a tier). SetupFeeWaivedUntil is optional: null means the waiver
    // runs until it is switched off, otherwise it lapses on its own at that instant.
    public bool SetupFeeWaived { get; set; }
    public DateTime? SetupFeeWaivedUntil { get; set; }
    public string PayPalMonthlyPlanId { get; set; } = string.Empty;
    public string PayPalAnnualPlanId { get; set; } = string.Empty;
    // The recurring price each plan was CREATED at (audit item 422b). A PayPal plan's price is
    // frozen at creation: editing MonthlyPrice/AnnualPrice here changes what the site advertises
    // and what invoices record, but subscribers keep being charged the plan's frozen figure until
    // the plans are re-synced. These snapshots let the Packages screen warn when the two diverge.
    // Null = plan predates the snapshot (or no plan); set on every sync.
    public decimal? PayPalMonthlyPlanPrice { get; set; }
    public decimal? PayPalAnnualPlanPrice { get; set; }
    public int MaxClients { get; set; } = 500;
    public int MaxNewsletters { get; set; } = 12;
    public int? DefaultWebsiteTemplateId { get; set; }
    public bool IsActive { get; set; } = true;
    // Excluded from every agent-facing package list (public signup picker, upgrade/downgrade
    // picker) but still selectable by a direct billingRuleId POST -- used for QA-only sandbox
    // packages (e.g. daily-billing test plans) that a real visitor must never be able to browse to.
    public bool IsHiddenTestPackage { get; set; }
    public bool IsTrialPackage { get; set; }
    public int? TrialDurationDays { get; set; }
    // Comma-separated days-before-expiry to send a reminder, e.g. "7,3,1". Only meaningful when IsTrialPackage.
    public string? TrialReminderDayOffsets { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public ICollection<PackageFeature> Features { get; set; } = new List<PackageFeature>();

    // The ONE definition of whether the setup fee is currently waived. The public pricing page, the
    // registration screen and PayPalBillingService all call this -- deliberately, so the advertised
    // fee and the charged fee cannot drift apart. Never re-implement this test at a call site.
    //
    // 683 (audit 2026-11-26, A02-07): the date SuperAdmin picks is stored as the last instant of that day with
    // no zone of its own, and it was compared with the time in UTC: a waiver "until 30 September" lapsed at
    // 8 p.m. Eastern on the 30th, hours before the day the page and the pricing table promise had ended, and
    // someone signing up that evening paid a fee advertised as waived. It is compared with the PLATFORM's
    // wall clock now (Admin:TimeZone, Eastern when unset; both apps set WaiverZone at start-up), as promotion
    // and trial codes are since 518. Nothing stored changes, and the dates shown stay the dates picked.
    // Decision 45 (2026-12-06): the picked day now lasts until midnight in British Columbia (UntilDate), the one rule
    // for waivers, promotion codes and trial codes; Eastern midnight took the last three hours from a BC adviser.
    public bool IsSetupFeeWaivedOn(DateTime utcNow) =>
        SetupFeeWaived && !UntilDate.HasEnded(SetupFeeWaivedUntil, utcNow);

    // Decision 45 (2026-12-06): no longer decides the waiver (UntilDate does). Kept because both apps still set it at
    // start-up (Program.cs); nothing else reads it.
    public static TimeZoneInfo WaiverZone { get; set; } = EasternOrUtc();

    // The platform's wall clock at `utcNow`.
    public static DateTime PlatformNow(DateTime utcNow) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), WaiverZone);

    private static TimeZoneInfo EasternOrUtc()
    {
        foreach (var id in new[] { "America/Toronto", "Eastern Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.Utc;
    }

    // What the customer is actually charged up front, once the waiver is applied.
    public decimal EffectiveSetupFee(DateTime utcNow) =>
        IsSetupFeeWaivedOn(utcNow) ? 0m : SetupFee;
}
