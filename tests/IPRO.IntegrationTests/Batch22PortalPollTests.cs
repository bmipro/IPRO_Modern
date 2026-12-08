using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 22 group B: polls, testimonials and the client portal. W03-14 a poll edit is one
// transaction; W03-17 a website vote is one transaction; W06-10 the poll send re-reads consent from the database;
// W03-29 the testimonial text is capped on the server and its token is indexed; W03-25 the emailed vote, the
// testimonial submit and the portal preferences have behavioural tests.
public class Batch22PortalPollTests
{
    // ---------------------------------------------------------------- W03-14

    [Fact]
    public async Task A_poll_edit_the_database_refuses_part_way_keeps_the_questions_and_title_it_had()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b22b14", "b22b14@example.test");
        var seed = await SeedPollAsync(testDb, agentId);
        await using (var setup = testDb.CreateContext())
        {
            await setup.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER trg_b22b_option BEFORE INSERT ON PollOptions FOR EACH ROW " +
                "BEGIN IF NEW.Text = 'Refused option' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'refused for the test'; END IF; END");
        }

        await using (var db = testDb.CreateContext())
        {
            var model = new PollSurveyBuilderViewModel
            {
                Id = seed.SurveyId, Title = "Renamed poll", Subject = "One question", IntroText = "A quick one.",
                Questions = new List<PollQuestionInput>
                {
                    new() { Text = "First new question", Options = new List<string> { "Yes", "No" } },
                    new() { Text = "Second new question", Options = new List<string> { "Refused option", "Other" } }
                }
            };
            // The second question's options are refused after the old questions were deleted and the first new one saved.
            await Assert.ThrowsAnyAsync<Exception>(() => Polls(db, agentId).Edit(model));
        }

        await using var check = testDb.CreateContext();
        var questions = await check.PollQuestions.AsNoTracking().Where(q => q.PollSurveyId == seed.SurveyId).Select(q => q.Text).ToListAsync();
        Assert.Equal(new[] { "Which month suits you?" }, questions);
        Assert.Equal(2, await check.PollOptions.AsNoTracking().CountAsync(o => o.PollQuestionId == seed.QuestionId));
        Assert.Equal("Best month for a review?", await check.PollSurveys.AsNoTracking().Where(s => s.Id == seed.SurveyId).Select(s => s.Title).SingleAsync());
        await check.Database.ExecuteSqlRawAsync("DROP TRIGGER trg_b22b_option");
    }

    [Fact]
    public async Task A_poll_edit_still_replaces_the_questions_and_says_so()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b22b14b", "b22b14b@example.test");
        var seed = await SeedPollAsync(testDb, agentId);

        await using (var db = testDb.CreateContext())
        {
            var controller = Polls(db, agentId);
            var result = await controller.Edit(new PollSurveyBuilderViewModel
            {
                Id = seed.SurveyId, Title = "Renamed poll", Subject = "One question", IntroText = "A quick one.",
                Questions = new List<PollQuestionInput>
                {
                    new() { Text = "First new question", Options = new List<string> { "Yes", "No" } },
                    new() { Text = "Second new question", Options = new List<string> { "Spring", "Fall", "" } }
                }
            });
            Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(result).ActionName);
            Assert.Equal("Poll updated.", controller.TempData["Success"]);
        }

        await using var check = testDb.CreateContext();
        var questions = await check.PollQuestions.AsNoTracking().Where(q => q.PollSurveyId == seed.SurveyId).OrderBy(q => q.SortOrder).ToListAsync();
        Assert.Equal(new[] { "First new question", "Second new question" }, questions.Select(q => q.Text).ToArray());
        var questionIds = questions.Select(q => q.Id).ToList();
        Assert.Equal(4, await check.PollOptions.AsNoTracking().CountAsync(o => questionIds.Contains(o.PollQuestionId)));
        Assert.False(await check.PollOptions.AsNoTracking().AnyAsync(o => o.PollQuestionId == seed.QuestionId));
        Assert.Equal("Renamed poll", await check.PollSurveys.AsNoTracking().Where(s => s.Id == seed.SurveyId).Select(s => s.Title).SingleAsync());
    }

    [Fact]
    public async Task A_poll_edit_that_finds_a_vote_once_it_holds_the_poll_changes_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b22b14c", "b22b14c@example.test");
        var seed = await SeedPollAsync(testDb, agentId);
        await using (var other = testDb.CreateContext())
        {
            other.PollRecipients.Add(new PollRecipient
            {
                PollSurveyId = seed.SurveyId, Source = PollRecipientSource.Website, Status = PollRecipientStatus.Responded,
                Email = string.Empty, RecipientName = "Website visitor", VoteToken = Guid.NewGuid().ToString("N"), RespondedAt = DateTime.UtcNow
            });
            await other.SaveChangesAsync();
        }

        await using (var db = testDb.CreateContext())
        {
            var controller = Polls(db, agentId);
            var result = await controller.Edit(new PollSurveyBuilderViewModel
            {
                Id = seed.SurveyId, Title = "Renamed poll", Subject = "One question", IntroText = "A quick one.",
                Questions = new List<PollQuestionInput> { new() { Text = "First new question", Options = new List<string> { "Yes", "No" } } }
            });
            Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(result).ActionName);
            Assert.Equal(PollsController.LockedByVotes, controller.TempData["Error"]);
        }

        await using var check = testDb.CreateContext();
        Assert.Equal(new[] { "Which month suits you?" },
            await check.PollQuestions.AsNoTracking().Where(q => q.PollSurveyId == seed.SurveyId).Select(q => q.Text).ToListAsync());
    }

    // ---------------------------------------------------------------- W03-17

    [Fact]
    public async Task A_share_link_vote_the_database_refuses_part_way_leaves_no_response_and_no_count()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b22b17", "b22b17@example.test");
        var seed = await SeedPollAsync(testDb, agentId);
        var code = PollShareLinks.NewCode();
        await using (var setup = testDb.CreateContext())
        {
            await setup.PollSurveys.Where(s => s.Id == seed.SurveyId).ExecuteUpdateAsync(u => u.SetProperty(s => s.ShareCode, code));
            await setup.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER trg_b22b_answer BEFORE INSERT ON PollAnswers FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'refused for the test'");
        }

        await using (var db = testDb.CreateContext())
        {
            var visitor = Lock583.Prepare(new PollVoteController(db));
            var vote = new SharedPollVote { Answers = new List<PollAnswerInput> { new() { QuestionId = seed.QuestionId, OptionId = seed.OptionId } } };
            await Assert.ThrowsAnyAsync<Exception>(() => visitor.Open(code, vote));
        }

        await using var check = testDb.CreateContext();
        // Before: a Responded row with no answers, which locked the poll against edit and delete and counted nowhere.
        Assert.False(await check.PollRecipients.AsNoTracking().AnyAsync(r => r.PollSurveyId == seed.SurveyId));
        Assert.Equal(0, await check.PollSurveys.AsNoTracking().Where(s => s.Id == seed.SurveyId).Select(s => s.TotalResponded).SingleAsync());
        await check.Database.ExecuteSqlRawAsync("DROP TRIGGER trg_b22b_answer");
    }

    [Fact]
    public async Task A_share_link_vote_is_still_recorded_with_its_answer_and_counted_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b22b17b", "b22b17b@example.test");
        var seed = await SeedPollAsync(testDb, agentId);
        var code = PollShareLinks.NewCode();
        await using (var setup = testDb.CreateContext())
            await setup.PollSurveys.Where(s => s.Id == seed.SurveyId).ExecuteUpdateAsync(u => u.SetProperty(s => s.ShareCode, code));

        await using (var db = testDb.CreateContext())
        {
            var visitor = Lock583.Prepare(new PollVoteController(db));
            var incomplete = await visitor.Open(code, new SharedPollVote());
            Assert.Equal($"/Poll/Open/{code}?v=incomplete", Assert.IsType<LocalRedirectResult>(incomplete).Url);
            var vote = new SharedPollVote { Answers = new List<PollAnswerInput> { new() { QuestionId = seed.QuestionId, OptionId = seed.OptionId } } };
            Assert.Equal($"/Poll/Open/{code}?v=thanks", Assert.IsType<LocalRedirectResult>(await Lock583.Prepare(new PollVoteController(db)).Open(code, vote)).Url);
        }

        await using var check = testDb.CreateContext();
        var recipient = await check.PollRecipients.AsNoTracking().SingleAsync(r => r.PollSurveyId == seed.SurveyId);
        Assert.Equal(PollRecipientStatus.Responded, recipient.Status);
        Assert.Equal(PollRecipientSource.Website, recipient.Source);
        Assert.Equal(seed.OptionId, (await check.PollAnswers.AsNoTracking().SingleAsync(a => a.PollRecipientId == recipient.Id)).PollOptionId);
        // The incomplete try added nothing to the count.
        Assert.Equal(1, await check.PollSurveys.AsNoTracking().Where(s => s.Id == seed.SurveyId).Select(s => s.TotalResponded).SingleAsync());
    }

    // ---------------------------------------------------------------- W06-10

    [Fact]
    public async Task A_client_who_unsubscribes_while_a_poll_is_going_out_is_not_mailed_later_in_the_same_pass()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b22b610", "b22b610@example.test");
        var seed = await SeedPollAsync(testDb, agentId);
        int sendId;
        await using (var setup = testDb.CreateContext())
        {
            setup.Clients.AddRange(
                new Client { AgentUserId = agentId, FirstName = "Ava", LastName = "First", Email = "ava.first@example.com", IsNewsletterSubscribed = true },
                new Client { AgentUserId = agentId, FirstName = "Ben", LastName = "Second", Email = "ben.second@example.com", IsNewsletterSubscribed = true });
            var send = new PollSend
            {
                PollSurveyId = seed.SurveyId, AgentUserId = agentId, AudienceType = NewsLetterAudienceType.AllSubscribers,
                Status = PollSendStatus.Scheduled, ScheduledAt = DateTime.UtcNow.AddMinutes(-1)
            };
            setup.PollSends.Add(send);
            await setup.SaveChangesAsync();
            sendId = send.Id;
        }

        // The first email goes out; meanwhile the other client presses Unsubscribe (another request, another context).
        var email = new UnsubscribeOthersOnFirstSend(async firstTo =>
        {
            await using var other = testDb.CreateContext();
            await other.Clients.Where(c => c.AgentUserId == agentId && c.Email != firstTo)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(c => c.EmailOptOutAt, DateTime.UtcNow)
                    .SetProperty(c => c.IsNewsletterSubscribed, false));
        });

        await using (var db = testDb.CreateContext())
        {
            var consent = new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
            await new PollDispatcher(db, email, consent, Lock583.Config, NullLogger<PollDispatcher>.Instance).DispatchSendAsync(sendId);
        }

        Assert.Single(email.To);
        await using var check = testDb.CreateContext();
        var rows = await check.PollRecipients.AsNoTracking().Where(r => r.PollSendId == sendId).ToListAsync();
        Assert.Equal(2, rows.Count);
        var skipped = Assert.Single(rows, r => r.Email != email.To[0]);
        Assert.Equal(PollRecipientStatus.Failed, skipped.Status);
        Assert.Equal("Recipient has unsubscribed from these emails.", skipped.FailureReason);
        Assert.Null(skipped.SentAt);
    }

    // ---------------------------------------------------------------- W03-29, W03-25 (testimonial submit)

    [Fact]
    public async Task A_testimonial_longer_than_the_box_allows_comes_back_with_its_text_and_is_not_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b22b29", "b22b29@example.test");
        var token = await SeedTestimonialRequestAsync(testDb, agentId);
        var tooLong = new string('a', TestimonialRequestController.BodyMaxLength + 1);

        await using (var db = testDb.CreateContext())
        {
            var page = Lock583.Prepare(new TestimonialRequestController(db));
            var result = await page.Submit(token, tooLong, consentGiven: true);
            var view = Assert.IsType<ViewResult>(result);
            Assert.Equal("Show", view.ViewName);
            Assert.Equal(TestimonialRequestController.TooLongMessage, (string?)page.ViewData["Error"]);
            Assert.Equal(tooLong, (string?)page.ViewData["Body"]);
        }

        await using var check = testDb.CreateContext();
        Assert.Equal(string.Empty, await check.TestimonialSubmissions.AsNoTracking().Where(t => t.RequestToken == token).Select(t => t.Body).SingleAsync());
    }

    [Fact]
    public async Task A_testimonial_at_the_limit_with_line_breaks_counted_once_is_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b22b29b", "b22b29b@example.test");
        var token = await SeedTestimonialRequestAsync(testDb, agentId);
        // 3,999 letters and one line break: 4,000 as the browser counts it, 4,001 as posted (\r\n).
        var body = new string('a', 2000) + "\r\n" + new string('b', 1999);

        await using (var db = testDb.CreateContext())
            Assert.IsType<RedirectToActionResult>(await Lock583.Prepare(new TestimonialRequestController(db)).Submit(token, body, consentGiven: true));

        await using var check = testDb.CreateContext();
        Assert.Equal(body, await check.TestimonialSubmissions.AsNoTracking().Where(t => t.RequestToken == token).Select(t => t.Body).SingleAsync());
    }

    [Fact]
    public async Task A_testimonial_needs_consent_is_saved_once_and_an_unknown_token_is_not_found()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b22b25", "b22b25@example.test");
        var token = await SeedTestimonialRequestAsync(testDb, agentId);

        await using (var db = testDb.CreateContext())
        {
            Assert.IsType<RedirectToActionResult>(await Lock583.Prepare(new TestimonialRequestController(db)).Submit(token, "Great help with our renewal.", consentGiven: false));
            Assert.Equal(string.Empty, await db.TestimonialSubmissions.AsNoTracking().Where(t => t.RequestToken == token).Select(t => t.Body).SingleAsync());

            Assert.IsType<RedirectToActionResult>(await Lock583.Prepare(new TestimonialRequestController(db)).Submit(token, "  Great help with our renewal.  ", consentGiven: true));
        }
        await using (var db = testDb.CreateContext())
        {
            // A second post through the same link changes nothing.
            Assert.IsType<RedirectToActionResult>(await Lock583.Prepare(new TestimonialRequestController(db)).Submit(token, "Something else entirely.", consentGiven: true));
            Assert.IsType<NotFoundResult>(await Lock583.Prepare(new TestimonialRequestController(db)).Submit("no-such-token", "Words.", consentGiven: true));
        }

        await using var check = testDb.CreateContext();
        var saved = await check.TestimonialSubmissions.AsNoTracking().SingleAsync(t => t.RequestToken == token);
        Assert.Equal("Great help with our renewal.", saved.Body);
        Assert.Equal(TestimonialStatus.Pending, saved.Status);
    }

    // Needs the coordinator's hand-over edits to IPRODbContext and StartupSchemaRepair (handover_B.md, W03-29).
    [Fact]
    public void The_testimonial_token_the_public_page_looks_up_is_indexed()
    {
        using var db = new IPRODbContext(new DbContextOptionsBuilder<IPRODbContext>()
            .UseMySql("Server=localhost;Database=none", new MySqlServerVersion(new Version(8, 0, 44))).Options);
        var entity = db.Model.FindEntityType(typeof(TestimonialSubmission))!;
        Assert.Contains(entity.GetIndexes(), i => i.Properties.Count == 1 && i.Properties[0].Name == nameof(TestimonialSubmission.RequestToken));
        Assert.Equal(80, entity.FindProperty(nameof(TestimonialSubmission.RequestToken))!.GetMaxLength());

        var repair = Lock583.Read(@"src\IPRO.DataAccess\StartupSchemaRepair.cs");
        Assert.Contains("ADD INDEX `IX_TestimonialSubmissions_RequestToken` (`RequestToken`)", repair);
    }

    // ---------------------------------------------------------------- W03-25 (emailed vote)

    [Fact]
    public async Task An_emailed_vote_with_an_option_from_another_question_is_refused_and_nothing_is_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b22b25b", "b22b25b@example.test");
        var mine = await SeedPollAsync(testDb, agentId);
        var other = await SeedPollAsync(testDb, agentId);
        var token = Guid.NewGuid().ToString("N");
        await using (var setup = testDb.CreateContext())
        {
            await setup.PollSurveys.Where(s => s.Id == mine.SurveyId).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, PollSurveyStatus.Sent));
            setup.PollRecipients.Add(new PollRecipient
            {
                PollSurveyId = mine.SurveyId, Source = PollRecipientSource.Email, Email = "voter.b22@example.com", RecipientName = "Val Voter",
                Status = PollRecipientStatus.Sent, SentAt = DateTime.UtcNow.AddHours(-1), VoteToken = token
            });
            await setup.SaveChangesAsync();
        }

        await using (var db = testDb.CreateContext())
        {
            var voter = Lock583.Prepare(new PollVoteController(db));
            await voter.Vote(new PollVoteSubmissionViewModel
            {
                Token = token,
                Answers = new List<PollAnswerInput> { new() { QuestionId = mine.QuestionId, OptionId = other.OptionId } }
            });
            Assert.Equal("form", (string?)voter.ViewData["State"]);
            Assert.Equal("Please answer every question before submitting.", (string?)voter.ViewData["Error"]);

            var unknown = Lock583.Prepare(new PollVoteController(db));
            await unknown.Vote(new PollVoteSubmissionViewModel { Token = "not-a-token", Answers = new List<PollAnswerInput>() });
            Assert.Equal("invalid", (string?)unknown.ViewData["State"]);
        }

        await using var check = testDb.CreateContext();
        var recipient = await check.PollRecipients.AsNoTracking().SingleAsync(r => r.VoteToken == token);
        Assert.Equal(PollRecipientStatus.Sent, recipient.Status);
        Assert.False(await check.PollAnswers.AsNoTracking().AnyAsync(a => a.PollRecipientId == recipient.Id));
        Assert.Equal(0, await check.PollSurveys.AsNoTracking().Where(s => s.Id == mine.SurveyId).Select(s => s.TotalResponded).SingleAsync());
    }

    // ---------------------------------------------------------------- W03-25 (portal preferences)

    [Fact]
    public async Task Portal_preferences_resubscribe_and_cancel_act_on_the_signed_in_client_only()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b22b25c", "b22b25c@example.test");
        int meId, otherId, myEnrollmentId, theirEnrollmentId;
        await using (var setup = testDb.CreateContext())
        {
            var me = new Client
            {
                AgentUserId = agentId, FirstName = "Cam", LastName = "Portal", Email = "cam.portal@example.com",
                IsNewsletterSubscribed = false, EmailOptOutAt = DateTime.UtcNow.AddDays(-3), EmailOptOutSource = "preferences"
            };
            var other = new Client
            {
                AgentUserId = agentId, FirstName = "Dee", LastName = "Other", Email = "dee.other@example.com",
                IsNewsletterSubscribed = false, EmailOptOutAt = DateTime.UtcNow.AddDays(-3), EmailOptOutSource = "preferences"
            };
            setup.Clients.AddRange(me, other);
            var campaign = new DripCampaign { AgentUserId = agentId, Name = "Welcome series", IsActive = true };
            setup.Add(campaign);
            await setup.SaveChangesAsync();
            var mine = new DripCampaignEnrollment
            {
                AgentUserId = agentId, DripCampaignId = campaign.Id, ClientId = me.Id, NextStepIndex = 0,
                NextSendAt = DateTime.UtcNow.AddDays(1), UnsubscribeToken = Guid.NewGuid().ToString("N")
            };
            var theirs = new DripCampaignEnrollment
            {
                AgentUserId = agentId, DripCampaignId = campaign.Id, ClientId = other.Id, NextStepIndex = 0,
                NextSendAt = DateTime.UtcNow.AddDays(1), UnsubscribeToken = Guid.NewGuid().ToString("N")
            };
            setup.AddRange(mine, theirs);
            await setup.SaveChangesAsync();
            (meId, otherId, myEnrollmentId, theirEnrollmentId) = (me.Id, other.Id, mine.Id, theirs.Id);
        }

        await using (var db = testDb.CreateContext())
        {
            // Ticking the newsletter box again lifts the client's own unsubscribe, not only the newsletter flag.
            Assert.IsType<RedirectToActionResult>(await Preferences(db, meId).ToggleNewsletter(subscribed: true));
            // Another client's enrolment id is not this client's to cancel; their own is.
            Assert.IsType<RedirectToActionResult>(await Preferences(db, meId).CancelEnrollment(theirEnrollmentId));
            Assert.IsType<RedirectToActionResult>(await Preferences(db, meId).CancelEnrollment(myEnrollmentId));
        }

        await using var check = testDb.CreateContext();
        var meNow = await check.Clients.AsNoTracking().SingleAsync(c => c.Id == meId);
        Assert.True(meNow.IsNewsletterSubscribed);
        Assert.Null(meNow.EmailOptOutAt);
        var otherNow = await check.Clients.AsNoTracking().SingleAsync(c => c.Id == otherId);
        Assert.False(otherNow.IsNewsletterSubscribed);
        Assert.NotNull(otherNow.EmailOptOutAt);
        Assert.Equal(DripCampaignEnrollmentStatus.Cancelled, (await check.DripCampaignEnrollments.AsNoTracking().SingleAsync(e => e.Id == myEnrollmentId)).Status);
        Assert.Equal(DripCampaignEnrollmentStatus.Active, (await check.DripCampaignEnrollments.AsNoTracking().SingleAsync(e => e.Id == theirEnrollmentId)).Status);
    }

    // ---------------------------------------------------------------- W03-24, W03-26, W12-06, W03-20: already fixed

    [Fact]
    public void The_findings_found_already_fixed_stay_fixed()
    {
        // W03-24 (fixed by D02-06): a right password with an older hash signs in.
        Assert.Contains("_hasher.VerifyHashedPassword(c, c.PortalPasswordHash!, password) != PasswordVerificationResult.Failed",
            Lock583.Read(@"src\IPRO.Web\Controllers\ClientPortalAccountController.cs"));
        // W03-26 (fixed by W10-06, then by W10-18 in batch 27): the sign-in page's script is iPro's own copy, served
        // from this site (Batch27LibraryTests pins its bytes), so no other site can change what it runs.
        Assert.Contains("<script src=\"@IPRO.Utility.LocalLibraries.BootstrapJs\"></script>", Lock583.Read(@"src\IPRO.Web\Views\ClientPortalAccount\Login.cshtml"));
        // W03-20 (fixed by W03-01): the hour's notice is one claim on the adviser's account, not a count after saving.
        Assert.Contains("AdviserSendAllowances.TryTakeAsync(db, adviserId, AdviserSendAllowances.ClientPortalNotice,",
            Lock583.Read(@"src\IPRO.Web\Infrastructure\ClientPortalActivity.cs"));
        // W12-06 (fixed by W03-10): the vote block's floor is PollAnonymityFloor's, which counts emailed answers.
        Assert.Contains("PollAnonymityFloor.AllowsAsync(db, survey, showAnonymousAtOnce: true)", Lock583.Read(@"src\IPRO.Web\Infrastructure\PollVoteBuilder.cs"));
    }

    // ---------------------------------------------------------------- harness

    private sealed record SeededPoll(int SurveyId, int QuestionId, int OptionId);

    // A draft poll with one question and two options, as the builder leaves it.
    private static async Task<SeededPoll> SeedPollAsync(TestDatabase testDb, int agentId)
    {
        await using var db = testDb.CreateContext();
        var survey = new PollSurvey { AgentUserId = agentId, Title = "Best month for a review?", Subject = "Quick question", IntroText = "A quick one.", Status = PollSurveyStatus.Draft };
        db.Add(survey);
        await db.SaveChangesAsync();
        var question = new PollQuestion { PollSurveyId = survey.Id, Text = "Which month suits you?", SortOrder = 0 };
        db.Add(question);
        await db.SaveChangesAsync();
        var option = new PollOption { PollQuestionId = question.Id, Text = "March", SortOrder = 0 };
        db.Add(option);
        db.Add(new PollOption { PollQuestionId = question.Id, Text = "April", SortOrder = 1 });
        await db.SaveChangesAsync();
        return new SeededPoll(survey.Id, question.Id, option.Id);
    }

    private static async Task<string> SeedTestimonialRequestAsync(TestDatabase testDb, int agentId)
    {
        await using var db = testDb.CreateContext();
        var token = Guid.NewGuid().ToString("N");
        db.TestimonialSubmissions.Add(new TestimonialSubmission
        {
            AgentUserId = agentId, FirstName = "Cli", LastName = "Ent", Email = "cli.ent@example.com",
            Body = string.Empty, Status = TestimonialStatus.Pending, RequestToken = token
        });
        await db.SaveChangesAsync();
        return token;
    }

    // The real dispatcher behind the controller, with an email service that records (Batch18PollTests).
    private static PollsController Polls(IPRODbContext db, int agentId)
    {
        var consent = new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var dispatcher = new PollDispatcher(db, new TestEmailRecorder(), consent, Lock583.Config, NullLogger<PollDispatcher>.Instance);
        return Lock583.Prepare(new PollsController(db, new ClientService(new UnitOfWork(db), db), new Lock583.GrantAll(), dispatcher, consent),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
    }

    private static ClientPortalPreferencesController Preferences(IPRODbContext db, int clientId)
    {
        var consent = new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        return Lock583.Prepare(new ClientPortalPreferencesController(db, consent),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, clientId.ToString()), new Claim("AgentUserId", "0")));
    }

    // Records every email and, after the first, runs `afterFirst` with that email's address (another request acting
    // while the send is under way).
    private sealed class UnsubscribeOthersOnFirstSend : IEmailService
    {
        private readonly Func<string, Task> _afterFirst;
        public List<string> To { get; } = new();

        public UnsubscribeOthersOnFirstSend(Func<string, Task> afterFirst) => _afterFirst = afterFirst;

        public async Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            To.Add(toEmail);
            if (To.Count == 1) await _afterFirst(toEmail);
            return EmailSendResult.Sent($"msg-{To.Count}");
        }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);

        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }
}
