namespace IPRO.Entities;

public enum DripCampaignEnrollmentStatus
{
    Active,
    Completed,
    Cancelled,
    Failed
}

public class DripCampaignEnrollment
{
    public int Id { get; set; }
    public int AgentUserId { get; set; }
    public int DripCampaignId { get; set; }
    public int ClientId { get; set; }
    public int? ClientCategoryId { get; set; }
    public DripCampaignEnrollmentStatus Status { get; set; } = DripCampaignEnrollmentStatus.Active;
    public int NextStepIndex { get; set; }
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime NextSendAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public DateTime? LastSentAt { get; set; }
    public string LastError { get; set; } = string.Empty;
    // JOBS-8: consecutive failed send attempts; reset on success, Failed at the cap.
    public int SendAttempts { get; set; }
    // TODO 448: the processing claim -- see DripEnrollmentClaims. ClaimedAt alone marks
    // ownership (no transient status, because every screen and sweep filters on Active).
    public DateTime? ClaimedAt { get; set; }
    public int ClaimAttempts { get; set; }
    public string UnsubscribeToken { get; set; } = string.Empty;
    // 784: set when the campaign started by itself from a client's date: which date, and the day it falls on
    // this time (the [Date] placeholder reads it, and the pair stops a second start for the same occurrence).
    public int? ClientLifeEventId { get; set; }
    public DateTime? EventDate { get; set; }
    // 797: the campaign's own document request for this enrolment: when it was settled, the request made (or the open
    // one that stood in its way), and why none went.
    public DateTime? DocumentRequestCheckedAt { get; set; }
    public int? DocumentRequestId { get; set; }
    public string DocumentRequestNote { get; set; } = string.Empty;

    public AgentUser AgentUser { get; set; } = null!;
    public DripCampaign DripCampaign { get; set; } = null!;
    public Client Client { get; set; } = null!;
    public ClientCategory? ClientCategory { get; set; }
}
