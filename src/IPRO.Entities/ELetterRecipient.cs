namespace IPRO.Entities;

public static class ELetterRecipientStatuses
{
    // 683 (W05-09): stopped by the adviser before it went. Never picked up by a dispatch job (they take Scheduled
    // and Sending), and not a failure: nothing about it needs attention.
    public const string Cancelled = "Cancelled";
    public const string Queued = "Queued";
    public const string Sent = "Sent";
    public const string Failed = "Failed";
}

public class ELetterRecipient
{
    public int Id { get; set; }
    public int ELetterId { get; set; }
    public int ClientId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string RecipientName { get; set; } = string.Empty;
    public string Status { get; set; } = ELetterRecipientStatuses.Queued;
    public string SendGridMessageId { get; set; } = string.Empty;
    // 488: the platform's own open pixel and click redirect carry this token instead of the
    // provider's message id (which only exists after the send). Minted by the dispatcher just
    // before sending; empty on rows that pre-date 488 and on rows that were never sent.
    [System.ComponentModel.DataAnnotations.MaxLength(64)]
    public string TrackingToken { get; set; } = string.Empty;
    public string FailureReason { get; set; } = string.Empty;
    // Delivery tracking -- see the note on ECardRecipient. Same story: tagged at send, dropped at
    // the webhook.
    public string LastEvent { get; set; } = string.Empty;
    public DateTime? SentAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DateTime? OpenedAt { get; set; }
    public DateTime? ClickedAt { get; set; }
    public DateTime? BouncedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ELetter ELetter { get; set; } = null!;
    public Client Client { get; set; } = null!;
}
