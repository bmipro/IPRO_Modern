using System.Net;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;

namespace IPRO.Web.Infrastructure;

// 658: the emails about a booked meeting. Those to the client or visitor are letters from the adviser (ClientLetter) and
// carry one link, to the page where the meeting can be confirmed, moved or cancelled (when the adviser cancelled it, to
// the page where another time is picked). Those pages ask for a press of a button: a mail scanner that opens links changes nothing.
public static class BookingEmails
{
    public static Task<EmailSendResult> ConfirmAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, AgentUser adviser, Booking booking, string link) =>
        SendAsync(db, email, configuration, adviser, booking, Manage(link), "Please confirm your meeting time", "Confirm my meeting",
            $"You picked {Meeting(booking, adviser)}.",
            "Press the button below to confirm it. The time is kept for you for 30 minutes.",
            "If you did not ask for this, you can ignore this email and nothing will be booked.");

    public static Task<EmailSendResult> BookedAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, AgentUser adviser, Booking booking, string link) =>
        SendAsync(db, email, configuration, adviser, booking, Manage(link), $"Your meeting is booked: {Short(booking)}", "See my meeting",
            $"Your meeting is booked: {Meeting(booking, adviser)}.", Where(booking),
            "The button below lets you add it to your calendar. You can also move or cancel it there until 24 hours before.");

    public static Task<EmailSendResult> ReminderAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, AgentUser adviser, Booking booking, string link) =>
        SendAsync(db, email, configuration, adviser, booking, Manage(link), $"Reminder: your meeting on {Short(booking)}", "See my meeting",
            $"A reminder of your meeting: {Meeting(booking, adviser)}.", Where(booking));

    public static Task<EmailSendResult> MovedAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, AgentUser adviser, Booking booking, DateTime from, string link) =>
        SendAsync(db, email, configuration, adviser, booking, Manage(link), $"Your meeting has moved: {Short(booking)}", "See my meeting",
            $"Your meeting has moved. It is now {Meeting(booking, adviser)}. It was {Day(from)}.", Where(booking));

    public static Task<EmailSendResult> CancelledAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, AgentUser adviser, Booking booking, bool byPerson, string? bookAgainKey = null) =>
        SendAsync(db, email, configuration, adviser, booking, bookAgainKey == null ? null : $"/PublicWebsite/Book/{bookAgainKey}",
            $"Your meeting was cancelled: {Short(booking)}", bookAgainKey == null ? null : "Pick another time",
            byPerson ? $"You cancelled your meeting: {Meeting(booking, adviser)}." : $"Your meeting was cancelled: {Meeting(booking, adviser)}.",
            byPerson ? "" : bookAgainKey == null ? "Please get in touch to find another time." : "You can pick another time with the button below, or get in touch.");

    private static string Manage(string link) => $"/PublicWebsite/Booking/{Uri.EscapeDataString(link)}";

    private static async Task<EmailSendResult> SendAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, AgentUser adviser, Booking booking,
        string? path, string subject, string? button, params string[] paragraphs)
    {
        // An address that bounced is not mailed again (683, W11-10).
        var client = booking.ClientId is { } id ? await db.Clients.FindAsync(id) : null;
        if (client != null && AppointmentMoveNotifier.AddressBounced(client)) return new EmailSendResult(false, "Email to this address has been returned.");
        var url = path == null ? null : (await ClientPortalUrls.GetBaseUrlAsync(db, adviser.Id, configuration)).TrimEnd('/') + path;
        var html = ClientLetter.Html(adviser, booking.FirstName, paragraphs, button, url, ClientLetter.QuestionsLine(adviser));
        return await email.SendDetailedAsync(booking.Email, $"{booking.FirstName} {booking.LastName}".Trim(), AdviserSender.Subject(adviser, subject), html,
            customArgs: AdviserSender.Tags(adviser, EmailStreams.Notify, booking.ClientId is { } clientId ? AdviserSender.ForClient(clientId) : null),
            replyToEmail: AdviserSender.ReplyToEmail(adviser), replyToName: AdviserSender.ReplyToName(adviser));
    }

    // "30-minute phone call on Wednesday, February 10, 2027 at 9:00 AM (Eastern Time)". The zone is named: the person may be in another.
    internal static string Meeting(Booking booking, AgentUser adviser) =>
        $"<strong>{Encode(booking.MeetingName)}</strong> on <strong>{AppointmentMoveNotifier.When(booking.StartsAt)}</strong>"
        + (booking.StartsAt.TimeOfDay == TimeSpan.Zero ? "" : $" ({ZoneName(adviser.TimeZone)}), {booking.Minutes} minutes");

    internal static string Short(Booking booking) => booking.StartsAt.ToString(booking.StartsAt.TimeOfDay == TimeSpan.Zero ? "MMMM d" : "MMMM d 'at' h:mm tt");
    internal static string Day(DateTime time) => time.ToString(time.TimeOfDay == TimeSpan.Zero ? "dddd, MMMM d" : "dddd, MMMM d 'at' h:mm tt");
    private static string Where(Booking booking) => booking.Place.Length == 0 ? "" : $"Where: {Encode(booking.Place)}";
    internal static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    // "(GMT-05:00) Eastern Time (US & Canada)" as a person says it.
    public static string ZoneName(string? timeZone)
    {
        var name = AgentLocalTime.Normalize(timeZone);
        var close = name.StartsWith('(') ? name.IndexOf(')') : -1;
        if (close >= 0) name = name[(close + 1)..].Trim();
        var open = name.IndexOf(" (", StringComparison.Ordinal);
        if (open > 0) name = name[..open];
        return name.EndsWith("Time", StringComparison.Ordinal) ? name : name + " time";
    }
}
