using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W05-25): what the newsletter's Edit page says about its sending. The page read the
// newsletter's own Status, TotalSent, TotalRecipients and SentAt, which nothing writes any more (each send keeps
// its own numbers), so a newsletter mailed to 500 subscribers read "Draft, 0 of 0 recipients" and invited a second
// send. Now it is read from the newsletter's sends and their recipient rows: State is Sending or Scheduled while a
// send is waiting or running, else Sent once anyone was emailed, else Draft; Emailed counts the people emailed
// (the same test Preview uses), Sends the sends that were not cancelled.
public sealed record NewsletterSendSummary(string State, int Emailed, int Sends, DateTime? LastEmailedAtUtc)
{
    public static readonly NewsletterSendSummary Draft = new("Draft", 0, 0, null);

    public static async Task<NewsletterSendSummary> ForAsync(IPRODbContext db, int newsletterId, int agentId)
    {
        var states = await db.NewsLetterSends.AsNoTracking()
            .Where(s => s.NewsLetterId == newsletterId && s.AgentUserId == agentId)
            .Select(s => s.Status)
            .ToListAsync();
        if (states.Count == 0) return Draft;

        var sends = db.NewsLetterSends;
        var emailedRows = db.NewsLetterRecipients.AsNoTracking()
            .Where(r => r.NewsLetterId == newsletterId
                        && sends.Any(s => s.Id == r.NewsLetterSendId && s.AgentUserId == agentId)
                        && (r.SentAt != null || r.DeliveredAt != null || r.OpenedAt != null || r.ClickedAt != null));
        var emailed = await emailedRows.CountAsync();
        DateTime? lastEmailedAt = emailed == 0 ? null : await emailedRows.MaxAsync(r => r.SentAt);

        var state = states.Contains(NewsLetterSendStatus.Sending) ? "Sending"
            : states.Contains(NewsLetterSendStatus.Scheduled) ? "Scheduled"
            : emailed > 0 ? "Sent"
            : "Draft";
        return new NewsletterSendSummary(state, emailed, states.Count(s => s != NewsLetterSendStatus.Cancelled), lastEmailedAt);
    }
}
