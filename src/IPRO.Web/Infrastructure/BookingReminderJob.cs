using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 658: one reminder for each booked meeting, the day before it. Also clears the times visitors never confirmed. In the web
// app and not with the other jobs, because its email carries a link made here (BookingDesk.Link).
public class BookingReminderJob
{
    internal static readonly TimeSpan Before = TimeSpan.FromHours(24);
    internal static readonly TimeSpan NotAfter = TimeSpan.FromHours(2);        // too close to be of use
    internal static readonly TimeSpan JustBooked = TimeSpan.FromHours(12);     // the booking email is their reminder
    private static readonly TimeSpan KeepHeld = TimeSpan.FromDays(2);

    private readonly IPRODbContext _db;
    private readonly BookingDesk _desk;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<BookingReminderJob> _logger;

    public BookingReminderJob(IPRODbContext db, BookingDesk desk, IEmailService email, IConfiguration configuration, ILogger<BookingReminderJob> logger)
    {
        _db = db;
        _desk = desk;
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
    public Task RunAsync() => RunAsync(DateTime.UtcNow);

    internal async Task RunAsync(DateTime nowUtc)
    {
        // What a visitor typed is not kept when they never confirmed it.
        var forgotten = nowUtc - KeepHeld;
        await _db.Bookings.Where(b => b.Status == BookingStatus.Held && b.HeldUntil < forgotten).ExecuteDeleteAsync();
        // 779-07: and a time cancelled by its link before it was confirmed (no client yet). It turned Cancelled, so the
        // line above never saw it again and the visitor's name, address and note stayed.
        await _db.Bookings.Where(b => b.Status == BookingStatus.Cancelled && b.ClientId == null && b.CancelledAt < forgotten).ExecuteDeleteAsync();

        // StartsAt is each adviser's own clock: a wide look here, the exact instant below.
        var from = nowUtc.AddHours(-14);
        var to = nowUtc.AddHours(38);
        var ids = await _db.Bookings.AsNoTracking()
            .Where(b => b.Status == BookingStatus.Booked && b.ReminderSentAt == null && b.StartsAt > from && b.StartsAt < to)
            .OrderBy(b => b.StartsAt).Select(b => b.Id).ToListAsync();
        foreach (var id in ids)
        {
            _db.ChangeTracker.Clear();
            try
            {
                await RemindAsync(id, nowUtc);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The reminder for booking {BookingId} failed", id);
            }
        }
    }

    private async Task RemindAsync(int id, DateTime nowUtc)
    {
        var booking = await _db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id && b.Status == BookingStatus.Booked);
        if (booking == null) return;
        var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == booking.AgentUserId);
        if (adviser is not { IsActive: true }) return;
        var away = AgentLocalTime.ToUtc(booking.StartsAt, adviser.TimeZone) - nowUtc;
        if (away > Before || away < NotAfter) return;

        // Taken before the email goes: a second run at the same moment sends nothing, nor does one that read a time since moved.
        var startsAt = booking.StartsAt;
        var taken = await _db.Bookings.Where(b => b.Id == id && b.Status == BookingStatus.Booked && b.ReminderSentAt == null && b.StartsAt == startsAt)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.ReminderSentAt, (DateTime?)nowUtc));
        if (taken != 1 || (booking.BookedAt is { } bookedAt && nowUtc - bookedAt < JustBooked)) return;

        var result = await BookingEmails.ReminderAsync(_db, _email, _configuration, adviser, booking, _desk.Link(booking));
        if (result.Success) return;
        _logger.LogWarning("The reminder for booking {BookingId} was not sent: {Message}", id, result.DetailOrMessage);
        if (result.IsTransient)   // for the next run
            await _db.Bookings.Where(b => b.Id == id).ExecuteUpdateAsync(s => s.SetProperty(b => b.ReminderSentAt, (DateTime?)null));
    }
}
