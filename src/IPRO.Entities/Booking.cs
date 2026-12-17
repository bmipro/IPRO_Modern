namespace IPRO.Entities;

// 658 (2026-12-17; the owner, decision 71: "Visitors and clients"): online self-booking. An adviser says when they take
// meetings and which kinds; a client or a website visitor picks a free time. Nothing here is a column on AgentUsers or
// ClientFollowUps, for AgentGoogleCalendarAccount's reason: a column the model expects and the table lacks fails sign-in.
public class BookingSettings
{
    public const int MaxDaysOff = 200;

    public int AgentUserId { get; set; }
    public bool IsOn { get; set; }
    public string PublicKey { get; set; } = string.Empty;     // in the booking page's address, so it names no account number
    public string WeeklyHours { get; set; } = DefaultHours;   // BookingHours.Parse
    public string DaysOff { get; set; } = string.Empty;       // yyyy-MM-dd, one a line
    public int NoticeHours { get; set; } = 24;
    public int DaysAhead { get; set; } = 60;
    public int GapMinutes { get; set; } = 15;
    public int? MaxPerDay { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public const string DefaultHours = "1=09:00-12:00,13:00-17:00;2=09:00-12:00,13:00-17:00;3=09:00-12:00,13:00-17:00;4=09:00-12:00,13:00-17:00;5=09:00-12:00,13:00-17:00";
}

// One kind of meeting, "30-minute phone call".
public class MeetingType
{
    public const int MaxPerAdviser = 5;
    public const int MaxName = 80;
    public const int MaxPlace = 200;
    public static readonly IReadOnlyList<int> Lengths = new[] { 15, 30, 45, 60, 90 };

    public int Id { get; set; }
    public int AgentUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Minutes { get; set; } = 30;
    public string Place { get; set; } = string.Empty;   // "By phone", an office address, a video link
    public int SortOrder { get; set; }
}

public enum BookingStatus
{
    Held = 0,        // a visitor's, until they press the button their email leads to; free again at HeldUntil
    Booked = 1,
    Cancelled = 2
}

// One meeting somebody picked. The calendar entry is its follow-up (ClientFollowUp), as for an appointment the adviser
// schedules, so the Calendar, Google and the client's portal show it. The meeting's name, length and place are copied:
// a kind of meeting edited or removed later changes nothing that is already booked.
public class Booking
{
    public const int MaxNote = 1000;
    public static readonly TimeSpan HeldFor = TimeSpan.FromMinutes(30);

    public int Id { get; set; }
    public string LinkKey { get; set; } = string.Empty;   // what the sealed link in the emails names; kept when a deleted client is put back
    public int AgentUserId { get; set; }
    public int? ClientId { get; set; }                  // null while a visitor's booking is only held
    public int? ClientFollowUpId { get; set; }
    public string MeetingName { get; set; } = string.Empty;
    public string Place { get; set; } = string.Empty;
    public DateTime StartsAt { get; set; }              // the adviser's wall clock, as ClientFollowUp.DueAt
    public int Minutes { get; set; }
    public BookingStatus Status { get; set; }
    public DateTime? HeldUntil { get; set; }            // UTC
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? BookedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public DateTime? ReminderSentAt { get; set; }

    public DateTime EndsAt => StartsAt.AddMinutes(Minutes);
}
