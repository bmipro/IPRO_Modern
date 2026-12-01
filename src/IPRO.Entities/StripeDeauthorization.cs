namespace IPRO.Entities;

// 683 (audit 2026-11-26, D01-02; the owner's decision of 2026-12-01): iPro's access to a Stripe account, owed a
// disconnect after its adviser was deleted. Deleting an adviser removed iPro's record of their Stripe connection and
// left iPro authorised on their Stripe account, with nothing left in iPro that knew the account's id. An account is
// deleted in SuperAdmin, whose app has no Stripe keys, so the eraser leaves the account's id here (an account id is
// not a secret) and the web app's StripeDeauthorizationJob asks Stripe until Stripe confirms, then deletes the row.
// Like GoogleRevocation it has no AgentUserId: it outlives the account it came from.
public class StripeDeauthorization
{
    public const int ExternalAccountIdLength = 100;

    public int Id { get; set; }
    public string ExternalAccountId { get; set; } = string.Empty;   // Stripe: acct_...
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public int Attempts { get; set; }
    public DateTime? LastAttemptAt { get; set; }
}
