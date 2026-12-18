namespace IPRO.Web.Models;

// 776: what a Book a Meeting block needs: where the button goes, and the kinds of meeting to name. The place of a
// meeting (an office address, a phone number) is left to the booking page itself.
public class BookingBlockData
{
    public string Address { get; set; } = string.Empty;
    public List<BookingBlockKind> Kinds { get; set; } = new();
}

public class BookingBlockKind
{
    public string Name { get; set; } = string.Empty;
    public int Minutes { get; set; }
}
