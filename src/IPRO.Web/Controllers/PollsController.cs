using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class PollsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IClientService _clients;
    private readonly IPackageEntitlementService _entitlements;
    private readonly PollDispatcher _dispatcher;
    // 685: asked who may be mailed a poll, where the Send page counts the people a later send would reach. The
    // rule itself stays in EmailConsentService, its one home.
    private readonly IPRO.Business.Services.IEmailConsentService? _consent;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public PollsController(IPRODbContext db, IClientService clients, IPackageEntitlementService entitlements, PollDispatcher dispatcher,
        IPRO.Business.Services.IEmailConsentService? consent = null)
    {
        _db = db;
        _clients = clients;
        _entitlements = entitlements;
        _dispatcher = dispatcher;
        _consent = consent;
    }

    public async Task<IActionResult> Index()
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        var polls = await _db.PollSurveys
            .Where(p => p.AgentUserId == AgentId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync();
        // 668: a Results link for every poll with a response, website votes included.
        var pollIds = polls.Select(p => p.Id).ToList();
        ViewBag.WithResponses = (await _db.PollRecipients
                .Where(r => pollIds.Contains(r.PollSurveyId) && r.Status == PollRecipientStatus.Responded)
                .Select(r => r.PollSurveyId).Distinct().ToListAsync())
            .ToHashSet();
        // 683 (batch 17 review, TODO 729 (4)): "Sent" is the clients each poll was emailed to, counted from its rows.
        // The stored total could count website voters, and a poll not sent since keeps that number.
        ViewBag.EmailedCounts = await _db.PollRecipients
            .Where(r => pollIds.Contains(r.PollSurveyId))
            .Where(PollAudience.Emailed)
            .GroupBy(r => r.PollSurveyId)
            .Select(g => new { PollId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.PollId, x => x.Count);
        // 683 (audit 2026-11-26, W03-09; the owner, 2026-12-04: "Show apart"): the responses split into emailed
        // clients' answers and website / share-link votes, so the list reads "10 / 3 + 30 website", not "10 / 33".
        ViewBag.ResponseSplit = await _db.PollRecipients
            .Where(r => pollIds.Contains(r.PollSurveyId) && r.Status == PollRecipientStatus.Responded)
            .GroupBy(r => r.PollSurveyId)
            .Select(g => new
            {
                PollId = g.Key,
                Emailed = g.Sum(r => r.Source == PollRecipientSource.Email ? 1 : 0),
                Website = g.Sum(r => r.Source == PollRecipientSource.Website ? 1 : 0)
            })
            .ToDictionaryAsync(x => x.PollId, x => (Emailed: x.Emailed, Website: x.Website));
        ViewBag.AgentTimeZone = await GetAgentTimeZoneAsync();   // 639: the dates on the page
        return View(polls);
    }

    public async Task<IActionResult> Create()
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        return View(new PollSurveyBuilderViewModel
        {
            Questions = new List<PollQuestionInput> { new() { Options = new List<string> { "", "" } } }
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(PollSurveyBuilderViewModel model)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        if (!ValidateBuilder(model))
        {
            return View(model);
        }

        var survey = new PollSurvey
        {
            AgentUserId = AgentId,
            Title = model.Title.Trim(),
            Subject = model.Subject.Trim(),
            IntroText = model.IntroText.Trim(),
            Status = PollSurveyStatus.Draft
        };
        _db.PollSurveys.Add(survey);
        await _db.SaveChangesAsync();

        await SaveQuestionsAsync(survey.Id, model);

        TempData["Success"] = "Poll saved as a draft.";
        return RedirectToAction(nameof(Preview), new { id = survey.Id });
    }

    public async Task<IActionResult> Edit(int id)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        var survey = await _db.PollSurveys.FirstOrDefaultAsync(p => p.Id == id && p.AgentUserId == AgentId);
        if (survey == null) return NotFound();
        if (survey.Status != PollSurveyStatus.Draft)
        {
            TempData["Error"] = "Only draft polls that have not been sent can be edited.";
            return RedirectToAction(nameof(Preview), new { id });
        }
        if (await HasResponsesAsync(survey.Id))
        {
            TempData["Error"] = LockedByVotes;
            return RedirectToAction(nameof(Preview), new { id });
        }

        var questions = await _db.PollQuestions.Where(q => q.PollSurveyId == id).OrderBy(q => q.SortOrder).ToListAsync();
        var questionIds = questions.Select(q => q.Id).ToList();
        var options = await _db.PollOptions.Where(o => questionIds.Contains(o.PollQuestionId)).OrderBy(o => o.SortOrder).ToListAsync();

        var model = new PollSurveyBuilderViewModel
        {
            Id = survey.Id,
            Title = survey.Title,
            Subject = survey.Subject,
            IntroText = survey.IntroText,
            Questions = questions.Select(q => new PollQuestionInput
            {
                Text = q.Text,
                Options = options.Where(o => o.PollQuestionId == q.Id).Select(o => o.Text).ToList()
            }).ToList()
        };
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(PollSurveyBuilderViewModel model)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        var survey = await _db.PollSurveys.FirstOrDefaultAsync(p => p.Id == model.Id && p.AgentUserId == AgentId);
        if (survey == null) return NotFound();
        if (survey.Status != PollSurveyStatus.Draft)
        {
            TempData["Error"] = "Only draft polls that have not been sent can be edited.";
            return RedirectToAction(nameof(Preview), new { id = model.Id });
        }
        // 668: saving an edit deletes and re-creates every question and option, so the votes already
        // cast (website votes leave a poll a Draft) would stop counting. Checked again here, not only
        // on the form, because a vote can land while the form is open.
        if (await HasResponsesAsync(survey.Id))
        {
            TempData["Error"] = LockedByVotes;
            return RedirectToAction(nameof(Preview), new { id = model.Id });
        }

        if (!ValidateBuilder(model))
        {
            return View(model);
        }

        // 683 (audit 2026-11-26, W03-14): the old questions were deleted and saved, then the new ones saved one by one,
        // so a failure part-way lost the questions, and a website vote could land between the check above and the
        // delete. All of it is now one transaction that first holds the poll's row (a website vote takes the same
        // row first, PollVoteController.TakeVisitorVoteAsync) and checks for responses again while holding it.
        await using (var editing = await _db.Database.BeginTransactionAsync())
        {
            var surveyId = survey.Id;
            var held = await _db.PollSurveys
                .Where(p => p.Id == surveyId && p.AgentUserId == AgentId && p.Status == PollSurveyStatus.Draft)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.UpdatedAt, DateTime.UtcNow));
            if (held != 1 || await HasResponsesAsync(surveyId))
            {
                await editing.RollbackAsync();
                TempData["Error"] = held != 1 ? "Only draft polls that have not been sent can be edited." : LockedByVotes;
                return RedirectToAction(nameof(Preview), new { id = surveyId });
            }

            survey.Title = model.Title.Trim();
            survey.Subject = model.Subject.Trim();
            survey.IntroText = model.IntroText.Trim();
            survey.UpdatedAt = DateTime.UtcNow;

            var existingQuestions = await _db.PollQuestions.Where(q => q.PollSurveyId == survey.Id).ToListAsync();
            var existingQuestionIds = existingQuestions.Select(q => q.Id).ToList();
            var existingOptions = await _db.PollOptions.Where(o => existingQuestionIds.Contains(o.PollQuestionId)).ToListAsync();
            _db.PollOptions.RemoveRange(existingOptions);
            _db.PollQuestions.RemoveRange(existingQuestions);
            await _db.SaveChangesAsync();

            await SaveQuestionsAsync(survey.Id, model);
            await editing.CommitAsync();
        }

        TempData["Success"] = "Poll updated.";
        return RedirectToAction(nameof(Preview), new { id = survey.Id });
    }

    public async Task<IActionResult> Preview(int id)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        var survey = await _db.PollSurveys.FirstOrDefaultAsync(p => p.Id == id && p.AgentUserId == AgentId);
        if (survey == null) return NotFound();

        var questions = await _db.PollQuestions.Where(q => q.PollSurveyId == id).OrderBy(q => q.SortOrder).ToListAsync();
        var questionIds = questions.Select(q => q.Id).ToList();
        var options = await _db.PollOptions.Where(o => questionIds.Contains(o.PollQuestionId)).OrderBy(o => o.SortOrder).ToListAsync();
        var sends = await _db.PollSends.Where(s => s.PollSurveyId == id).OrderByDescending(s => s.ScheduledAt).ToListAsync();

        ViewBag.Questions = questions;
        ViewBag.OptionsByQuestion = options.GroupBy(o => o.PollQuestionId).ToDictionary(g => g.Key, g => g.ToList());
        ViewBag.Sends = sends;
        ViewBag.ResponseCount = await _db.PollRecipients.CountAsync(r => r.PollSurveyId == id && r.Status == PollRecipientStatus.Responded);   // 668
        ViewBag.AgentTimeZone = await GetAgentTimeZoneAsync();   // 639: the dates on the page
        // 685 part B: the poll's share link, on the adviser's own domain when it serves, else on iPro's address
        // (the same choice the client portal's links make).
        if (!string.IsNullOrEmpty(survey.ShareCode))
        {
            var configuration = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
            ViewBag.ShareUrl = PollShareLinks.Url(await ClientPortalUrls.GetBaseUrlAsync(_db, AgentId, configuration), survey.ShareCode);
        }
        return View(survey);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Duplicate(int id)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        var source = await _db.PollSurveys.FirstOrDefaultAsync(p => p.Id == id && p.AgentUserId == AgentId);
        if (source == null) return NotFound();

        var copy = new PollSurvey
        {
            AgentUserId = AgentId,
            Title = CopyTitle(source.Title),
            Subject = source.Subject,
            IntroText = source.IntroText,
            Status = PollSurveyStatus.Draft
        };
        _db.PollSurveys.Add(copy);
        await _db.SaveChangesAsync();

        var questions = await _db.PollQuestions.Where(q => q.PollSurveyId == id).OrderBy(q => q.SortOrder).ToListAsync();
        var questionIds = questions.Select(q => q.Id).ToList();
        var options = await _db.PollOptions.Where(o => questionIds.Contains(o.PollQuestionId)).OrderBy(o => o.SortOrder).ToListAsync();

        foreach (var question in questions)
        {
            var newQuestion = new PollQuestion { PollSurveyId = copy.Id, Text = question.Text, SortOrder = question.SortOrder };
            _db.PollQuestions.Add(newQuestion);
            await _db.SaveChangesAsync();

            foreach (var option in options.Where(o => o.PollQuestionId == question.Id))
            {
                _db.PollOptions.Add(new PollOption { PollQuestionId = newQuestion.Id, Text = option.Text, SortOrder = option.SortOrder });
            }
            await _db.SaveChangesAsync();
        }

        TempData["Success"] = "Poll copied as a new reusable draft.";
        return RedirectToAction(nameof(Edit), new { id = copy.Id });
    }

    public async Task<IActionResult> Send(int id)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        var survey = await _db.PollSurveys.FirstOrDefaultAsync(p => p.Id == id && p.AgentUserId == AgentId);
        if (survey == null) return NotFound();
        if (!await _db.PollQuestions.AnyAsync(q => q.PollSurveyId == id))
        {
            TempData["Error"] = "Add at least one question before sending this poll.";
            return RedirectToAction(nameof(Preview), new { id });
        }
        // 685: a poll can be sent again once the send before it has gone; one that is waiting or going out comes first.
        if (survey.Status is PollSurveyStatus.Scheduled or PollSurveyStatus.Sending)
        {
            TempData["Error"] = SendUnderWay;
            return RedirectToAction(nameof(Preview), new { id });
        }

        await LoadSendContextAsync();
        await LoadAlreadySentAsync(survey.Id);
        return View(new PollSendViewModel
        {
            PollSurveyId = survey.Id,
            Title = survey.Title,
            SendNow = true,
            ScheduledAt = ViewBag.AgentNow is DateTime now ? now.AddMinutes(5) : DateTime.Now.AddMinutes(5)
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Send(PollSendViewModel model)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        var survey = await _db.PollSurveys.FirstOrDefaultAsync(p => p.Id == model.PollSurveyId && p.AgentUserId == AgentId);
        if (survey == null) return NotFound();

        // 683 (audit 2026-11-26, W03-04): what the Send page asks before it shows is asked again here, where
        // the send is made. The page is only offered for a draft with questions; this action took any poll
        // by its address: one already sent, one with no questions, or the same draft from a second press.
        if (!await _db.PollQuestions.AnyAsync(q => q.PollSurveyId == survey.Id))
        {
            TempData["Error"] = "Add at least one question before sending this poll.";
            return RedirectToAction(nameof(Preview), new { id = survey.Id });
        }

        ValidateSendRequest(model);
        // X06-20: "Schedule for later" needs a time that has not gone by, read in the adviser's own time zone, as e-cards,
        // e-letters and newsletters ask since W05-16. A date picked in the past by mistake was stored as it was, and the
        // next run of the dispatcher mailed the whole audience at once.
        if (!model.SendNow && model.ScheduledAt.HasValue
            && !AgentTimeZoneHelper.IsLaterThanNow(model.ScheduledAt.Value, await GetAgentTimeZoneAsync(), DateTime.UtcNow))
        {
            ModelState.AddModelError(nameof(model.ScheduledAt), AgentTimeZoneHelper.ChooseALaterTime);
        }
        // 685 (the owner, 2026-11-28): a poll that was sent can be sent to MORE people. A later send goes to
        // those in its audience who have not had the poll (PollAudience); with nobody new there is nothing
        // to send, and saying so here beats a send that reaches no one.
        if (ModelState.IsValid)
        {
            var had = await PollAudience.AlreadySentAsync(_db, survey.Id);
            if (had.Any && await CountNewAsync(model, had) == 0)
            {
                ModelState.AddModelError(NewsletterSendRules.AudienceField,
                    "Nobody new in that audience can be sent this poll: everyone there has already received it, or has unsubscribed from these emails. Choose another audience.");
            }
        }
        if (!ModelState.IsValid)
        {
            await LoadSendContextAsync();
            await LoadAlreadySentAsync(survey.Id);
            model.Title = survey.Title;
            return View(model);
        }

        var agentTimeZone = await GetAgentTimeZoneAsync();
        var localSendAt = model.SendNow
            ? AgentTimeZoneHelper.FromUtc(DateTime.UtcNow.AddMinutes(1), agentTimeZone)
            : model.ScheduledAt!.Value;

        var audienceLabel = model.AudienceType switch
        {
            NewsLetterAudienceType.AccountType => "Account type",
            NewsLetterAudienceType.IndividualClient => "One individual client",
            _ => "All newsletter subscribers"
        };
        if (model.AudienceType == NewsLetterAudienceType.AccountType && model.ClientCategoryId.HasValue)
        {
            var category = await _db.ClientCategories.FirstOrDefaultAsync(c => c.Id == model.ClientCategoryId.Value && c.AgentUserId == AgentId);
            if (category != null) audienceLabel = $"Account type: {category.Name}";
        }

        var send = new PollSend
        {
            PollSurveyId = survey.Id,
            AgentUserId = AgentId,
            AudienceType = model.AudienceType,
            AudienceLabel = audienceLabel,
            ClientCategoryId = model.AudienceType == NewsLetterAudienceType.AccountType ? model.ClientCategoryId : null,
            ClientId = model.AudienceType == NewsLetterAudienceType.IndividualClient ? model.ClientId : null,
            Status = PollSendStatus.Scheduled,
            ScheduledAt = AgentTimeZoneHelper.ToUtc(localSendAt, agentTimeZone)
        };
        // 683 (W03-04): the draft is claimed by ONE conditional update, with its send in the same transaction.
        // Two presses of Confirm Send each added a send and each mailed the list; the one that matches no
        // draft now stops here. CancelSend puts the poll back to Draft, so a cancelled poll can go again.
        await using (var claiming = await _db.Database.BeginTransactionAsync())
        {
            var surveyId = survey.Id;
            var claimed = await _db.PollSurveys
                // 685: a draft, or a poll whose earlier send has gone. Scheduled and Sending match nothing, so two
                // presses still make one send, and a second send waits until the first is out or cancelled.
                .Where(p => p.Id == surveyId && p.AgentUserId == AgentId
                         && (p.Status == PollSurveyStatus.Draft || p.Status == PollSurveyStatus.Sent))
                .ExecuteUpdateAsync(u => u
                    .SetProperty(p => p.Status, PollSurveyStatus.Scheduled)
                    .SetProperty(p => p.UpdatedAt, DateTime.UtcNow));
            if (claimed != 1)
            {
                await claiming.RollbackAsync();
                TempData["Error"] = SendUnderWay;
                return RedirectToAction(nameof(Preview), new { id = surveyId });
            }
            _db.PollSends.Add(send);
            await _db.SaveChangesAsync();
            await claiming.CommitAsync();
        }
        await _db.Entry(survey).ReloadAsync();   // the row as the claim left it, for the dispatcher below

        if (model.SendNow)
        {
            await _dispatcher.DispatchSendAsync(send.Id);
            // 683 (W05-02): said from the send's own record. It used to claim the poll was sent whatever happened.
            var sendId = send.Id;
            var after = await _db.PollSends.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sendId);
            var outcome = NewsletterSendRules.Outcome("Poll", after?.Status.ToString(), after?.TotalSent ?? 0, after?.TotalRecipients ?? 0);
            TempData[outcome.Ok ? "Success" : "Error"] = outcome.Text;
            return RedirectToAction(nameof(Preview), new { id = survey.Id });
        }

        // 683 (audit 2026-11-26, W03-16): said from the time stored, so a time in the hour skipped in March reads as
        // the time it was moved to (AgentLocalTime.ToUtc); any other time reads exactly as it was typed.
        TempData["Success"] = $"Poll send scheduled for {AgentTimeZoneHelper.FromUtc(send.ScheduledAt, agentTimeZone):MMM d, yyyy h:mm tt} {GetShortTimeZoneLabel(agentTimeZone)}.";
        return RedirectToAction(nameof(Preview), new { id = survey.Id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelSend(int sendId, int pollSurveyId)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        // ONE conditional UPDATE -- see the matching note in NewsLetterService.CancelSendAsync. The
        // old read-then-write could stamp Cancelled on a send a dispatcher had already claimed; the
        // dispatcher then kept mailing and its terminal write put Sent back, so the agent was told
        // the send was cancelled while the whole list received it. Zero rows matched means the send
        // was already claimed, and the agent needs to be told that rather than reassured.
        var cancelled = await _db.PollSends
            .Where(s => s.Id == sendId
                     && s.PollSurveyId == pollSurveyId
                     && s.AgentUserId == AgentId
                     && s.Status == PollSendStatus.Scheduled)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, PollSendStatus.Cancelled));

        if (cancelled != 1)
        {
            TempData["Error"] = "That poll send could not be cancelled -- it has already started sending.";
            return RedirectToAction(nameof(Preview), new { id = pollSurveyId });
        }
        IPRO.DataAccess.SendClaims.ForgetTracked<PollSend>(_db, sendId);
        // 683 (batch 17 review, W03-13): a paused send keeps its unmailed rows Queued; once cancelled they would count as
        // "already sent" and every later send of the poll would skip those clients. They are marked not sent, the way
        // the dispatcher marks a failed send's rows.
        var notSentAt = DateTime.UtcNow;
        await _db.PollRecipients
            .Where(r => r.PollSendId == sendId && r.Status == PollRecipientStatus.Queued)
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, PollRecipientStatus.Failed)
                .SetProperty(r => r.FailureReason, "Not sent: the send was cancelled")
                .SetProperty(r => r.UpdatedAt, notSentAt));

        // 685: with no other send of the poll waiting or going out, the poll goes back to where it rests: Sent
        // when an earlier send reached people (it stays locked and can go to more), else Draft. It used to stay
        // "Scheduled" for good whenever an earlier send existed.
        var anotherUnderWay = await _db.PollSends.AnyAsync(s => s.PollSurveyId == pollSurveyId && s.Id != sendId
            && (s.Status == PollSendStatus.Scheduled || s.Status == PollSendStatus.Sending));
        if (!anotherUnderWay)
        {
            var survey = await _db.PollSurveys.FirstOrDefaultAsync(p => p.Id == pollSurveyId);
            // 683 (audit 2026-11-26, W03-13): a send paused by the provider's limit goes back to Scheduled with part
            // of its list mailed, while its poll stays Sending; cancelled then, the poll stayed Sending for good
            // (no edit, no send, no delete) with 0 sent in its totals, so Results called the emailed answers
            // website votes. The poll is now put back to where it rests from Sending too, and its totals are
            // counted again from the recipient rows, the way the dispatcher counts them.
            if (survey != null && (survey.Status == PollSurveyStatus.Scheduled || survey.Status == PollSurveyStatus.Sending))
            {
                survey.Status = await PollAudience.RestingStatusAsync(_db, pollSurveyId);
                if (survey.Status == PollSurveyStatus.Sent && survey.SentAt == null)
                    survey.SentAt = await _db.PollRecipients.Where(r => r.PollSurveyId == pollSurveyId && r.SentAt != null).MinAsync(r => r.SentAt);
                await PollAudience.RefreshTotalsAsync(_db, survey);
                await _db.SaveChangesAsync();
            }
        }

        TempData["Success"] = "Scheduled poll send cancelled.";
        return RedirectToAction(nameof(Preview), new { id = pollSurveyId });
    }

    public async Task<IActionResult> Results(int id)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        // Read only: the totals below are counted for this page, never saved from it.
        var survey = await _db.PollSurveys.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id && p.AgentUserId == AgentId);
        if (survey == null) return NotFound();
        // 450: how many of the responses were anonymous website votes rather than emailed clients.
        ViewBag.WebsiteVotes = await _db.PollRecipients.CountAsync(r => r.PollSurveyId == survey.Id && r.Source == PollRecipientSource.Website && r.Status == PollRecipientStatus.Responded);
        // 683 (audit 2026-11-26, W03-09; TODO 729 (4)): the response rate is the emailed clients who answered over
        // the clients emailed. It divided every response, website votes included, by the emails sent ("Sent to 10,
        // 33 responded (330%)"), and a poll's stored "sent" could count its website voters. Both are counted here.
        await PollAudience.RefreshTotalsAsync(_db, survey);
        ViewBag.EmailResponses = await _db.PollRecipients.CountAsync(r => r.PollSurveyId == survey.Id && r.Source == PollRecipientSource.Email && r.Status == PollRecipientStatus.Responded);

        var questions = await _db.PollQuestions.Where(q => q.PollSurveyId == id).OrderBy(q => q.SortOrder).ToListAsync();
        var questionIds = questions.Select(q => q.Id).ToList();
        var options = await _db.PollOptions.Where(o => questionIds.Contains(o.PollQuestionId)).OrderBy(o => o.SortOrder).ToListAsync();
        // 683 (audit 2026-11-26, W03-06): counted by the database in one query (PollResultsBuilder).
        var answerCounts = await PollResultsBuilder.CountsByOptionAsync(_db, id);

        ViewBag.Questions = questions;
        ViewBag.OptionsByQuestion = options.GroupBy(o => o.PollQuestionId).ToDictionary(g => g.Key, g => g.ToList());
        ViewBag.AnswerCounts = answerCounts;
        return View(survey);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        var survey = await _db.PollSurveys.FirstOrDefaultAsync(p => p.Id == id && p.AgentUserId == AgentId);
        if (survey == null) return NotFound();
        if (survey.Status != PollSurveyStatus.Draft)
        {
            TempData["Error"] = "Only draft polls that have not been sent can be deleted.";
            return RedirectToAction(nameof(Preview), new { id });
        }
        if (await HasResponsesAsync(survey.Id))
        {
            TempData["Error"] = "This poll already has responses, so it is kept with its results. Remove its block from your website if you no longer want visitors to vote.";
            return RedirectToAction(nameof(Preview), new { id });
        }

        var questions = await _db.PollQuestions.Where(q => q.PollSurveyId == id).ToListAsync();
        var questionIds = questions.Select(q => q.Id).ToList();
        var options = await _db.PollOptions.Where(o => questionIds.Contains(o.PollQuestionId)).ToListAsync();

        _db.PollOptions.RemoveRange(options);
        _db.PollQuestions.RemoveRange(questions);
        _db.PollSurveys.Remove(survey);
        await _db.SaveChangesAsync();

        TempData["Success"] = "Poll deleted.";
        return RedirectToAction(nameof(Index));
    }

    // 668 (2026-11-23): a poll with any response -- an emailed client's or a website visitor's -- keeps its
    // questions, because editing re-creates them and the votes would stop counting. Duplicate makes an
    // editable copy.
    internal const string LockedByVotes = "This poll already has responses, so its questions can't be changed: that would lose the votes. Click Duplicate to make an editable copy.";

    // 683 (audit 2026-11-26, W03-15): the sizes of the poll columns (StartupSchemaRepair.EnsurePollSchemaAsync).
    internal const int TitleMaxLength = 200;
    internal const int SubjectMaxLength = 200;
    internal const int IntroMaxLength = 2000;
    internal const int QuestionMaxLength = 500;
    internal const int OptionMaxLength = 300;

    // 683 (audit 2026-11-26, W03-15): " (copy)" was added to a title that could already fill its column, and the
    // copy failed with an error page. The title is shortened to make room (never splitting a two-part character).
    internal static string CopyTitle(string? title)
    {
        const string suffix = " (copy)";
        var text = title ?? string.Empty;
        var room = TitleMaxLength - suffix.Length;
        if (text.Length > room)
        {
            if (char.IsHighSurrogate(text[room - 1])) room--;
            text = text[..room].TrimEnd();
        }
        return text + suffix;
    }

    private Task<bool> HasResponsesAsync(int surveyId) =>
        _db.PollRecipients.AnyAsync(r => r.PollSurveyId == surveyId && r.Status == PollRecipientStatus.Responded);

    private async Task SaveQuestionsAsync(int surveyId, PollSurveyBuilderViewModel model)
    {
        var sortOrder = 0;
        foreach (var questionInput in model.Questions)
        {
            var text = questionInput.Text?.Trim() ?? string.Empty;
            var validOptions = (questionInput.Options ?? new List<string>())
                .Select(o => o?.Trim() ?? string.Empty)
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .ToList();
            if (string.IsNullOrWhiteSpace(text) || validOptions.Count < 2) continue;

            var question = new PollQuestion { PollSurveyId = surveyId, Text = text, SortOrder = sortOrder++ };
            _db.PollQuestions.Add(question);
            await _db.SaveChangesAsync();

            var optionOrder = 0;
            foreach (var optionText in validOptions)
            {
                _db.PollOptions.Add(new PollOption { PollQuestionId = question.Id, Text = optionText, SortOrder = optionOrder++ });
            }
            await _db.SaveChangesAsync();
        }
    }

    private bool ValidateBuilder(PollSurveyBuilderViewModel model)
    {
        model.Title = model.Title?.Trim() ?? string.Empty;
        model.Subject = model.Subject?.Trim() ?? string.Empty;
        model.IntroText = model.IntroText?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(model.Title))
        {
            ModelState.AddModelError(nameof(model.Title), "Poll title is required.");
        }
        if (string.IsNullOrWhiteSpace(model.Subject))
        {
            ModelState.AddModelError(nameof(model.Subject), "Email subject is required.");
        }

        // 683 (audit 2026-11-26, W03-15): the columns hold 200, 200, 2000, 500 and 300 characters and only the browser
        // checked (the intro box not even there), so a longer text was an error page and the draft was lost. A line
        // break is kept as one character, as the browser's own count has it.
        model.IntroText = model.IntroText.Replace("\r\n", "\n");
        if (model.Title.Length > TitleMaxLength)
            ModelState.AddModelError(nameof(model.Title), $"Keep the poll title to {TitleMaxLength} characters or fewer.");
        if (model.Subject.Length > SubjectMaxLength)
            ModelState.AddModelError(nameof(model.Subject), $"Keep the email subject to {SubjectMaxLength} characters or fewer.");
        if (model.IntroText.Length > IntroMaxLength)
            ModelState.AddModelError(nameof(model.IntroText), $"Keep the intro text to {IntroMaxLength} characters or fewer.");
        var postedQuestions = model.Questions ?? new List<PollQuestionInput>();
        if (postedQuestions.Any(q => (q.Text?.Trim().Length ?? 0) > QuestionMaxLength))
            ModelState.AddModelError("", $"Keep each question to {QuestionMaxLength} characters or fewer.");
        if (postedQuestions.Any(q => (q.Options ?? new List<string>()).Any(o => (o?.Trim().Length ?? 0) > OptionMaxLength)))
            ModelState.AddModelError("", $"Keep each answer option to {OptionMaxLength} characters or fewer.");

        var validQuestionCount = (model.Questions ?? new List<PollQuestionInput>())
            .Count(q => !string.IsNullOrWhiteSpace(q.Text) &&
                        (q.Options ?? new List<string>()).Count(o => !string.IsNullOrWhiteSpace(o)) >= 2);
        if (validQuestionCount == 0)
        {
            ModelState.AddModelError("", "Add at least one question with 2 or more answer options.");
        }

        return ModelState.IsValid;
    }

    // 685 part B (the owner, 2026-11-28): a link to the poll that can be posted on social media or anywhere. Anyone
    // who opens it votes once, anonymously (PollVoteController.Open). Made on request, so a poll has no public
    // address until its adviser wants one; turned off again from the same card.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ShareLink(int id)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        var survey = await _db.PollSurveys.FirstOrDefaultAsync(p => p.Id == id && p.AgentUserId == AgentId);
        if (survey == null) return NotFound();
        if (!await _db.PollQuestions.AnyAsync(q => q.PollSurveyId == id))
        {
            TempData["Error"] = "Add at least one question before sharing this poll.";
            return RedirectToAction(nameof(Preview), new { id });
        }
        if (string.IsNullOrEmpty(survey.ShareCode))
        {
            survey.ShareCode = PollShareLinks.NewCode();
            survey.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }
        TempData["Success"] = "The share link is ready under Share Link. Anyone who opens it can vote once.";
        return RedirectToAction(nameof(Preview), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> StopSharing(int id)
    {
        var gate = await RequirePollAccessAsync();
        if (gate != null) return gate;

        var survey = await _db.PollSurveys.FirstOrDefaultAsync(p => p.Id == id && p.AgentUserId == AgentId);
        if (survey == null) return NotFound();
        if (!string.IsNullOrEmpty(survey.ShareCode))
        {
            survey.ShareCode = null;
            survey.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
        }
        TempData["Success"] = "The share link is turned off: anyone who opens it now is told the poll is not available. The votes already given are kept.";
        return RedirectToAction(nameof(Preview), new { id });
    }

    // 685: what both doors of Send say while a send of the poll is waiting or going out.
    public const string SendUnderWay =
        "A send of this poll is already scheduled or going out, so nothing more was sent. Once it has gone, or you cancel it under Send History, you can send the poll to more people.";

    // 685: how many people this poll has already gone to by email (the Send page says they are skipped).
    private async Task LoadAlreadySentAsync(int surveyId)
    {
        var had = await PollAudience.AlreadySentAsync(_db, surveyId);
        ViewBag.AlreadySent = Math.Max(had.ClientIds.Count, had.Emails.Count);
    }

    // 685: the people in the posted audience who may be mailed a poll and have not had this one. The same audience
    // the dispatcher resolves (every client of the adviser, one group, or one client) and the same consent
    // answer it asks for (EmailConsentService.IsSuppressed: an address, not unsubscribed, on the bulk list).
    private async Task<int> CountNewAsync(PollSendViewModel model, PollAudience.Had had)
    {
        var audience = _db.Clients.AsNoTracking().Where(c => c.AgentUserId == AgentId);
        if (model.AudienceType == NewsLetterAudienceType.AccountType)
            audience = audience.Where(c => c.Categories.Any(cat => cat.Id == model.ClientCategoryId));
        else if (model.AudienceType == NewsLetterAudienceType.IndividualClient)
            audience = audience.Where(c => c.Id == model.ClientId);
        var people = await audience.ToListAsync();
        return people.Count(c => !string.IsNullOrWhiteSpace(c.Email)
            && _consent?.IsSuppressed(c, IPRO.Business.Services.EmailChannel.Poll) != true
            && !had.Has(c.Id, c.Email));
    }

    private void ValidateSendRequest(PollSendViewModel model)
    {
        // 683 (W05-01): the same page as the newsletter's, the same rule: the posted audience says one thing.
        foreach (var (field, message) in NewsletterSendRules.AudienceProblems(model.AudienceType, model.ClientCategoryId, model.ClientId))
        {
            ModelState.AddModelError(field, message);
        }

        if (!model.SendNow && !model.ScheduledAt.HasValue)
        {
            ModelState.AddModelError(nameof(model.ScheduledAt), "Choose a send date and time.");
        }
    }

    private async Task LoadSendContextAsync()
    {
        var subscribers = await _clients.GetNewsletterSubscribersAsync(AgentId);
        ViewBag.SubscriberCount = subscribers.Count();
        ViewBag.AccountTypes = await _db.ClientCategories.Where(c => c.AgentUserId == AgentId).OrderBy(c => c.Name).ToListAsync();
        ViewBag.Clients = await _db.Clients.Where(c => c.AgentUserId == AgentId && c.Email != "").OrderBy(c => c.LastName).ThenBy(c => c.FirstName).ToListAsync();

        var timeZone = await GetAgentTimeZoneAsync();
        ViewBag.AgentTimeZone = timeZone;
        ViewBag.AgentTimeZoneLabel = GetShortTimeZoneLabel(timeZone);
        ViewBag.AgentNow = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, timeZone);
    }

    private async Task<string> GetAgentTimeZoneAsync()
    {
        var agent = await _db.AgentUsers.FirstOrDefaultAsync(a => a.Id == AgentId);
        return AgentTimeZoneHelper.Normalize(agent?.TimeZone);
    }

    private static string GetShortTimeZoneLabel(string timeZone) => timeZone switch
    {
        "(GMT-06:00) Central Time (US & Canada)" => "Central",
        "(GMT-07:00) Mountain Time (US & Canada)" => "Mountain",
        "(GMT-08:00) Pacific Time (US & Canada)" => "Pacific",
        "(GMT-04:00) Atlantic Time (Canada)" => "Atlantic",
        "(GMT-03:30) Newfoundland" => "Newfoundland",
        // 683 (audit 2026-11-26, D01-06): the three zones with no clock change; without these lines a send
        // scheduled in one of them was said to be at an "Eastern" time.
        AgentLocalTime.SaskatchewanTimeZone => "Saskatchewan time",
        AgentLocalTime.YukonTimeZone => "Yukon time",
        AgentLocalTime.BritishColumbiaTimeZone => "British Columbia time",
        _ => "Eastern"
    };

    private async Task<IActionResult?> RequirePollAccessAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.PollSurveys);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }
}
