namespace IPRO.Entities;

public enum DocumentRequestStatus
{
    Open = 0,
    Completed = 1,   // every item accepted, or answered "I don't have this"
    Closed = 2       // the adviser closed it
}

public enum DocumentRequestItemStatus
{
    Waiting = 0,
    Received = 1,      // a file is in, the adviser has not looked yet
    Accepted = 2,
    NotAvailable = 3   // the client says they don't have it
}

// 660 (2026-12-15; the owner, decision 69: the client signs in to the portal to upload): what an adviser asks one
// client for, as a checklist. The client's files are ordinary portal documents (PortalDocument) that also name the item
// they answer. Reminders go until everything is in (DocumentRequestReminderJob, DocumentRequestSchedule).
public class ClientDocumentRequest
{
    public const int MaxTitle = 160;
    public const int MaxNote = 1000;
    public const int MaxItems = 30;

    public int Id { get; set; }
    public int ClientId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public DateTime? DueDate { get; set; }          // a date in the adviser's own day, no hour
    public DocumentRequestStatus Status { get; set; }
    public bool RemindersPaused { get; set; }
    public int RemindersSent { get; set; }          // the automatic ones; "ask again" starts them over
    public DateTime? DueReminderSentAt { get; set; }
    public DateTime? LastEmailedAt { get; set; }    // the last email that went; never cleared, the limits read it
    public bool EmailOwed { get; set; }             // asked again: an email is owed, whatever the gap
    public DateTime? AskedAgainAt { get; set; }     // 770: the last "ask again"; its own email goes a quarter of an hour later
    public string EmailError { get; set; } = string.Empty;
    public bool FollowUpAdded { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }

    public Client Client { get; set; } = null!;
    public ICollection<ClientDocumentRequestItem> Items { get; set; } = new List<ClientDocumentRequestItem>();
}

public class ClientDocumentRequestItem
{
    public const int MaxName = 200;
    public const int MaxReason = 500;

    public int Id { get; set; }
    public int ClientDocumentRequestId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public DocumentRequestItemStatus Status { get; set; }
    public string AskedAgainReason { get; set; } = string.Empty;   // the adviser's words, shown to the client
    public string ClientNote { get; set; } = string.Empty;         // the client's words with "I don't have this"

    public ClientDocumentRequest ClientDocumentRequest { get; set; } = null!;
}

// An adviser's own saved list.
public class DocumentRequestTemplate
{
    public const int MaxName = 120;
    public const int MaxPerAdviser = 50;

    public int Id { get; set; }
    public int AgentUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ItemsText { get; set; } = string.Empty;   // one item a line
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
