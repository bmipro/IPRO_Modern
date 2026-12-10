using System;
using System.Collections.Generic;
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

// 683 (audit 2026-11-26), batch 17 group T: polls, portal appointment requests, and the hour skipped in March.
// W03-11 counters added to by the database; W03-12 a poll that mailed nobody goes back to Draft; W03-13 a cancelled
// part-sent send unwinds its poll; W03-16 and D01-15 a time in the skipped hour is scheduled, not an error page;
// W03-21 only a Pending appointment request is scheduled or declined.
public class Batch17PollTests
{
    // ---------------------------------------------------------------- D01-15, W03-16

    [Fact]
    public void A_time_in_the_hour_skipped_in_March_moves_forward_by_the_gap_and_other_times_are_unchanged()
    {
        const string eastern = "(GMT-05:00) Eastern Time (US & Canada)";
        const string pacific = "(GMT-08:00) Pacific Time (US & Canada)";

        // 2:30 a.m. on 2027-03-14 does not exist in Toronto or Los Angeles: read with the offset before the jump.
        Assert.Equal(new DateTime(2027, 3, 14, 7, 30, 0, DateTimeKind.Utc), AgentLocalTime.ToUtc(new DateTime(2027, 3, 14, 2, 30, 0), eastern));
        Assert.Equal(new DateTime(2027, 3, 14, 10, 30, 0, DateTimeKind.Utc), AgentLocalTime.ToUtc(new DateTime(2027, 3, 14, 2, 30, 0), pacific));
        Assert.Equal(DateTimeKind.Utc, AgentLocalTime.ToUtc(new DateTime(2027, 3, 14, 2, 30, 0), eastern).Kind);
        // The wall clock it lands on is 3:30 a.m. daylight time.
        Assert.Equal(new DateTime(2027, 3, 14, 3, 30, 0), AgentLocalTime.FromUtc(AgentLocalTime.ToUtc(new DateTime(2027, 3, 14, 2, 30, 0), eastern), eastern));

        // Times that exist convert as before.
        Assert.Equal(new DateTime(2027, 3, 14, 6, 59, 0, DateTimeKind.Utc), AgentLocalTime.ToUtc(new DateTime(2027, 3, 14, 1, 59, 0), eastern));
        Assert.Equal(new DateTime(2027, 3, 14, 7, 0, 0, DateTimeKind.Utc), AgentLocalTime.ToUtc(new DateTime(2027, 3, 14, 3, 0, 0), eastern));
        Assert.Equal(new DateTime(2027, 1, 10, 14, 0, 0, DateTimeKind.Utc), AgentLocalTime.ToUtc(new DateTime(2027, 1, 10, 9, 0, 0), eastern));
        Assert.Equal(new DateTime(2027, 7, 10, 13, 0, 0, DateTimeKind.Utc), AgentLocalTime.ToUtc(new DateTime(2027, 7, 10, 9, 0, 0), eastern));
        // The portal's own wrapper gives the same answer.
        Assert.Equal(AgentLocalTime.ToUtc(new DateTime(2027, 3, 14, 2, 30, 0), eastern), AgentTimeZoneHelper.ToUtc(new DateTime(2027, 3, 14, 2, 30, 0), eastern));
    }

    [Fact]
    public async Task A_poll_scheduled_in_the_hour_skipped_in_March_is_scheduled_and_says_the_time_it_moved_to()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t1716", "t1716@example.test");   // no zone saved: Eastern
        await using var db = testDb.CreateContext();
        var survey = new PollSurvey { AgentUserId = agentId, Title = "Spring check-in", Subject = "One question" };
        db.Add(survey);
        await db.SaveChangesAsync();
        db.Add(new PollQuestion { PollSurveyId = survey.Id, Text = "Shall we meet in April?", SortOrder = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = Polls(db, agentId, new TestEmailRecorder());
        var result = await controller.Send(new PollSendViewModel
        {
            PollSurveyId = survey.Id, SendNow = false, ScheduledAt = new DateTime(2030, 3, 10, 2, 30, 0),
            AudienceType = NewsLetterAudienceType.AllSubscribers
        });

        Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(result).ActionName);
        var send = await db.PollSends.AsNoTracking().SingleAsync(s => s.PollSurveyId == survey.Id);
        Assert.Equal(PollSendStatus.Scheduled, send.Status);
        Assert.Equal(new DateTime(2030, 3, 10, 7, 30, 0), DateTime.SpecifyKind(send.ScheduledAt, DateTimeKind.Unspecified));
        // The banner says the time it was moved to (3:30), not the hour that does not exist.
        var banner = Assert.IsType<string>(controller.TempData["Success"]);
        Assert.StartsWith("Poll send scheduled for", banner);
        Assert.Contains("2030 3:30", banner);
        Assert.DoesNotContain("2:30", banner);
        Assert.EndsWith("Eastern.", banner);
    }

    // ---------------------------------------------------------------- W03-11

    [Fact]
    public async Task An_emailed_vote_adds_one_to_the_counters_the_database_holds_not_to_a_stale_read()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t1711", "t1711@example.test");
        var seed = await SeedEmailedPollAsync(testDb, agentId, "t1711");

        await using var db = testDb.CreateContext();
        // This request's context read the poll and the send while they stood at 0...
        await db.PollSurveys.SingleAsync(s => s.Id == seed.SurveyId);
        await db.PollSends.SingleAsync(s => s.Id == seed.SendId);
        // ...and seven other answers were counted meanwhile, by other requests.
        await using (var others = testDb.CreateContext())
        {
            await others.PollSurveys.Where(s => s.Id == seed.SurveyId).ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalResponded, 7));
            await others.PollSends.Where(s => s.Id == seed.SendId).ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalResponded, 7));
        }

        var voter = Lock583.Prepare(new PollVoteController(db));
        var result = await voter.Vote(new PollVoteSubmissionViewModel
        {
            Token = seed.Token,
            Answers = new List<PollAnswerInput> { new() { QuestionId = seed.QuestionId, OptionId = seed.OptionId } }
        });

        Assert.IsType<ViewResult>(result);
        Assert.Equal("submitted", (string?)voter.ViewData["State"]);
        await using var check = testDb.CreateContext();
        Assert.Equal(8, await check.PollSurveys.AsNoTracking().Where(s => s.Id == seed.SurveyId).Select(s => s.TotalResponded).SingleAsync());
        Assert.Equal(8, await check.PollSends.AsNoTracking().Where(s => s.Id == seed.SendId).Select(s => s.TotalResponded).SingleAsync());
        var recipient = await check.PollRecipients.AsNoTracking().SingleAsync(r => r.VoteToken == seed.Token);
        Assert.Equal(PollRecipientStatus.Responded, recipient.Status);
        Assert.NotNull(recipient.RespondedAt);
        Assert.Equal(1, await check.PollAnswers.AsNoTracking().CountAsync(a => a.PollRecipientId == recipient.Id));
    }

    [Fact]
    public async Task A_second_press_of_Submit_is_told_it_has_voted_and_is_not_counted_again()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t1711b", "t1711b@example.test");
        var seed = await SeedEmailedPollAsync(testDb, agentId, "t1711b");

        await using var db = testDb.CreateContext();
        // The second request read the recipient before the first one's vote was saved.
        await db.PollRecipients.SingleAsync(r => r.VoteToken == seed.Token);
        await using (var first = testDb.CreateContext())
        {
            var firstVoter = Lock583.Prepare(new PollVoteController(first));
            await firstVoter.Vote(new PollVoteSubmissionViewModel
            {
                Token = seed.Token,
                Answers = new List<PollAnswerInput> { new() { QuestionId = seed.QuestionId, OptionId = seed.OptionId } }
            });
            Assert.Equal("submitted", (string?)firstVoter.ViewData["State"]);
        }

        var secondVoter = Lock583.Prepare(new PollVoteController(db));
        await secondVoter.Vote(new PollVoteSubmissionViewModel
        {
            Token = seed.Token,
            Answers = new List<PollAnswerInput> { new() { QuestionId = seed.QuestionId, OptionId = seed.OptionId } }
        });

        Assert.Equal("already-voted", (string?)secondVoter.ViewData["State"]);
        await using var check = testDb.CreateContext();
        Assert.Equal(1, await check.PollSurveys.AsNoTracking().Where(s => s.Id == seed.SurveyId).Select(s => s.TotalResponded).SingleAsync());
        Assert.Equal(1, await check.PollSends.AsNoTracking().Where(s => s.Id == seed.SendId).Select(s => s.TotalResponded).SingleAsync());
        var recipientId = await check.PollRecipients.AsNoTracking().Where(r => r.VoteToken == seed.Token).Select(r => r.Id).SingleAsync();
        Assert.Equal(1, await check.PollAnswers.AsNoTracking().CountAsync(a => a.PollRecipientId == recipientId));
    }

    [Fact]
    public async Task A_share_link_vote_adds_one_to_the_count_the_database_holds()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t1711c", "t1711c@example.test");
        var code = PollShareLinks.NewCode();
        int surveyId, questionId, optionId;
        await using (var setup = testDb.CreateContext())
        {
            var survey = new PollSurvey { AgentUserId = agentId, Title = "Best month for a review?", Subject = "Quick question", ShareCode = code };
            setup.Add(survey);
            await setup.SaveChangesAsync();
            var question = new PollQuestion { PollSurveyId = survey.Id, Text = "Best month for a review?", SortOrder = 1 };
            setup.Add(question);
            await setup.SaveChangesAsync();
            var option = new PollOption { PollQuestionId = question.Id, Text = "March", SortOrder = 1 };
            setup.Add(option);
            await setup.SaveChangesAsync();
            (surveyId, questionId, optionId) = (survey.Id, question.Id, option.Id);
        }

        await using var db = testDb.CreateContext();
        await db.PollSurveys.SingleAsync(s => s.Id == surveyId);   // read at 0 by this request
        await using (var others = testDb.CreateContext())
        {
            await others.PollSurveys.Where(s => s.Id == surveyId).ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalResponded, 7));
        }

        var visitor = Lock583.Prepare(new PollVoteController(db));
        var vote = new SharedPollVote { Answers = new List<PollAnswerInput> { new() { QuestionId = questionId, OptionId = optionId } } };
        Assert.Equal($"/Poll/Open/{code}?v=thanks", Assert.IsType<LocalRedirectResult>(await visitor.Open(code, vote)).Url);

        await using var check = testDb.CreateContext();
        Assert.Equal(8, await check.PollSurveys.AsNoTracking().Where(s => s.Id == surveyId).Select(s => s.TotalResponded).SingleAsync());
    }

    // ---------------------------------------------------------------- W03-12

    [Fact]
    public async Task A_poll_that_mailed_nobody_goes_back_to_Draft_and_the_adviser_is_told()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t1712", "t1712@example.test");
        await using var db = testDb.CreateContext();
        // The only client in the audience has unsubscribed.
        var gone = new Client { AgentUserId = agentId, FirstName = "Una", LastName = "Subscribed", Email = "una-t1712@example.test", IsNewsletterSubscribed = true, EmailOptOutAt = DateTime.UtcNow.AddDays(-10) };
        var survey = new PollSurvey { AgentUserId = agentId, Title = "Year-end check", Subject = "One question" };
        db.AddRange(gone, survey);
        await db.SaveChangesAsync();
        db.Add(new PollQuestion { PollSurveyId = survey.Id, Text = "Shall we meet in January?", SortOrder = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var email = new TestEmailRecorder();
        var controller = Polls(db, agentId, email);
        await controller.Send(new PollSendViewModel { PollSurveyId = survey.Id, SendNow = true, AudienceType = NewsLetterAudienceType.IndividualClient, ClientId = gone.Id });

        Assert.Empty(email.Sent);
        Assert.StartsWith("Nobody was emailed", controller.TempData["Error"] as string);
        Assert.Equal(PollSendStatus.Failed, (await db.PollSends.AsNoTracking().SingleAsync(s => s.PollSurveyId == survey.Id)).Status);
        var after = await db.PollSurveys.AsNoTracking().SingleAsync(p => p.Id == survey.Id);
        Assert.Equal(PollSurveyStatus.Draft, after.Status);
        Assert.Null(after.SentAt);

        // Still a draft: it can be edited and sent again, no duplicate needed.
        db.ChangeTracker.Clear();
        Assert.IsType<ViewResult>(await Polls(db, agentId, email).Edit(survey.Id));
    }

    // ---------------------------------------------------------------- W03-13

    [Fact]
    public async Task Cancelling_a_part_sent_send_puts_its_poll_back_to_Sent_with_its_totals()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t1713", "t1713@example.test");
        await using var db = testDb.CreateContext();
        // A send paused by the provider's limit: back to Scheduled, two of three mailed, the poll left Sending.
        var survey = new PollSurvey { AgentUserId = agentId, Title = "Pickleball?", Subject = "Pickleball?", Status = PollSurveyStatus.Sending };
        db.Add(survey);
        await db.SaveChangesAsync();
        var send = new PollSend { PollSurveyId = survey.Id, AgentUserId = agentId, Status = PollSendStatus.Scheduled, ScheduledAt = DateTime.UtcNow.AddMinutes(-20), TotalRecipients = 3, TotalSent = 2 };
        db.Add(send);
        await db.SaveChangesAsync();
        var mailedAt = DateTime.UtcNow.AddMinutes(-15);
        db.AddRange(
            new PollRecipient { PollSurveyId = survey.Id, PollSendId = send.Id, Email = "a-t1713@example.test", Status = PollRecipientStatus.Sent, SentAt = mailedAt, VoteToken = Guid.NewGuid().ToString("N") },
            new PollRecipient { PollSurveyId = survey.Id, PollSendId = send.Id, Email = "b-t1713@example.test", Status = PollRecipientStatus.Responded, SentAt = mailedAt, RespondedAt = DateTime.UtcNow, VoteToken = Guid.NewGuid().ToString("N") },
            new PollRecipient { PollSurveyId = survey.Id, PollSendId = send.Id, Email = "c-t1713@example.test", Status = PollRecipientStatus.Queued, VoteToken = Guid.NewGuid().ToString("N") });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = Polls(db, agentId, new TestEmailRecorder());
        await controller.CancelSend(send.Id, survey.Id);

        Assert.Equal("Scheduled poll send cancelled.", controller.TempData["Success"]);
        Assert.Equal(PollSendStatus.Cancelled, (await db.PollSends.AsNoTracking().SingleAsync(s => s.Id == send.Id)).Status);
        var after = await db.PollSurveys.AsNoTracking().SingleAsync(p => p.Id == survey.Id);
        Assert.Equal(PollSurveyStatus.Sent, after.Status);
        Assert.Equal(2, after.TotalSent);
        Assert.Equal(3, after.TotalRecipients);
        // Batch 17 review: the client the paused send never mailed is marked not sent, so a later send of the poll
        // reaches them instead of counting them as already sent.
        Assert.Equal(1, after.TotalFailed);
        var unmailed = await db.PollRecipients.AsNoTracking().SingleAsync(r => r.Email == "c-t1713@example.test");
        Assert.Equal(PollRecipientStatus.Failed, unmailed.Status);
        Assert.Equal("Not sent: the send was cancelled", unmailed.FailureReason);
        var had = await PollAudience.AlreadySentAsync(db, survey.Id);
        Assert.DoesNotContain("c-t1713@example.test", had.Emails);
        Assert.NotNull(after.SentAt);
    }

    [Fact]
    public async Task Cancelling_a_send_that_mailed_nobody_puts_a_Sending_poll_back_to_Draft()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t1713b", "t1713b@example.test");
        await using var db = testDb.CreateContext();
        var survey = new PollSurvey { AgentUserId = agentId, Title = "Pickleball?", Subject = "Pickleball?", Status = PollSurveyStatus.Sending };
        db.Add(survey);
        await db.SaveChangesAsync();
        // An earlier send that Failed is not "under way" and does not keep the poll locked.
        var failed = new PollSend { PollSurveyId = survey.Id, AgentUserId = agentId, Status = PollSendStatus.Failed, ScheduledAt = DateTime.UtcNow.AddDays(-1) };
        var paused = new PollSend { PollSurveyId = survey.Id, AgentUserId = agentId, Status = PollSendStatus.Scheduled, ScheduledAt = DateTime.UtcNow.AddMinutes(-5), TotalRecipients = 1 };
        db.AddRange(failed, paused);
        await db.SaveChangesAsync();
        db.Add(new PollRecipient { PollSurveyId = survey.Id, PollSendId = paused.Id, Email = "q-t1713b@example.test", Status = PollRecipientStatus.Queued, VoteToken = Guid.NewGuid().ToString("N") });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Polls(db, agentId, new TestEmailRecorder()).CancelSend(paused.Id, survey.Id);

        var after = await db.PollSurveys.AsNoTracking().SingleAsync(p => p.Id == survey.Id);
        Assert.Equal(PollSurveyStatus.Draft, after.Status);
        Assert.Equal(0, after.TotalSent);
        Assert.Null(after.SentAt);
    }

    // ---------------------------------------------------------------- W03-21

    [Fact]
    public async Task Schedule_pressed_twice_makes_one_follow_up_and_one_email()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t1721", "t1721@example.test");
        var (clientId, requestId) = await SeedRequestAsync(testDb, agentId, "t1721");
        var email = new TestEmailRecorder();
        var when = new DateTime(2027, 1, 12, 10, 0, 0);

        await using var db = testDb.CreateContext();
        // The second press's request read the row while it was still Pending.
        await db.PortalAppointmentRequests.Include(r => r.Client).SingleAsync(r => r.Id == requestId);
        await using (var firstDb = testDb.CreateContext())
        {
            var first = Requests(firstDb, agentId, email);
            await first.Schedule(requestId, when);
            Assert.Equal("Appointment scheduled.", first.TempData["Success"]);
        }

        var second = Requests(db, agentId, email);
        Assert.IsType<RedirectToActionResult>(await second.Schedule(requestId, when));

        Assert.Equal(PortalRequestsController.AlreadyAnswered, second.TempData["Error"]);
        Assert.Single(email.Sent);
        await using var check = testDb.CreateContext();
        var followUp = await check.ClientFollowUps.AsNoTracking().SingleAsync(f => f.ClientId == clientId);
        var request = await check.PortalAppointmentRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        Assert.Equal(PortalAppointmentRequestStatus.Scheduled, request.Status);
        Assert.Equal(followUp.Id, request.ClientFollowUpId);
        Assert.Equal(when, request.ScheduledAt!.Value);
    }

    [Fact]
    public async Task Decline_from_a_stale_tab_leaves_a_scheduled_appointment_alone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t1721b", "t1721b@example.test");
        var (clientId, requestId) = await SeedRequestAsync(testDb, agentId, "t1721b");
        var email = new TestEmailRecorder();

        await using (var firstDb = testDb.CreateContext())
        {
            await Requests(firstDb, agentId, email).Schedule(requestId, new DateTime(2027, 1, 12, 10, 0, 0));
        }

        await using var db = testDb.CreateContext();
        var stale = Requests(db, agentId, email);
        Assert.IsType<RedirectToActionResult>(await stale.Decline(requestId));

        Assert.Equal(PortalRequestsController.AlreadyAnswered, stale.TempData["Error"]);
        Assert.Single(email.Sent);   // the confirmation only, no refusal after it
        await using var check = testDb.CreateContext();
        Assert.Equal(PortalAppointmentRequestStatus.Scheduled, (await check.PortalAppointmentRequests.AsNoTracking().SingleAsync(r => r.Id == requestId)).Status);
        Assert.Equal(1, await check.ClientFollowUps.AsNoTracking().CountAsync(f => f.ClientId == clientId));

        // A Pending request is still declined as before.
        var (_, pendingId) = await SeedRequestAsync(testDb, agentId, "t1721c");
        await using var fresh = testDb.CreateContext();
        var decline = Requests(fresh, agentId, email);
        await decline.Decline(pendingId);
        Assert.Equal("Request declined.", decline.TempData["Success"]);
        Assert.Equal(PortalAppointmentRequestStatus.Declined, (await check.PortalAppointmentRequests.AsNoTracking().SingleAsync(r => r.Id == pendingId)).Status);
    }

    // ---------------------------------------------------------------- harness

    private sealed record EmailedPoll(int SurveyId, int SendId, int QuestionId, int OptionId, string Token);

    private static async Task<EmailedPoll> SeedEmailedPollAsync(TestDatabase testDb, int agentId, string tag)
    {
        await using var db = testDb.CreateContext();
        var survey = new PollSurvey { AgentUserId = agentId, Title = "When was pickleball invented?", Subject = "Do you have the answer", Status = PollSurveyStatus.Sent, SentAt = DateTime.UtcNow.AddHours(-1) };
        db.Add(survey);
        await db.SaveChangesAsync();
        var question = new PollQuestion { PollSurveyId = survey.Id, Text = "When was pickleball invented?", SortOrder = 1 };
        db.Add(question);
        var send = new PollSend { PollSurveyId = survey.Id, AgentUserId = agentId, Status = PollSendStatus.Sent, ScheduledAt = DateTime.UtcNow.AddHours(-1), SentAt = DateTime.UtcNow.AddHours(-1), TotalRecipients = 1, TotalSent = 1 };
        db.Add(send);
        await db.SaveChangesAsync();
        var option = new PollOption { PollQuestionId = question.Id, Text = "1965", SortOrder = 1 };
        db.Add(option);
        var token = Guid.NewGuid().ToString("N");
        db.Add(new PollRecipient
        {
            PollSurveyId = survey.Id, PollSendId = send.Id, Email = $"voter-{tag}@example.test", RecipientName = "Val Voter",
            Status = PollRecipientStatus.Sent, SentAt = DateTime.UtcNow.AddHours(-1), VoteToken = token
        });
        await db.SaveChangesAsync();
        return new EmailedPoll(survey.Id, send.Id, question.Id, option.Id, token);
    }

    private static async Task<(int ClientId, int RequestId)> SeedRequestAsync(TestDatabase testDb, int agentId, string tag)
    {
        await using var db = testDb.CreateContext();
        var client = new Client { AgentUserId = agentId, FirstName = "Rae", LastName = "Request", Email = $"rae-{tag}@example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var request = new PortalAppointmentRequest { ClientId = client.Id, Notes = "About my RRSP", PreferredDate = new DateTime(2027, 1, 12) };
        db.PortalAppointmentRequests.Add(request);
        await db.SaveChangesAsync();
        return (client.Id, request.Id);
    }

    // The real dispatcher behind the controller, with an email service that records (PollMorePeople685Tests).
    private static PollsController Polls(IPRODbContext db, int agentId, TestEmailRecorder email)
    {
        var consent = new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var dispatcher = new PollDispatcher(db, email, consent, Lock583.Config, NullLogger<PollDispatcher>.Instance);
        return Lock583.Prepare(new PollsController(db, new ClientService(new UnitOfWork(db), db), new Lock583.GrantAll(), dispatcher, consent),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
    }

    private static PortalRequestsController Requests(IPRODbContext db, int agentId, TestEmailRecorder email) =>
        Lock583.Prepare(new PortalRequestsController(db, email, new Lock583.GrantAll(), Lock583.Config),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
}
