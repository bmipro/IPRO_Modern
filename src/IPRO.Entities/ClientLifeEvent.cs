namespace IPRO.Entities;

public enum ClientLifeEventType
{
    PolicyRenewal,
    Anniversary,
    Other
}

public class ClientLifeEvent
{
    // 683 (audit 2026-11-26, W02-02 and S01-01): the form's limits, kept by the server too. They were only the
    // browser's: a reminder of two billion days, or a label that made the follow-up's title too long for its column,
    // stopped the nightly reminder job for every adviser.
    public const int MaxLabelLength = 200;
    public const int MaxReminderDays = 90;
    public const int DefaultReminderDays = 7;

    public static int ReminderDays(int asked) => asked <= 0 ? DefaultReminderDays : Math.Min(asked, MaxReminderDays);

    public int Id { get; set; }
    public int ClientId { get; set; }
    public ClientLifeEventType EventType { get; set; }
    public string Label { get; set; } = string.Empty;
    public DateTime EventDate { get; set; }
    public int ReminderDaysBefore { get; set; } = 7;
    public bool IsActive { get; set; } = true;
    // 784: false for a date that comes once (a mortgage term that ends on EventDate); true, as every date was
    // before, for one that comes back each year on its month and day.
    // Stored as ComesOnce (false for every date made before 784, which a column added to a live table gives by
    // itself); RepeatsYearly is the same fact read the other way, for code that has the row in hand. A query
    // must read ComesOnce.
    public bool ComesOnce { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool RepeatsYearly { get => !ComesOnce; set => ComesOnce = !value; }

    // 784: the day this date next falls on, today included: this year's or next year's month and day for a date
    // that repeats (February 29 falls on February 28 in other years), the date itself for one that comes once,
    // and null for a once-only date that has passed.
    public DateTime? ComingOccurrence(DateTime today) => ComingOccurrence(EventDate, RepeatsYearly, today);

    public static DateTime? ComingOccurrence(DateTime eventDate, bool repeatsYearly, DateTime today)
    {
        today = today.Date;
        if (!repeatsYearly) return eventDate.Date >= today ? eventDate.Date : null;
        var occurrence = InYear(eventDate, today.Year);
        return occurrence >= today ? occurrence : InYear(eventDate, today.Year + 1);
    }

    private static DateTime InYear(DateTime date, int year) =>
        new(year, date.Month, Math.Min(date.Day, DateTime.DaysInMonth(year, date.Month)));
    public int? LastReminderYear { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // Fair-rotation marker, distinct from LastReminderYear (which tracks whether THIS year's
    // reminder was already sent). Updated every time the job evaluates this row, whether or not
    // a reminder was due, so an unbounded Take() ordered by this column can't permanently starve
    // rows past the cutoff once there are more active rows than the cap.
    public DateTime? LastCheckedAt { get; set; }
    public Client Client { get; set; } = null!;
}
