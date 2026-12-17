using IPRO.Entities;

namespace IPRO.Web.Models;

public sealed class BookingPickerModel
{
    public string BusinessName { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;        // of this page; the links add what is picked
    public IReadOnlyList<MeetingType> Kinds { get; set; } = Array.Empty<MeetingType>();
    public MeetingType? Kind { get; set; }
    public Booking? Moving { get; set; }
    public bool ForClient { get; set; }                        // signed in to the portal: nothing to type but a note
    public bool CannotCheck { get; set; }
    public List<(DateTime Day, IReadOnlyList<DateTime> Times)> Days { get; set; } = new();
    public DateTime? Earlier { get; set; }
    public DateTime? Later { get; set; }
    public DateTime? Picked { get; set; }
    public BookingPersonForm Person { get; set; } = new();
    public List<string> Problems { get; } = new();

    public string Link(DateTime? from = null, DateTime? at = null)
    {
        var parts = new List<string>();
        if (Moving == null && Kind != null) parts.Add($"kind={Kind.Id}");
        if (from is { } week) parts.Add($"from={week:yyyy-MM-dd}");
        if (at is { } time) parts.Add($"at={time:yyyy-MM-dd'T'HH:mm}");
        return Address + (parts.Count == 0 ? "" : "?" + string.Join("&", parts));
    }
}

public sealed class BookingPersonForm
{
    public int Kind { get; set; }
    public string? At { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Note { get; set; }
    public bool ConsentGiven { get; set; }
    public string? Website { get; set; }   // hidden; a person leaves it empty
}

public sealed record BookingManageModel(Booking Booking, string BusinessName, string? Phone, string? Email, string ZoneName, string Link, bool CanChange, bool CanMove, string? Problem, string? Done);
