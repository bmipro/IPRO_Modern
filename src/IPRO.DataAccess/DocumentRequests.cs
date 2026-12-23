using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

public enum DocumentReminder { Regular, BeforeDue }

// 660: when an open document request reminds the client. Days are the adviser's own. The first reminder is 3 days after
// the request, then one a week, four at most, and one more the day before the due date. Nothing catches up after a
// quiet spell: one email a day at most, whatever was missed.
public static class DocumentRequestSchedule
{
    public const int MaxReminders = 4;
    public const int FirstAfterDays = 3;
    public const int ThenEveryDays = 7;
    public const int FollowUpAfterDays = 3;   // after the last reminder, the adviser is asked to phone
    public const int AskedAgainEmailAfterMinutes = 15;   // 770: long enough to ask again for three items and send one email
    public const int AskedAgainEmailForHours = 24;       // after that the morning's run has had its turn

    // 770 (the owner, 2026-12-22): asked again, so one email goes by itself, a quarter of an hour after the last
    // "ask again". Null when none is owed, when reminders are paused, or when nothing waits any more.
    public static DateTime? AskedAgainEmailAt(ClientDocumentRequest request) =>
        request.Status == DocumentRequestStatus.Open && !request.RemindersPaused && request.EmailOwed
            && request.AskedAgainAt is { } asked
            ? asked.AddMinutes(AskedAgainEmailAfterMinutes)
            : null;

    public static DocumentReminder? Due(ClientDocumentRequest request, DateTime today, DateTime? lastEmailedDay)
    {
        if (request.Status != DocumentRequestStatus.Open || request.RemindersPaused) return null;
        if (lastEmailedDay == today.Date) return null;

        if (request.DueDate is { } due && request.DueReminderSentAt == null
            && (due.Date - today.Date).TotalDays is 0 or 1)
            return DocumentReminder.BeforeDue;

        if (request.RemindersSent >= MaxReminders) return null;
        if (request.EmailOwed || lastEmailedDay == null) return DocumentReminder.Regular;   // asked again, or the first email did not go
        var gap = request.RemindersSent == 0 ? FirstAfterDays : ThenEveryDays;
        return (today.Date - lastEmailedDay.Value.Date).TotalDays >= gap ? DocumentReminder.Regular : null;
    }
}

// What happens to a request's items, in one place for the adviser's screens and the client's.
public static class DocumentRequests
{
    // Open again when anything is waiting or unread; completed when every item is accepted or "I don't have this".
    public static void Settle(ClientDocumentRequest request, DateTime nowUtc)
    {
        if (request.Status == DocumentRequestStatus.Closed) return;
        var done = request.Items.Count > 0 && request.Items.All(i =>
            i.Status is DocumentRequestItemStatus.Accepted or DocumentRequestItemStatus.NotAvailable);
        if (done && request.Status != DocumentRequestStatus.Completed)
        {
            request.Status = DocumentRequestStatus.Completed;
            request.CompletedAt = nowUtc;
        }
        else if (!done)
        {
            request.Status = DocumentRequestStatus.Open;
            request.CompletedAt = null;
        }
    }

    // The adviser needs an item again: the client reads why, the reminders start over, and one email goes by itself
    // a quarter of an hour after the last "ask again" (770; DocumentRequestReminderJob.RunAskedAgainAsync).
    public static void AskAgain(ClientDocumentRequest request, ClientDocumentRequestItem item, string? reason, DateTime nowUtc)
    {
        var words = reason?.Trim() ?? string.Empty;
        item.Status = DocumentRequestItemStatus.Waiting;
        item.AskedAgainReason = words.Length <= ClientDocumentRequestItem.MaxReason ? words : words[..ClientDocumentRequestItem.MaxReason];
        item.ClientNote = string.Empty;
        request.RemindersSent = 0;
        request.EmailOwed = true;
        request.AskedAgainAt = nowUtc;
        request.FollowUpAdded = false;
        Settle(request, nowUtc);
    }

    // A file was deleted, by either side: an item it answered waits again when that was its only file and the adviser
    // had not accepted it.
    public static async Task FileRemovedAsync(IPRODbContext db, int? itemId, DateTime nowUtc)
    {
        if (itemId is not { } id) return;
        var item = await db.ClientDocumentRequestItems.Include(i => i.ClientDocumentRequest).ThenInclude(r => r.Items)
            .FirstOrDefaultAsync(i => i.Id == id);
        if (item == null || item.Status != DocumentRequestItemStatus.Received) return;
        if (await db.PortalDocuments.AsNoTracking().AnyAsync(d => d.DocumentRequestItemId == id)) return;
        item.Status = DocumentRequestItemStatus.Waiting;
        Settle(item.ClientDocumentRequest, nowUtc);
        await db.SaveChangesAsync();
    }

    public static Task<int> WaitingForClientAsync(IPRODbContext db, int clientId) =>
        db.ClientDocumentRequestItems.AsNoTracking().CountAsync(i =>
            i.Status == DocumentRequestItemStatus.Waiting
            && i.ClientDocumentRequest.Status == DocumentRequestStatus.Open
            && i.ClientDocumentRequest.ClientId == clientId);
}
