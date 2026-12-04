using System.Linq.Expressions;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Email;

// 685 (the owner, 2026-11-28, reading a poll that had gone to one client and was locked for good: "a poll needs to
// be sent to as many clients... that was not a poll, it was a question"). A poll could be emailed once; after
// that the page offered only Duplicate, which starts a NEW poll whose answers are counted apart. The reason given
// was that nobody should vote twice, and that needs "never the same PERSON twice", not "one send". The tables
// always allowed several sends of one poll, and the totals already span them.
//
// So a later send of a poll goes to the people in its audience who have not had it. This class is the one answer
// to "who has had it", asked by the dispatcher when it builds a send's list and by the Send page before it lets
// a send be made.
public static class PollAudience
{
    public sealed record Had(HashSet<int> ClientIds, HashSet<string> Emails)
    {
        public bool Any => ClientIds.Count > 0 || Emails.Count > 0;

        // By client, and by address: two client records with one address are one inbox.
        public bool Has(int clientId, string? email) =>
            ClientIds.Contains(clientId)
            || (!string.IsNullOrWhiteSpace(email) && Emails.Contains(email.Trim().ToLowerInvariant()));
    }

    // Everyone this poll went to by email, or is about to in a send under way: mailed, answered, or still
    // waiting in a list. A row whose email FAILED is not "has it": a later send tries that person again.
    public static async Task<Had> AlreadySentAsync(IPRODbContext db, int surveyId, CancellationToken ct = default)
    {
        var rows = await db.PollRecipients.AsNoTracking()
            .Where(r => r.PollSurveyId == surveyId && r.Source == PollRecipientSource.Email && r.Status != PollRecipientStatus.Failed)
            .Select(r => new { r.ClientId, r.Email })
            .ToListAsync(ct);
        return new Had(
            rows.Where(r => r.ClientId.HasValue).Select(r => r.ClientId!.Value).ToHashSet(),
            rows.Where(r => !string.IsNullOrWhiteSpace(r.Email)).Select(r => r.Email.Trim().ToLowerInvariant()).ToHashSet(StringComparer.Ordinal));
    }

    // Where a poll rests when no send of it is waiting or going out: Sent once anyone was mailed (its questions
    // stay locked, and it can go to more people), else Draft. The same rule SendClaims uses for a send left
    // half-way by a retired run.
    public static async Task<PollSurveyStatus> RestingStatusAsync(IPRODbContext db, int surveyId, CancellationToken ct = default) =>
        await db.PollRecipients.AnyAsync(r => r.PollSurveyId == surveyId && r.SentAt != null, ct)
            ? PollSurveyStatus.Sent
            : PollSurveyStatus.Draft;

    // 683 (batch 17 review, TODO 729 (4)): a row that was emailed: mailed, or mailed and answered. A website or
    // share-link vote is a Responded row too, and was counted in "Sent to N" as if it had been emailed.
    public static readonly Expression<Func<PollRecipient, bool>> Emailed = r =>
        r.Source == PollRecipientSource.Email
        && (r.Status == PollRecipientStatus.Sent || r.Status == PollRecipientStatus.Responded);

    // 683 (audit 2026-11-26, W03-13): a poll's totals, counted from its recipient rows across every send. The
    // dispatcher sets them when a send ends; a cancelled part-sent send had nobody to set them. The caller saves.
    public static async Task RefreshTotalsAsync(IPRODbContext db, PollSurvey survey, CancellationToken ct = default)
    {
        var surveyId = survey.Id;
        // 683 (TODO 729 (4)): recipients and sent are the people the poll was emailed to, not its website voters.
        survey.TotalRecipients = await db.PollRecipients.CountAsync(r => r.PollSurveyId == surveyId && r.Source == PollRecipientSource.Email, ct);
        survey.TotalSent = await db.PollRecipients.Where(r => r.PollSurveyId == surveyId).CountAsync(Emailed, ct);
        survey.TotalFailed = await db.PollRecipients.CountAsync(r => r.PollSurveyId == surveyId
            && r.Status == PollRecipientStatus.Failed, ct);
    }
}
