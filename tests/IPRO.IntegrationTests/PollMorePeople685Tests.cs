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
using IPRO.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 685, part A (the owner, 2026-11-28): a poll that went to one client was locked for good ("that was not a poll, it
// was a question"). A sent poll can be sent to more people; nobody gets it twice; the answers add up in one poll.
public class PollMorePeople685Tests
{
    [Fact]
    public async Task A_sent_poll_goes_to_more_people_and_nobody_gets_it_twice()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "p685", "p685@example.test");
        await using var db = testDb.CreateContext();
        var ava = new Client { AgentUserId = agentId, FirstName = "Ava", LastName = "First", Email = "ava-685@example.test", IsNewsletterSubscribed = true };
        var ben = new Client { AgentUserId = agentId, FirstName = "Ben", LastName = "Second", Email = "ben-685@example.test", IsNewsletterSubscribed = true };
        var cyd = new Client { AgentUserId = agentId, FirstName = "Cyd", LastName = "Third", Email = "cyd-685@example.test", IsNewsletterSubscribed = true };
        // Eve has unsubscribed: she is never sent the poll, and she is not counted as someone new to send it to.
        var eve = new Client { AgentUserId = agentId, FirstName = "Eve", LastName = "Out", Email = "eve-685@example.test", IsNewsletterSubscribed = true, EmailOptOutAt = DateTime.UtcNow.AddDays(-30) };
        var survey = new PollSurvey { AgentUserId = agentId, Title = "When was pickleball invented?", Subject = "Do you have the answer", IntroText = "A quick one." };
        db.AddRange(ava, ben, cyd, eve, survey);
        await db.SaveChangesAsync();
        var question = new PollQuestion { PollSurveyId = survey.Id, Text = "When was pickleball invented?", SortOrder = 1 };
        db.Add(question);
        await db.SaveChangesAsync();
        db.AddRange(new PollOption { PollQuestionId = question.Id, Text = "1955", SortOrder = 1 }, new PollOption { PollQuestionId = question.Id, Text = "1965", SortOrder = 2 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var email = new TestEmailRecorder();
        List<string> SentTo() => email.Sent.Select(m => m.To).OrderBy(a => a).ToList();
        Task<PollSurvey> PollAsync() => db.PollSurveys.AsNoTracking().SingleAsync(p => p.Id == survey.Id);
        PollSendViewModel Now(NewsLetterAudienceType audience, int? clientId = null) =>
            new() { PollSurveyId = survey.Id, SendNow = true, AudienceType = audience, ClientId = clientId };

        // The owner's poll: sent to one individual client, who answers.
        var first = Polls(db, agentId, email);
        Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(await first.Send(Now(NewsLetterAudienceType.IndividualClient, ava.Id))).ActionName);
        Assert.Equal(new[] { "ava-685@example.test" }, SentTo());
        Assert.Equal(PollSurveyStatus.Sent, (await PollAsync()).Status);
        await db.PollRecipients.Where(r => r.PollSurveyId == survey.Id).ExecuteUpdateAsync(u => u
            .SetProperty(r => r.Status, PollRecipientStatus.Responded).SetProperty(r => r.RespondedAt, DateTime.UtcNow));
        db.ChangeTracker.Clear();

        // The Send page opens for a sent poll and says one person already has it.
        var page = Polls(db, agentId, email);
        Assert.IsType<ViewResult>(await page.Send(survey.Id));
        Assert.Equal(1, page.ViewData["AlreadySent"]);

        // Sent to everyone: the two who have not had it get it; Ava does not get it again.
        db.ChangeTracker.Clear();
        var toAll = Polls(db, agentId, email);
        Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(await toAll.Send(Now(NewsLetterAudienceType.AllSubscribers))).ActionName);
        Assert.Equal("Poll sent to 2 client(s).", toAll.TempData["Success"]);
        Assert.Equal(new[] { "ava-685@example.test", "ben-685@example.test", "cyd-685@example.test" }, SentTo());
        var after = await PollAsync();
        Assert.Equal(PollSurveyStatus.Sent, after.Status);
        Assert.Equal(3, after.TotalRecipients);
        Assert.Equal(3, after.TotalSent);
        // Ava's answer is still there, in the same poll as the new recipients.
        Assert.Equal(1, await db.PollRecipients.AsNoTracking().CountAsync(r => r.PollSurveyId == survey.Id && r.Status == PollRecipientStatus.Responded));
        Assert.Equal(3, await db.PollRecipients.AsNoTracking().CountAsync(r => r.PollSurveyId == survey.Id));
        Assert.Equal(2, await db.PollSends.AsNoTracking().CountAsync(s => s.PollSurveyId == survey.Id));

        // Everyone who may be mailed has it now: another send to everyone is refused on the page, and nothing is sent.
        db.ChangeTracker.Clear();
        var nobodyNew = Polls(db, agentId, email);
        Assert.IsType<ViewResult>(await nobodyNew.Send(Now(NewsLetterAudienceType.AllSubscribers)));
        Assert.Contains(nobodyNew.ModelState.Values.SelectMany(v => v.Errors), e => e.ErrorMessage.StartsWith("Nobody new in that audience can be sent this poll"));
        Assert.Equal(2, await db.PollSends.AsNoTracking().CountAsync(s => s.PollSurveyId == survey.Id));
        Assert.Equal(3, email.Sent.Count);

        // A new client arrives. A send scheduled for later: while it waits, no other send of the poll can be made...
        db.ChangeTracker.Clear();
        var dee = new Client { AgentUserId = agentId, FirstName = "Dee", LastName = "Fourth", Email = "dee-685@example.test", IsNewsletterSubscribed = true };
        db.Add(dee);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var later = Polls(db, agentId, email);
        await later.Send(new PollSendViewModel { PollSurveyId = survey.Id, SendNow = false, ScheduledAt = DateTime.UtcNow.AddDays(2), AudienceType = NewsLetterAudienceType.AllSubscribers });
        Assert.StartsWith("Poll send scheduled for", later.TempData["Success"] as string);
        Assert.Equal(PollSurveyStatus.Scheduled, (await PollAsync()).Status);

        db.ChangeTracker.Clear();
        var secondPress = Polls(db, agentId, email);
        await secondPress.Send(Now(NewsLetterAudienceType.IndividualClient, dee.Id));
        Assert.Equal(PollsController.SendUnderWay, secondPress.TempData["Error"]);
        var blockedPage = Polls(db, agentId, email);
        Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(await blockedPage.Send(survey.Id)).ActionName);
        Assert.Equal(PollsController.SendUnderWay, blockedPage.TempData["Error"]);
        Assert.Equal(3, await db.PollSends.AsNoTracking().CountAsync(s => s.PollSurveyId == survey.Id));

        // ...and cancelling it puts the poll back to Sent (it was sent before), not to Draft: its questions stay locked.
        db.ChangeTracker.Clear();
        var scheduledId = await db.PollSends.AsNoTracking().Where(s => s.PollSurveyId == survey.Id && s.Status == PollSendStatus.Scheduled).Select(s => s.Id).SingleAsync();
        await Polls(db, agentId, email).CancelSend(scheduledId, survey.Id);
        Assert.Equal(PollSurveyStatus.Sent, (await PollAsync()).Status);
        db.ChangeTracker.Clear();
        var edit = Polls(db, agentId, email);
        Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(await edit.Edit(survey.Id)).ActionName);
        Assert.Equal("Only draft polls that have not been sent can be edited.", edit.TempData["Error"]);

        // Sent to everyone once more: only the new client gets it.
        db.ChangeTracker.Clear();
        var onlyNew = Polls(db, agentId, email);
        await onlyNew.Send(Now(NewsLetterAudienceType.AllSubscribers));
        Assert.Equal("Poll sent to 1 client(s).", onlyNew.TempData["Success"]);
        Assert.Equal(new[] { "ava-685@example.test", "ben-685@example.test", "cyd-685@example.test", "dee-685@example.test" }, SentTo());
        Assert.Equal(4, (await PollAsync()).TotalRecipients);
    }

    [Fact]
    public async Task Someone_whose_email_failed_is_tried_again_by_a_later_send()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "p685f", "p685f@example.test");
        await using var db = testDb.CreateContext();
        var ava = new Client { AgentUserId = agentId, FirstName = "Ava", LastName = "First", Email = "ava-685f@example.test", IsNewsletterSubscribed = true };
        var ben = new Client { AgentUserId = agentId, FirstName = "Ben", LastName = "Second", Email = "ben-685f@example.test", IsNewsletterSubscribed = true };
        var survey = new PollSurvey { AgentUserId = agentId, Title = "Poll", Subject = "Poll", Status = PollSurveyStatus.Sent, SentAt = DateTime.UtcNow.AddDays(-1) };
        db.AddRange(ava, ben, survey);
        await db.SaveChangesAsync();
        db.Add(new PollQuestion { PollSurveyId = survey.Id, Text = "Yes or no?", SortOrder = 1 });
        var earlier = new PollSend { PollSurveyId = survey.Id, AgentUserId = agentId, Status = PollSendStatus.Sent, ScheduledAt = DateTime.UtcNow.AddDays(-1), SentAt = DateTime.UtcNow.AddDays(-1), TotalRecipients = 2, TotalSent = 1, TotalFailed = 1 };
        db.Add(earlier);
        await db.SaveChangesAsync();
        db.AddRange(
            new PollRecipient { PollSurveyId = survey.Id, PollSendId = earlier.Id, ClientId = ava.Id, Email = ava.Email, Status = PollRecipientStatus.Sent, SentAt = DateTime.UtcNow.AddDays(-1), VoteToken = Guid.NewGuid().ToString("N") },
            new PollRecipient { PollSurveyId = survey.Id, PollSendId = earlier.Id, ClientId = ben.Id, Email = ben.Email, Status = PollRecipientStatus.Failed, FailedAt = DateTime.UtcNow.AddDays(-1), FailureReason = "The mail server was busy.", VoteToken = Guid.NewGuid().ToString("N") });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var had = await PollAudience.AlreadySentAsync(db, survey.Id);
        Assert.True(had.Has(ava.Id, null));
        Assert.True(had.Has(0, " AVA-685F@example.test"));
        Assert.False(had.Has(ben.Id, ben.Email));

        var email = new TestEmailRecorder();
        var again = Polls(db, agentId, email);
        await again.Send(new PollSendViewModel { PollSurveyId = survey.Id, SendNow = true, AudienceType = NewsLetterAudienceType.AllSubscribers });
        Assert.Equal("ben-685f@example.test", Assert.Single(email.Sent).To);
    }

    [Fact]
    public async Task A_poll_rests_as_a_draft_until_someone_was_mailed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "p685r", "p685r@example.test");
        await using var db = testDb.CreateContext();
        var survey = new PollSurvey { AgentUserId = agentId, Title = "Poll", Subject = "Poll" };
        db.Add(survey);
        await db.SaveChangesAsync();
        Assert.Equal(PollSurveyStatus.Draft, await PollAudience.RestingStatusAsync(db, survey.Id));

        // A website vote is not a send: still a draft.
        db.Add(new PollRecipient { PollSurveyId = survey.Id, Source = PollRecipientSource.Website, Status = PollRecipientStatus.Responded, RespondedAt = DateTime.UtcNow, VoteToken = Guid.NewGuid().ToString("N") });
        await db.SaveChangesAsync();
        Assert.Equal(PollSurveyStatus.Draft, await PollAudience.RestingStatusAsync(db, survey.Id));
        Assert.False((await PollAudience.AlreadySentAsync(db, survey.Id)).Any);

        db.Add(new PollRecipient { PollSurveyId = survey.Id, Email = "someone-685r@example.test", Status = PollRecipientStatus.Sent, SentAt = DateTime.UtcNow, VoteToken = Guid.NewGuid().ToString("N") });
        await db.SaveChangesAsync();
        Assert.Equal(PollSurveyStatus.Sent, await PollAudience.RestingStatusAsync(db, survey.Id));
    }

    // The real dispatcher behind the controller, with an email service that records.
    private static PollsController Polls(IPRODbContext db, int agentId, TestEmailRecorder email)
    {
        var consent = new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var dispatcher = new PollDispatcher(db, email, consent, Lock583.Config, NullLogger<PollDispatcher>.Instance);
        return Lock583.Prepare(new PollsController(db, new ClientService(new UnitOfWork(db), db), new Lock583.GrantAll(), dispatcher, consent),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
    }
}
