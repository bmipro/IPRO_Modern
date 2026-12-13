namespace IPRO.Entities;

// TODO 748 (X05-06): an event iPro still owes Google a delete for. When an adviser deletes a follow-up that was
// copied to their Google Calendar, the event is deleted at Google in the same request. When Google did not answer,
// or refused, the failure was only logged: nothing tried again, so the event stayed in the adviser's Google
// Calendar for good (and came back onto the iPro Calendar as one of their own Google events). Now the event is
// written here and GoogleCalendarSyncJob tries it again on its next runs, then removes the row.
//
// Its own table, with the adviser's id and nothing about the follow-up or the client: the follow-up is already
// gone when the row is written. AccountHash is GoogleCalendarAccountMemory.Hash of the account the event was
// written to, so a row is never tried against another Google account the adviser connected afterwards.
// LastError is a short reason made by iPro (GoogleCalendarSyncJob.ShortError), never Google's own text.
public class GoogleCalendarPendingDelete
{
    public const int GoogleCalendarIdLength = 255;
    public const int GoogleEventIdLength = 255;
    public const int AccountHashLength = 64;
    public const int LastErrorLength = 200;

    public int Id { get; set; }
    public int AgentUserId { get; set; }
    public string GoogleCalendarId { get; set; } = "primary";
    public string GoogleEventId { get; set; } = string.Empty;
    public string AccountHash { get; set; } = string.Empty;
    public int Attempts { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastAttemptAt { get; set; }
    public string? LastError { get; set; }
}
