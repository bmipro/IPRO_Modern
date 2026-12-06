namespace IPRO.Entities;

public static class ECardStatuses
{
    // 683 (W05-09): stopped by the adviser before it went. Never picked up by a dispatch job (they take Scheduled
    // and Sending), and not a failure: nothing about it needs attention.
    public const string Cancelled = "Cancelled";
    public const string Draft = "Draft";
    public const string Scheduled = "Scheduled";
    public const string Sending = "Sending";
    public const string Sent = "Sent";
    public const string Failed = "Failed";
}

public class ECard
{
    public int Id { get; set; }
    public int AgentUserId { get; set; }
    // Holds a design's key (e.g. "halloween-3"; up to 80 characters, and the column holds 80 since 683). Column
    // kept as `Occasion` from the original schema; the design maps the key to its occasion.
    public string Occasion { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Status { get; set; } = ECardStatuses.Draft;
    public DateTime ScheduledAt { get; set; }
    public DateTime? SentAt { get; set; }
    public int TotalRecipients { get; set; }
    public int TotalSent { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // -- atomic claim (see IPRO.DataAccess.SendClaims) --
    //
    // Status alone cannot arbitrate a race between two dispatch runs: both can read Scheduled, both
    // write Sending, and both mail the entire list. ClaimedAt is stamped in the SAME conditional
    // UPDATE that flips the status, so the loser's UPDATE matches nothing. It is also the staleness
    // marker -- a claim older than SendClaims.ClaimTimeout means the process died mid-send and the
    // work may be picked up again.
    //
    // Cleared to NULL on every terminal path, so a finished row can never look like a live claim.
    // Kept separate from Status for the same reason DidYouKnowEmailQueueItem.ClaimedAtUtc is:
    // "who owns this right now" and "what happened to it" are different questions.
    public DateTime? ClaimedAt { get; set; }

    // Bounds retries (SendClaims explains). 683 (audit 2026-11-26, D01-19): this note used to say UseAffectedRows is
    // on, so a SET that changes nothing reports 0 rows; it is off: an UPDATE reports the rows its WHERE matched,
    // changed or not. So a claim must put the state it expects in its WHERE; the row count alone never tells two
    // racers apart.
    public int ClaimAttempts { get; set; }

    public AgentUser AgentUser { get; set; } = null!;
    public ICollection<ECardRecipient> Recipients { get; set; } = new List<ECardRecipient>();
}
