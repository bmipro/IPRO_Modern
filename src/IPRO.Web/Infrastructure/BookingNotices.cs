using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;

namespace IPRO.Web.Infrastructure;

// 658: iPro's own email to the adviser about a meeting somebody booked, moved or cancelled.
public static class BookingNotices
{
    public enum News { Booked, Moved, Cancelled }

    // To the adviser, about what somebody else did. A failed email is logged: the meeting is on the calendar either way.
    public static async Task TellAdviserAsync(IPRODbContext db, IEmailService email, IConfiguration configuration, AgentUser adviser, Booking booking, News news, DateTime? from, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(adviser.Email)) return;
        if (!await AdviserSendAllowances.TryTakeHourlyAsync(db, adviser.Id, AdviserSendAllowances.BookingNotice, AdviserSendAllowances.BookingNoticesAnHour, DateTime.UtcNow))
        {
            // 779-05: said in the log. Dropped in silence, nobody could tell why an adviser heard nothing of a booking.
            logger.LogWarning("The booking notice ({News}) for booking {BookingId} was not sent to adviser {AgentId}: the hour's {Most} are used up", news, booking.Id, adviser.Id, AdviserSendAllowances.BookingNoticesAnHour);
            return;
        }
        var name = $"{booking.FirstName} {booking.LastName}".Trim();
        var what = news switch { News.Moved => "moved their meeting", News.Cancelled => "cancelled their meeting", _ => "booked a meeting" };
        var calendar = $"{PortalUrlHelper.GetAgentPortalBaseUrl(configuration)}/portal/Clients/Calendar?year={booking.StartsAt.Year}&month={booking.StartsAt.Month}";
        var lines = new[]
        {
            $"<strong>{BookingEmails.Encode(name)}</strong> {what}: {BookingEmails.Meeting(booking, adviser)}.",
            from is { } was ? $"It was {BookingEmails.Day(was)}." : "",
            $"Email: {BookingEmails.Encode(booking.Email)}" + (booking.Phone.Length > 0 ? $"<br>Phone: {BookingEmails.Encode(booking.Phone)}" : ""),
            booking.Note.Length > 0 ? $"Their note: {BookingEmails.Encode(booking.Note)}" : ""
        };
        var html = $"""
            <div style="font-family:Arial,sans-serif;max-width:640px;margin:auto;color:#17223a;line-height:1.5">
              {string.Join("\n  ", lines.Where(l => l.Length > 0).Select(l => $"<p>{l}</p>"))}
              <p><a href="{calendar}" style="display:inline-block;padding:11px 18px;background:#1457d9;color:white;text-decoration:none;border-radius:6px">Open my calendar</a></p>
            </div>
            """;
        try
        {
            var result = await email.SendDetailedAsync(adviser.Email, $"{adviser.FirstName} {adviser.LastName}".Trim(), $"{name} {what}: {BookingEmails.Short(booking)}", html);
            if (!result.Success) logger.LogWarning("The notice about booking {BookingId} to adviser {AgentId} was not sent: {Message}", booking.Id, adviser.Id, result.DetailOrMessage);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The notice about booking {BookingId} to adviser {AgentId} failed", booking.Id, adviser.Id);
        }
    }
}
