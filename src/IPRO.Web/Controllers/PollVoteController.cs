using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.RateLimiting;
using EndpointRateLimits = IPRO.Web.Infrastructure.EndpointRateLimits;

namespace IPRO.Web.Controllers;

[AllowAnonymous]
[Route("Poll/[action]")]
public class PollVoteController : Controller
{
    private readonly IPRODbContext _db;

    public PollVoteController(IPRODbContext db)
    {
        _db = db;
    }

    private async Task<string?> ResolveAgentSiteUrlAsync(int agentUserId)
    {
        var website = await _db.AgentWebsites.FirstOrDefaultAsync(w => w.AgentUserId == agentUserId);
        if (website == null || !website.IsPublished) return null;

        var boundDomain = await _db.AgentDomains
            .Where(d => d.AgentUserId == agentUserId && d.IsPrimary && d.AzureBindingStatus == AgentDomainStatus.Bound)
            .Where(d => d.OwnershipVerifiedAt != null)   // 592: proven to be this adviser's
            .FirstOrDefaultAsync();
        if (boundDomain != null && !string.IsNullOrWhiteSpace(boundDomain.DomainName))
        {
            return $"https://{boundDomain.DomainName}";
        }

        // AgentUser.DomainName already stores the full temporary domain (e.g. "janedoe.247advisers.com").
        var agentUser = await _db.AgentUsers.FirstOrDefaultAsync(u => u.Id == agentUserId);
        if (agentUser == null || string.IsNullOrWhiteSpace(agentUser.DomainName)) return null;

        return $"https://{agentUser.DomainName}";
    }

    [HttpGet]
    public async Task<IActionResult> Vote(string token)
    {
        var trimmedToken = token?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedToken))
        {
            ViewBag.State = "invalid";
            return View();
        }

        var recipient = await _db.PollRecipients.FirstOrDefaultAsync(r => r.VoteToken == trimmedToken);
        if (recipient == null)
        {
            ViewBag.State = "invalid";
            return View();
        }

        var survey = await _db.PollSurveys.FirstOrDefaultAsync(s => s.Id == recipient.PollSurveyId);
        if (survey == null)
        {
            ViewBag.State = "invalid";
            return View();
        }

        if (recipient.Status == PollRecipientStatus.Responded)
        {
            ViewBag.State = "already-voted";
            ViewBag.AgentSiteUrl = await ResolveAgentSiteUrlAsync(survey.AgentUserId);
            return View();
        }

        var questions = await _db.PollQuestions.Where(q => q.PollSurveyId == survey.Id).OrderBy(q => q.SortOrder).ToListAsync();
        var questionIds = questions.Select(q => q.Id).ToList();
        var options = await _db.PollOptions.Where(o => questionIds.Contains(o.PollQuestionId)).OrderBy(o => o.SortOrder).ToListAsync();

        ViewBag.State = "form";
        ViewBag.Survey = survey;
        ViewBag.Questions = questions;
        ViewBag.OptionsByQuestion = options.GroupBy(o => o.PollQuestionId).ToDictionary(g => g.Key, g => g.ToList());
        ViewBag.Token = trimmedToken;
        return View();
    }

    [EnableRateLimiting(EndpointRateLimits.PollVote)]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Vote(PollVoteSubmissionViewModel model)
    {
        var trimmedToken = model.Token?.Trim() ?? string.Empty;
        var recipient = string.IsNullOrWhiteSpace(trimmedToken)
            ? null
            : await _db.PollRecipients.FirstOrDefaultAsync(r => r.VoteToken == trimmedToken);

        if (recipient == null)
        {
            ViewBag.State = "invalid";
            return View();
        }

        var survey = await _db.PollSurveys.FirstOrDefaultAsync(s => s.Id == recipient.PollSurveyId);
        if (survey == null)
        {
            ViewBag.State = "invalid";
            return View();
        }

        if (recipient.Status == PollRecipientStatus.Responded)
        {
            ViewBag.State = "already-voted";
            ViewBag.AgentSiteUrl = await ResolveAgentSiteUrlAsync(survey.AgentUserId);
            return View();
        }

        var questions = await _db.PollQuestions.Where(q => q.PollSurveyId == survey.Id).OrderBy(q => q.SortOrder).ToListAsync();
        var questionIds = questions.Select(q => q.Id).ToHashSet();
        var options = await _db.PollOptions.Where(o => questionIds.Contains(o.PollQuestionId)).ToListAsync();
        var optionsByQuestion = options.GroupBy(o => o.PollQuestionId).ToDictionary(g => g.Key, g => g.Select(o => o.Id).ToHashSet());

        var answers = model.Answers ?? new List<PollAnswerInput>();
        var answeredQuestionIds = answers.Select(a => a.QuestionId).ToHashSet();

        var allQuestionsAnswered = questionIds.All(qId => answeredQuestionIds.Contains(qId));
        var allAnswersValid = answers.All(a =>
            questionIds.Contains(a.QuestionId) &&
            optionsByQuestion.TryGetValue(a.QuestionId, out var validOptions) &&
            validOptions.Contains(a.OptionId));

        if (!allQuestionsAnswered || !allAnswersValid || answers.Count == 0)
        {
            ViewBag.State = "form";
            ViewBag.Survey = survey;
            ViewBag.Questions = questions;
            ViewBag.OptionsByQuestion = options.GroupBy(o => o.PollQuestionId).ToDictionary(g => g.Key, g => g.ToList());
            ViewBag.Token = trimmedToken;
            ViewBag.Error = "Please answer every question before submitting.";
            return View();
        }

        // 683 (audit 2026-11-26, W03-11): the counters were read, then written back as an absolute number, so two
        // answers arriving together both wrote 8 over 7 and one was lost. The recipient is now claimed by ONE
        // conditional update (a second press of Submit matches nothing and is told it has voted), and the poll's
        // and the send's counters are added to by the database itself, all in one transaction.
        await using (var voting = await _db.Database.BeginTransactionAsync())
        {
            var now = DateTime.UtcNow;
            var recipientId = recipient.Id;
            var claimed = await _db.PollRecipients
                .Where(r => r.Id == recipientId && r.Status != PollRecipientStatus.Responded)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(r => r.Status, PollRecipientStatus.Responded)
                    .SetProperty(r => r.RespondedAt, now)
                    .SetProperty(r => r.UpdatedAt, now));
            if (claimed != 1)
            {
                await voting.RollbackAsync();
                ViewBag.State = "already-voted";
                ViewBag.AgentSiteUrl = await ResolveAgentSiteUrlAsync(survey.AgentUserId);
                return View();
            }

            foreach (var answer in answers.DistinctBy(a => a.QuestionId))
            {
                _db.PollAnswers.Add(new PollAnswer
                {
                    PollRecipientId = recipient.Id,
                    PollQuestionId = answer.QuestionId,
                    PollOptionId = answer.OptionId
                });
            }
            await _db.SaveChangesAsync();

            var surveyId = survey.Id;
            await _db.PollSurveys.Where(s => s.Id == surveyId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalResponded, s => s.TotalResponded + 1));
            if (recipient.PollSendId is int sendId)
            {
                await _db.PollSends.Where(s => s.Id == sendId)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalResponded, s => s.TotalResponded + 1));
            }
            await voting.CommitAsync();
        }
        // The tracked rows as the updates left them, for anything later on this request.
        await _db.Entry(recipient).ReloadAsync();
        await _db.Entry(survey).ReloadAsync();

        ViewBag.State = "submitted";
        ViewBag.AgentSiteUrl = await ResolveAgentSiteUrlAsync(survey.AgentUserId);
        return View();
    }

    // 450 (2026-09-02): an anonymous vote from a website page. The block on the page vouches for the
    // survey (a visible PollVote block whose settings name it, on a page of the survey owner's site),
    // one vote per browser via cookie, and a per-survey hourly cap against floods. The visitor is
    // recorded as a Website recipient: no client, no email, no token they could reuse.
    private const int WebsiteVotesPerSurveyPerHour = 300;

    [EnableRateLimiting(EndpointRateLimits.PollVote)]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> WebsiteVote(IPRO.Web.Models.WebsitePollVoteSubmission model)
    {
        var returnPath = NormalizeReturnPath(model.ReturnPath);
        IActionResult Back(string outcome) => LocalRedirect($"{returnPath}{(returnPath.Contains('?') ? "&" : "?")}poll={outcome}&block={model.BlockId}#poll-{model.BlockId}");

        var block = await _db.WebsiteContentBlocks.AsNoTracking()
            .Where(b => b.Id == model.BlockId && b.IsVisible && b.BlockType == WebsiteBlockTypes.PollVote)
            .Select(b => new { b.SettingsJson, b.WebsitePage.AgentWebsite.AgentUserId })
            .FirstOrDefaultAsync();
        if (block == null || WebsitePollResultsSettings.FromJson(block.SettingsJson).PollSurveyId != model.SurveyId)
            return Back("invalid");

        var survey = await _db.PollSurveys.FirstOrDefaultAsync(s => s.Id == model.SurveyId && s.AgentUserId == block.AgentUserId);
        if (survey == null) return Back("invalid");

        return Back(await TakeVisitorVoteAsync(survey, model.Answers, "Website visitor"));
    }

    // An anonymous vote, from a website page's block (450) or from the poll's share link (685): one vote a
    // browser (cookie), an hourly cap for the poll against floods, every question answered with one of its own
    // options. Recorded as a Website recipient: no client, no email, no token that could be used again. Returns
    // what happened: "already", "busy", "incomplete" or "thanks".
    private async Task<string> TakeVisitorVoteAsync(PollSurvey survey, List<IPRO.Web.Models.PollAnswerInput>? posted, string visitorName)
    {
        if (IPRO.Web.Infrastructure.PollVoteCookies.Read(Request).Contains(survey.Id))
            return "already";

        var since = DateTime.UtcNow.AddHours(-1);
        var recent = await _db.PollRecipients.CountAsync(r => r.PollSurveyId == survey.Id && r.Source == PollRecipientSource.Website && r.CreatedAt >= since);
        if (recent >= WebsiteVotesPerSurveyPerHour) return "busy";

        // 683 (audit 2026-11-26, W03-17): the Responded row, its answers and the count were three saves with nothing
        // around them, so a failure after the first left a vote that locks the poll and counts in no result. They are
        // one transaction now. Its first statement adds to the poll's count (W03-11) and so holds the poll's row: an
        // edit of the poll waits for the vote, and the vote checks the questions as they are once the edit is saved.
        await using var voting = await _db.Database.BeginTransactionAsync();
        var votedSurveyId = survey.Id;
        await _db.PollSurveys.Where(s => s.Id == votedSurveyId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalResponded, s => s.TotalResponded + 1));

        var questions = await _db.PollQuestions.Where(q => q.PollSurveyId == survey.Id).Select(q => q.Id).ToListAsync();
        var options = await _db.PollOptions.Where(o => questions.Contains(o.PollQuestionId)).Select(o => new { o.Id, o.PollQuestionId }).ToListAsync();
        var validOptions = options.GroupBy(o => o.PollQuestionId).ToDictionary(g => g.Key, g => g.Select(o => o.Id).ToHashSet());
        var answers = (posted ?? new List<IPRO.Web.Models.PollAnswerInput>()).DistinctBy(a => a.QuestionId).ToList();
        var complete = questions.Count > 0
            && questions.All(q => answers.Any(a => a.QuestionId == q))
            && answers.All(a => validOptions.TryGetValue(a.QuestionId, out var ok) && ok.Contains(a.OptionId));
        if (!complete)
        {
            await voting.RollbackAsync();
            return "incomplete";
        }

        var recipient = new PollRecipient
        {
            PollSurveyId = survey.Id,
            Source = PollRecipientSource.Website,
            Status = PollRecipientStatus.Responded,
            Email = string.Empty,
            RecipientName = visitorName,
            VoteToken = Guid.NewGuid().ToString("N"),
            RespondedAt = DateTime.UtcNow
        };
        _db.PollRecipients.Add(recipient);
        await _db.SaveChangesAsync();
        foreach (var a in answers)
            _db.PollAnswers.Add(new PollAnswer { PollRecipientId = recipient.Id, PollQuestionId = a.QuestionId, PollOptionId = a.OptionId });
        await _db.SaveChangesAsync();
        await voting.CommitAsync();
        // 683 (audit 2026-11-26, W03-11): added to by the database (above), not written back from this request's read,
        // so two visitors voting at the same moment are both counted. The tracked row is then read again, for the
        // results a later page of the same request shows.
        await _db.Entry(survey).ReloadAsync();

        IPRO.Web.Infrastructure.PollVoteCookies.Append(Request, Response, survey.Id);
        return "thanks";
    }

    // ---- 685 part B (the owner, 2026-11-28): the poll's share link ---------------------------------------------
    //
    // "A poll needs to be sent to as many clients or be able to have a link on social media to attract
    // people/clients to poll." /Poll/Open/<code> is that link: the adviser makes it on the poll's page
    // (PollsController.ShareLink) and posts it anywhere. It works on the adviser's own domain and on iPro's
    // address ("poll" is one of the paths an adviser's host never gives to the public site). The code itself
    // vouches for the poll, as a block on a page of the owner's site does for a website vote.

    // The poll a code opens, with its adviser; null for anything else. A suspended adviser's poll is closed, as
    // their website is.
    private async Task<(PollSurvey Survey, AgentUser Adviser)?> SharedPollAsync(string? code)
    {
        var trimmed = code?.Trim().ToLowerInvariant();
        if (!IPRO.Web.Infrastructure.PollShareLinks.LooksLikeCode(trimmed)) return null;
        var survey = await _db.PollSurveys.FirstOrDefaultAsync(s => s.ShareCode == trimmed);
        if (survey == null) return null;
        var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == survey.AgentUserId);
        return adviser is { IsActive: true } ? (survey, adviser) : null;
    }

    [HttpGet("{code}")]
    public async Task<IActionResult> Open(string code)
    {
        var shared = await SharedPollAsync(code);
        var questions = shared == null
            ? new List<PollQuestion>()
            : await _db.PollQuestions.AsNoTracking().Where(q => q.PollSurveyId == shared.Value.Survey.Id).OrderBy(q => q.SortOrder).ToListAsync();
        if (shared == null || questions.Count == 0)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return View("Open", new SharedPollPage { State = "invalid" });
        }

        var (survey, adviser) = shared.Value;
        var questionIds = questions.Select(q => q.Id).ToList();
        var options = await _db.PollOptions.AsNoTracking().Where(o => questionIds.Contains(o.PollQuestionId)).OrderBy(o => o.SortOrder).ToListAsync();
        var outcome = Request.Query["v"].ToString();
        var voted = IPRO.Web.Infrastructure.PollVoteCookies.Read(Request).Contains(survey.Id);

        var page = new SharedPollPage
        {
            State = voted ? "voted" : "form",
            Code = survey.ShareCode!,
            Title = survey.Title,
            Intro = survey.IntroText,
            Business = AdviserSender.BusinessName(adviser),
            AgentSiteUrl = await ResolveAgentSiteUrlAsync(adviser.Id),
            Message = outcome switch
            {
                "thanks" when voted => "Thanks for voting.",
                "already" => "You have already voted in this poll.",
                "incomplete" => "Please answer every question before submitting.",
                "busy" => "This poll is very busy right now. Please try again in a little while.",
                _ => string.Empty
            },
            MessageIsError = outcome is "incomplete" or "busy"
        };
        foreach (var q in questions)
        {
            var shown = new PollVoteQuestion { Id = q.Id, Text = q.Text };
            foreach (var o in options.Where(o => o.PollQuestionId == q.Id))
                shown.Options.Add(new PollVoteOption { Id = o.Id, Text = o.Text });
            page.Questions.Add(shown);
        }
        if (voted)
        {
            // The website block's rule (PollVoteBuilder): at once when nobody was emailed, because every answer is
            // anonymous; from ten answers when named clients were emailed.
            // 683 (audit 2026-11-26, W03-10): ten answers from the emailed clients, not ten of any kind.
            if (await IPRO.Web.Infrastructure.PollAnonymityFloor.AllowsAsync(_db, survey, showAnonymousAtOnce: true))
                page.Results = await IPRO.Web.Infrastructure.PollResultsBuilder.AggregateAsync(_db, survey);
        }
        return View("Open", page);
    }

    [EnableRateLimiting(EndpointRateLimits.PollVote)]
    [HttpPost("{code}"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Open(string code, SharedPollVote model)
    {
        var shared = await SharedPollAsync(code);
        if (shared == null) return NotFound();
        var survey = shared.Value.Survey;
        var outcome = await TakeVisitorVoteAsync(survey, model?.Answers, "Share link visitor");
        return LocalRedirect($"/Poll/Open/{survey.ShareCode}?v={outcome}");
    }

    private static string NormalizeReturnPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var p = path.Trim();
        if (!p.StartsWith('/') || p.StartsWith("//") || p.StartsWith("/\\")) return "/";
        return p;
    }
}
