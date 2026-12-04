using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W03-10): when a poll's results may be shown to the public. The ten-answer floor protects
// named clients who were emailed the poll; it was measured on TotalResponded, which anonymous website and share-link
// votes raise. A visitor could vote nine times (clearing the cookie), see the results of a poll two clients had
// answered, and subtract their own votes. When anyone was emailed, only the emailed clients' answers count now.
public static class PollAnonymityFloor
{
    // showAnonymousAtOnce: the vote block and the share link show a poll nobody was emailed from its first answer
    // (every answer is anonymous); the results block waits for ten in every case.
    public static async Task<bool> AllowsAsync(IPRODbContext db, PollSurvey survey, bool showAnonymousAtOnce)
    {
        var floor = PollResultsBuilder.PollResultsMinResponses;
        if (survey.TotalResponded <= 0) return false;
        if (!showAnonymousAtOnce && survey.TotalResponded < floor) return false;   // the emailed answers are fewer still

        var surveyId = survey.Id;
        var emailedAnyone = await db.PollRecipients.AsNoTracking()
            .AnyAsync(r => r.PollSurveyId == surveyId && r.Source == PollRecipientSource.Email);
        if (!emailedAnyone) return showAnonymousAtOnce || survey.TotalResponded >= floor;

        var clientAnswers = await db.PollRecipients.AsNoTracking()
            .CountAsync(r => r.PollSurveyId == surveyId && r.Source == PollRecipientSource.Email && r.Status == PollRecipientStatus.Responded);
        return clientAnswers >= floor;
    }

    // 683 (batch 18 review): the number the floor is measured on, for the adviser's preview note.
    public static async Task<int> CountTowardFloorAsync(IPRODbContext db, PollSurvey survey)
    {
        var surveyId = survey.Id;
        var emailedAnyone = await db.PollRecipients.AsNoTracking()
            .AnyAsync(r => r.PollSurveyId == surveyId && r.Source == PollRecipientSource.Email);
        if (!emailedAnyone) return survey.TotalResponded;
        return await db.PollRecipients.AsNoTracking()
            .CountAsync(r => r.PollSurveyId == surveyId && r.Source == PollRecipientSource.Email && r.Status == PollRecipientStatus.Responded);
    }
}
