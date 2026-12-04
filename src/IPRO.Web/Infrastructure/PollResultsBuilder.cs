using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

public static class PollResultsBuilder
{
    public const int PollResultsMinResponses = 10;

    // isOwnerPreview: the anonymity threshold below exists to protect respondents from a real visitor
    // seeing individual-identifiable results on the live public site. It serves no purpose when the
    // person viewing is the agent themselves, authenticated, looking at their own preview -- so preview
    // callers pass true to bypass it and let the agent see their own poll block while composing.
    // 450: the same aggregation feeds the PollVote block's result view, so it lives in one place.
    public static async Task<PollResultsBlockData> AggregateAsync(IPRODbContext db, PollSurvey survey)
    {
        var questions = await db.PollQuestions.Where(q => q.PollSurveyId == survey.Id).OrderBy(q => q.SortOrder).ToListAsync();
        var questionIds = questions.Select(q => q.Id).ToList();
        var options = await db.PollOptions.Where(o => questionIds.Contains(o.PollQuestionId)).OrderBy(o => o.SortOrder).ToListAsync();
        var counts = await CountsByOptionAsync(db, survey.Id);

        var data = new PollResultsBlockData { Title = survey.Title, TotalResponded = survey.TotalResponded };
        foreach (var question in questions)
        {
            var questionOptions = options.Where(o => o.PollQuestionId == question.Id).ToList();
            var questionTotal = questionOptions.Sum(o => counts.GetValueOrDefault(o.Id, 0));
            var questionData = new PollResultsQuestion { Text = question.Text };
            foreach (var option in questionOptions)
            {
                var count = counts.GetValueOrDefault(option.Id, 0);
                questionData.Options.Add(new PollResultsOption
                {
                    Text = option.Text,
                    Count = count,
                    Percent = questionTotal > 0 ? (int)Math.Round(count * 100.0 / questionTotal) : 0
                });
            }
            data.Questions.Add(questionData);
        }
        return data;
    }

    // 683 (audit 2026-11-26, W03-06 and W12-03): how many answers each option of a poll has, counted by the
    // database in one grouped query. Both readers (the adviser's Results page and every public page that
    // shows a poll's results) first loaded the id of EVERY recipient of the poll, then sent the whole list
    // back as a literal IN (...) to count the answers: one row per emailed client and per anonymous vote
    // (a poll takes 300 website or share-link votes an hour), on each view of a public page.
    public static Task<Dictionary<int, int>> CountsByOptionAsync(IPRODbContext db, int surveyId) =>
        (from answer in db.PollAnswers
         join recipient in db.PollRecipients on answer.PollRecipientId equals recipient.Id
         where recipient.PollSurveyId == surveyId
         group answer by answer.PollOptionId into byOption
         select new { OptionId = byOption.Key, Count = byOption.Count() })
        .ToDictionaryAsync(x => x.OptionId, x => x.Count);

    public static async Task<Dictionary<int, PollResultsBlockData>> BuildAsync(IPRODbContext db, int agentUserId, WebsitePage? currentPage, bool isOwnerPreview = false)
    {
        var result = new Dictionary<int, PollResultsBlockData>();
        var pollBlocks = currentPage?.Blocks.Where(b => b.BlockType == WebsiteBlockTypes.PollResults && b.IsVisible).ToList()
            ?? new List<WebsiteContentBlock>();
        if (pollBlocks.Count == 0) return result;

        foreach (var block in pollBlocks)
        {
            var settings = WebsitePollResultsSettings.FromJson(block.SettingsJson);
            if (settings.PollSurveyId <= 0) continue;

            var survey = await db.PollSurveys.FirstOrDefaultAsync(s => s.Id == settings.PollSurveyId && s.AgentUserId == agentUserId);
            // 683 (audit 2026-11-26, W03-10): ten answers from the emailed clients when anyone was emailed, not ten of
            // any kind; ten of any kind for a poll nobody was emailed, as before (PollAnonymityFloor).
            if (survey == null) continue;
            var allowed = await PollAnonymityFloor.AllowsAsync(db, survey, showAnonymousAtOnce: false);
            if (!isOwnerPreview && !allowed) continue;

            var data = await AggregateAsync(db, survey);
            data.HiddenOnLiveSite = !allowed;
            data.FloorCount = await PollAnonymityFloor.CountTowardFloorAsync(db, survey);
            result[block.Id] = data;
        }

        return result;
    }
}
