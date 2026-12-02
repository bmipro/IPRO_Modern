using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using IPRO.Scheduler;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 13, group E (sending email). Four findings:
//   W05-03  "Send now" mailed the whole list while the page waited (the owner's decision 11: it answers at once, the
//           minutely job sends, the send's own page shows the result); with it, a second press of an e-card or a
//           letter is refused
//   W06-04  one notice email per unsubscribe, bounce or spam report, sent inside the provider's report to us (the
//           owner's decision 10: at most one email an hour per adviser, listing everyone since the last one)
//   S01-08  campaign emails: the 100 oldest across all advisers, once an hour (the owner's decision 16: 200 an hour
//           per adviser, advisers take turns; the "send immediately" step at enrolment draws on the same hour)
//   A03-05  SuperAdmin's Retire template emailed every affected adviser inside the request
public class ThirteenthBatch683ETests
{
    // ================================================================ W05-03

    [Fact]
    public async Task Send_now_answers_at_once_and_the_minutely_job_mails_the_list_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "nl");
        var listed = Enumerable.Range(0, 3).Select(i => Person(agentId, $"listed{i}", onNewsletterList: true)).ToList();
        db.Clients.AddRange(listed);
        var newsletter = new NewsLetter { AgentUserId = agentId, Subject = "December news", HtmlBody = "<p>Hello</p>" };
        db.NewsLetters.Add(newsletter);
        await db.SaveChangesAsync();
        var newsletterId = newsletter.Id;
        var email = new ScriptedEmail();

        var press = Newsletters(db, agentId, email);
        var answer = Assert.IsType<RedirectToActionResult>(await press.Send(new NewsLetterSendViewModel
        {
            NewsLetterId = newsletterId, AudienceType = NewsLetterAudienceType.AllSubscribers, SendNow = true
        }));
        Assert.Equal(nameof(NewsletterController.Preview), answer.ActionName);

        // At once: nobody has been mailed, the page says how many it is going to, and the send is waiting and due.
        Assert.Empty(email.Sent);
        Assert.Equal("The newsletter is being sent to 3 subscribers. This page shows the result as it completes, usually within a minute or two.", press.TempData["Success"]);
        db.ChangeTracker.Clear();
        var send = await db.NewsLetterSends.AsNoTracking().SingleAsync();
        Assert.Equal(NewsLetterSendStatus.Scheduled, send.Status);
        Assert.True(send.ScheduledAt <= DateTime.UtcNow, "a send that is not due is not taken by the job");
        var waiting = Assert.Single(Sends(await Newsletters(db, agentId, email).SendStatus(newsletterId)));
        Assert.Equal((send.Id, SendProgress.Waiting), (waiting.Id, waiting.State));
        Assert.StartsWith("Waiting for its turn.", waiting.Text);

        // The minutely job sends it; a second run of the job sends nothing more.
        await NewsletterJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        await NewsletterJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(listed.Select(c => c.Email.ToLowerInvariant()).OrderBy(a => a).ToArray(), email.Sent.Select(m => m.To).OrderBy(a => a).ToArray());
        var after = await db.NewsLetterSends.AsNoTracking().SingleAsync();
        Assert.Equal(NewsLetterSendStatus.Sent, after.Status);
        Assert.Equal(3, after.TotalSent);
        var done = Assert.Single(Sends(await Newsletters(db, agentId, email).SendStatus(newsletterId)));
        Assert.Equal(SendProgress.Done, done.State);
        Assert.Equal("Newsletter sent to 3 subscribers.", done.Text);
    }

    [Fact]
    public async Task A_send_the_mail_service_paused_resumes_and_mails_nobody_twice()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "pause");
        var listed = Enumerable.Range(0, 5).Select(i => Person(agentId, $"paused{i}", onNewsletterList: true)).ToList();
        db.Clients.AddRange(listed);
        var newsletter = new NewsLetter { AgentUserId = agentId, Subject = "Paused news", HtmlBody = "<p>Hello</p>" };
        db.NewsLetters.Add(newsletter);
        await db.SaveChangesAsync();
        var newsletterId = newsletter.Id;
        // The third email asked for gets "not now" from the mail service; everything else is accepted.
        var email = new ScriptedEmail { Answer = attempt => attempt == 3 ? EmailSendResult.Deferred(TimeSpan.FromMinutes(5)) : null };

        Assert.IsType<RedirectToActionResult>(await Newsletters(db, agentId, email).Send(new NewsLetterSendViewModel
        {
            NewsLetterId = newsletterId, AudienceType = NewsLetterAudienceType.AllSubscribers, SendNow = true
        }));
        db.ChangeTracker.Clear();

        await NewsletterJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(2, email.Sent.Count);
        var paused = await db.NewsLetterSends.AsNoTracking().SingleAsync();
        Assert.Equal(NewsLetterSendStatus.Scheduled, paused.Status);   // handed back to the schedule, not failed
        var line = Assert.Single(Sends(await Newsletters(db, agentId, email).SendStatus(newsletterId)));
        Assert.Equal(SendProgress.Waiting, line.State);
        Assert.Equal("2 of 5 sent so far, 3 still to go. Sending is paused for the mail service's limit and carries on by itself.", line.Text);

        await NewsletterJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(5, email.Sent.Count);
        Assert.Equal(5, email.Sent.Select(m => m.To).Distinct().Count());   // each person once
        Assert.Equal(NewsLetterSendStatus.Sent, (await db.NewsLetterSends.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task The_status_address_answers_only_for_the_advisers_own_sends_and_says_when_one_stopped_part_way()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "own");
        var otherId = await SeedAdviserAsync(db, "other");
        var newsletter = new NewsLetter { AgentUserId = agentId, Subject = "Mine", HtmlBody = "<p>x</p>" };
        db.NewsLetters.Add(newsletter);
        await db.SaveChangesAsync();
        var newsletterId = newsletter.Id;
        // A send whose run died three times: retired as Failed, with two of its five people already emailed. Its
        // own total was never written (it is written when a run ends properly).
        var stopped = new NewsLetterSend
        {
            NewsLetterId = newsletterId, AgentUserId = agentId, Status = NewsLetterSendStatus.Failed,
            ScheduledAt = DateTime.UtcNow.AddHours(-2), TotalRecipients = 5, TotalSent = 0
        };
        // One scheduled for tomorrow: neither under way nor ended.
        var tomorrow = new NewsLetterSend
        {
            NewsLetterId = newsletterId, AgentUserId = agentId, Status = NewsLetterSendStatus.Scheduled, ScheduledAt = DateTime.UtcNow.AddDays(1)
        };
        db.NewsLetterSends.AddRange(stopped, tomorrow);
        await db.SaveChangesAsync();
        for (var i = 0; i < 5; i++)
        {
            db.NewsLetterRecipients.Add(new NewsLetterRecipient
            {
                NewsLetterId = newsletterId, NewsLetterSendId = stopped.Id, Email = $"r{i}@example.test", RecipientName = $"R {i}",
                UnsubscribeToken = Guid.NewGuid().ToString("N"),
                Status = i < 2 ? NewsLetterRecipientStatus.Sent : NewsLetterRecipientStatus.Queued,
                SentAt = i < 2 ? DateTime.UtcNow.AddHours(-2) : null
            });
        }
        await db.SaveChangesAsync();
        var stoppedId = stopped.Id;
        db.ChangeTracker.Clear();
        var email = new ScriptedEmail();

        // Another adviser asking for this newsletter's sends gets nothing, not even that it exists.
        Assert.IsType<NotFoundResult>(await Newsletters(db, otherId, email).SendStatus(newsletterId));

        var mine = Sends(await Newsletters(db, agentId, email).SendStatus(newsletterId));
        var ended = Assert.Single(mine);   // the one for tomorrow is left out
        Assert.Equal((stoppedId, SendProgress.Done), (ended.Id, ended.State));
        Assert.Equal("This send stopped before it finished: 2 of 5 were emailed. Email Activity shows who was not; check it before sending again.", ended.Text);

        // The same for cards and letters: the list is the adviser's own.
        db.Add(new ECard { AgentUserId = agentId, Occasion = "x", Subject = "Mine", Status = ECardStatuses.Sent, ScheduledAt = DateTime.UtcNow.AddHours(-1), TotalRecipients = 1, TotalSent = 1 });
        db.Add(new ELetter { AgentUserId = agentId, Subject = "Mine", Body = "b", Status = ELetterStatuses.Sent, ScheduledAt = DateTime.UtcNow.AddHours(-1), TotalRecipients = 1, TotalSent = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Single(Sends(await Cards(db, agentId).SendStatus()));
        Assert.Empty(Sends(await Cards(db, otherId).SendStatus()));
        Assert.Single(Sends(await Letters(db, agentId).SendStatus()));
        Assert.Empty(Sends(await Letters(db, otherId).SendStatus()));
    }

    [Fact]
    public async Task A_card_sent_now_goes_out_by_the_job_once_and_a_second_press_makes_no_second_card()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "card");
        db.Add(new ECardDesign { Key = "t13-birthday", Name = "Birthday", Occasion = "Birthday", ImageUrl = "/images/ecard-art/simple-birthday.jpg", Width = 540, Height = 396, IsActive = true, SortOrder = 1 });
        var people = Enumerable.Range(0, 3).Select(i => Person(agentId, $"card{i}", onNewsletterList: false)).ToList();
        db.Clients.AddRange(people);
        await db.SaveChangesAsync();
        var two = new[] { people[0].Id, people[1].Id };
        var email = new ScriptedEmail();

        var first = Cards(db, agentId);
        Assert.IsType<RedirectToActionResult>(await first.Create("t13-birthday", "Happy birthday", "Many happy returns.", two, default, true));
        Assert.Empty(email.Sent);   // the request mails nobody
        Assert.Equal("The card is being sent to 2 clients. This page shows the result as it completes, usually within a minute or two.", first.TempData["Success"]);

        // The second press: the same card to the same clients. Nothing is made.
        var second = Cards(db, agentId);
        Assert.IsType<RedirectToActionResult>(await second.Create("t13-birthday", "Happy birthday", "Many happy returns.", new[] { people[1].Id, people[0].Id }, default, true));
        Assert.Equal("This card was already sent or scheduled for the same clients in the last 10 minutes. Nothing new was sent.", second.TempData["Error"]);
        Assert.Null(second.TempData["Success"]);
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.ECards.CountAsync());
        Assert.Equal(2, await db.ECardRecipients.CountAsync());

        // The same card to somebody else is another card.
        var third = Cards(db, agentId);
        Assert.IsType<RedirectToActionResult>(await third.Create("t13-birthday", "Happy birthday", "Many happy returns.", new[] { people[2].Id }, default, true));
        Assert.Null(third.TempData["Error"]);
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.ECards.CountAsync());

        var under = Sends(await Cards(db, agentId).SendStatus());
        Assert.Equal(2, under.Count);
        Assert.All(under, s => Assert.Equal(SendProgress.Waiting, s.State));

        // The minutely job, twice: three emails, one each.
        await CardJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        await CardJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(people.Select(c => c.Email).OrderBy(a => a).ToArray(), email.Sent.Select(m => m.To).OrderBy(a => a).ToArray());
        Assert.All(await db.ECards.AsNoTracking().ToListAsync(), c => Assert.Equal(ECardStatuses.Sent, c.Status));
        Assert.All(Sends(await Cards(db, agentId).SendStatus()), s => Assert.Equal(SendProgress.Done, s.State));

        // The same card to the same clients for ANOTHER day is the adviser's own second send (the 24th, then the
        // 31st); for the same day again it is a repeat.
        var the24th = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(24).AddHours(9), DateTimeKind.Unspecified);
        var scheduled = Cards(db, agentId);
        Assert.IsType<RedirectToActionResult>(await scheduled.Create("t13-birthday", "Season's greetings", "With our thanks.", two, the24th, false));
        Assert.Null(scheduled.TempData["Error"]);
        var aWeekOn = Cards(db, agentId);
        Assert.IsType<RedirectToActionResult>(await aWeekOn.Create("t13-birthday", "Season's greetings", "With our thanks.", two, the24th.AddDays(7), false));
        Assert.Null(aWeekOn.TempData["Error"]);
        var sameDay = Cards(db, agentId);
        Assert.IsType<RedirectToActionResult>(await sameDay.Create("t13-birthday", "Season's greetings", "With our thanks.", two, the24th.AddMinutes(5), false));
        Assert.StartsWith("This card was already sent or scheduled for the same clients", Assert.IsType<string>(sameDay.TempData["Error"]));
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.ECards.CountAsync(c => c.Subject == "Season's greetings"));

        // A cancelled card is not in the way of the same card again.
        await db.ECards.ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, ECardStatuses.Cancelled));
        var again = Cards(db, agentId);
        Assert.IsType<RedirectToActionResult>(await again.Create("t13-birthday", "Happy birthday", "Many happy returns.", two, default, true));
        Assert.Null(again.TempData["Error"]);
    }

    [Fact]
    public async Task A_letter_sent_now_goes_out_by_the_job_once_and_a_second_press_makes_no_second_letter()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "letter");
        var people = Enumerable.Range(0, 3).Select(i => Person(agentId, $"letter{i}", onNewsletterList: false)).ToList();
        db.Clients.AddRange(people);
        await db.SaveChangesAsync();
        var two = new[] { people[0].Id, people[1].Id };
        var email = new ScriptedEmail();

        var first = Letters(db, agentId);
        Assert.IsType<RedirectToActionResult>(await first.Create(string.Empty, "A note from us", "Thank you for your business.", two, default, true));
        Assert.Empty(email.Sent);
        Assert.Equal("The letter is being sent to 2 clients. This page shows the result as it completes, usually within a minute or two.", first.TempData["Success"]);

        var second = Letters(db, agentId);
        Assert.IsType<RedirectToActionResult>(await second.Create(string.Empty, "A note from us", "Thank you for your business.", two, default, true));
        Assert.Equal("This letter was already sent or scheduled for the same clients in the last 10 minutes. Nothing new was sent.", second.TempData["Error"]);
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.ELetters.CountAsync());
        Assert.Equal(2, await db.ELetterRecipients.CountAsync());

        // Another wording to the same clients is another letter.
        var third = Letters(db, agentId);
        Assert.IsType<RedirectToActionResult>(await third.Create(string.Empty, "A note from us", "Season's greetings.", two, default, true));
        Assert.Null(third.TempData["Error"]);
        db.ChangeTracker.Clear();

        await LetterJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        await LetterJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(4, email.Sent.Count);   // two letters, two clients each, nobody twice for one letter
        Assert.All(await db.ELetters.AsNoTracking().ToListAsync(), l => Assert.Equal(ELetterStatuses.Sent, l.Status));

        // The same letter for another day is not a repeat; for the same day again it is.
        var the24th = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(24).AddHours(9), DateTimeKind.Unspecified);
        var scheduled = Letters(db, agentId);
        Assert.IsType<RedirectToActionResult>(await scheduled.Create(string.Empty, "Year-end note", "See you in January.", two, the24th, false));
        Assert.Null(scheduled.TempData["Error"]);
        var aWeekOn = Letters(db, agentId);
        Assert.IsType<RedirectToActionResult>(await aWeekOn.Create(string.Empty, "Year-end note", "See you in January.", two, the24th.AddDays(7), false));
        Assert.Null(aWeekOn.TempData["Error"]);
        var sameDay = Letters(db, agentId);
        Assert.IsType<RedirectToActionResult>(await sameDay.Create(string.Empty, "Year-end note", "See you in January.", two, the24th, false));
        Assert.StartsWith("This letter was already sent or scheduled for the same clients", Assert.IsType<string>(sameDay.TempData["Error"]));
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.ELetters.CountAsync(l => l.Subject == "Year-end note"));
    }

    [Fact]
    public async Task The_pages_show_a_send_under_way_and_one_that_stopped_and_ask_nothing_otherwise()
    {
        var now = DateTime.UtcNow;

        var cards = new List<ECard>
        {
            new() { Id = 41, AgentUserId = 7, Occasion = "x", Subject = "Going", Status = ECardStatuses.Scheduled, ScheduledAt = now.AddMinutes(-1), TotalRecipients = 3 },
            new() { Id = 42, AgentUserId = 7, Occasion = "x", Subject = "Stopped", Status = ECardStatuses.Failed, ScheduledAt = now.AddHours(-3), TotalRecipients = 3 },
            new() { Id = 43, AgentUserId = 7, Occasion = "x", Subject = "Nobody", Status = ECardStatuses.Failed, ScheduledAt = now.AddHours(-4), TotalRecipients = 2 }
        };
        var cardPage = await PortalScreens637Tests.RenderAsync<IEnumerable<ECard>>("~/Views/ECards/Index.cshtml", "/portal/ECards", cards,
            new Dictionary<string, object?> { ["EmailedOfFailed"] = new Dictionary<int, int> { [42] = 1 } });
        Assert.Contains("data-send-progress-url=\"/portal/ECards/SendStatus\"", cardPage);
        Assert.Contains("data-send-progress=\"41\"", cardPage);
        Assert.Contains(SendProgress.UnderWay, cardPage);
        Assert.Contains("send-progress.js", cardPage);
        Assert.Contains("Stopped before it finished: 1 of 3 were emailed. Tracking shows who was not.", cardPage);
        Assert.Contains("Nobody was emailed. Tracking shows why.", cardPage);
        Assert.DoesNotContain("data-send-progress=\"42\"", cardPage);

        var quietCards = await PortalScreens637Tests.RenderAsync<IEnumerable<ECard>>("~/Views/ECards/Index.cshtml", "/portal/ECards",
            new List<ECard> { new() { Id = 44, AgentUserId = 7, Occasion = "x", Subject = "Gone", Status = ECardStatuses.Sent, ScheduledAt = now.AddDays(-1), TotalRecipients = 1, TotalSent = 1 },
                              new() { Id = 45, AgentUserId = 7, Occasion = "x", Subject = "Friday", Status = ECardStatuses.Scheduled, ScheduledAt = now.AddDays(3), TotalRecipients = 1 } },
            new Dictionary<string, object?>());
        Assert.DoesNotContain("data-send-progress=\"", quietCards);   // a card scheduled for later is not under way
        Assert.DoesNotContain("send-progress.js", quietCards);

        var letters = new List<ELetter>
        {
            new() { Id = 51, AgentUserId = 7, Subject = "Going", Body = "b", Status = ELetterStatuses.Sending, ScheduledAt = now.AddMinutes(-2), TotalRecipients = 3 },
            new() { Id = 52, AgentUserId = 7, Subject = "Stopped", Body = "b", Status = ELetterStatuses.Failed, ScheduledAt = now.AddHours(-3), TotalRecipients = 4 }
        };
        var letterPage = await PortalScreens637Tests.RenderAsync<IEnumerable<ELetter>>("~/Views/ELetters/Index.cshtml", "/portal/ELetters", letters,
            new Dictionary<string, object?> { ["EmailedOfFailed"] = new Dictionary<int, int> { [52] = 3 } });
        Assert.Contains("data-send-progress-url=\"/portal/ELetters/SendStatus\"", letterPage);
        Assert.Contains("data-send-progress=\"51\"", letterPage);
        Assert.Contains("send-progress.js", letterPage);
        Assert.Contains("Stopped before it finished: 3 of 4 were emailed. Tracking shows who was not.", letterPage);

        var newsletter = new NewsLetter { Id = 7, AgentUserId = 7, Subject = "News", HtmlBody = "<p>Hello</p>" };
        var sends = new List<NewsLetterSend>
        {
            new() { Id = 61, NewsLetterId = 7, AgentUserId = 7, Status = NewsLetterSendStatus.Sending, ScheduledAt = now.AddMinutes(-1), TotalRecipients = 9 },
            new() { Id = 62, NewsLetterId = 7, AgentUserId = 7, Status = NewsLetterSendStatus.Failed, ScheduledAt = now.AddHours(-5), TotalRecipients = 5 }
        };
        var preview = await PortalScreens637Tests.RenderAsync<NewsLetter>("~/Views/Newsletter/Preview.cshtml", "/portal/Newsletter/Preview/7", newsletter,
            new Dictionary<string, object?>
            {
                ["Sends"] = sends,
                ["SendNotes"] = new Dictionary<int, string> { [62] = "This send stopped before it finished: 2 of 5 were emailed." }
            });
        Assert.Contains("data-send-progress-url=\"/portal/Newsletter/SendStatus/7\"", preview);
        Assert.Contains("data-send-progress=\"61\"", preview);
        Assert.Contains("A send is under way. This page updates by itself as it completes.", preview);
        Assert.Contains("send-progress.js", preview);
        Assert.Contains("This send stopped before it finished: 2 of 5 were emailed.", preview);

        var quietPreview = await PortalScreens637Tests.RenderAsync<NewsLetter>("~/Views/Newsletter/Preview.cshtml", "/portal/Newsletter/Preview/7", newsletter,
            new Dictionary<string, object?>
            {
                ["Sends"] = new List<NewsLetterSend> { new() { Id = 63, NewsLetterId = 7, AgentUserId = 7, Status = NewsLetterSendStatus.Sent, ScheduledAt = now.AddDays(-2), TotalRecipients = 4, TotalSent = 4 } }
            });
        Assert.DoesNotContain("data-send-progress=\"", quietPreview);
        Assert.DoesNotContain("send-progress.js", quietPreview);
    }

    [Fact]
    public void The_words_of_a_send_under_way()
    {
        var now = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        Assert.True(SendProgress.IsUnderWay("Sending", now.AddHours(-3), now));
        Assert.True(SendProgress.IsUnderWay("Scheduled", now, now));
        Assert.True(SendProgress.IsUnderWay("Scheduled", now.AddSeconds(50), now));    // due within the minute
        Assert.False(SendProgress.IsUnderWay("Scheduled", now.AddMinutes(5), now));    // scheduled for later
        Assert.False(SendProgress.IsUnderWay("Sent", now.AddMinutes(-5), now));
        Assert.False(SendProgress.IsUnderWay("Failed", now.AddMinutes(-5), now));
        Assert.False(SendProgress.IsUnderWay("Cancelled", now.AddMinutes(-5), now));
        Assert.False(SendProgress.IsUnderWay(null, now, now));

        Assert.Equal("Waiting for its turn. Sending usually begins within a minute.", SendProgress.Line(0, 0, 0, paused: false));
        Assert.Equal("Waiting for its turn. Sending usually begins within a minute.", SendProgress.Line(0, 0, 12, paused: false));
        Assert.Equal("40 of 120 sent so far, 2 could not be sent, 78 still to go.", SendProgress.Line(40, 2, 78, paused: false));
        Assert.Equal("3 of 3 sent so far.", SendProgress.Line(3, 0, 0, paused: false));
        Assert.EndsWith("Sending is paused for the mail service's limit and carries on by itself.", SendProgress.Line(30, 0, 90, paused: true));

        Assert.StartsWith("The card is being sent to 1 client.", SendProgress.Started("card", 1, "client", "clients"));
        Assert.StartsWith("The newsletter is being sent to 40 subscribers.", SendProgress.Started("newsletter", 40, "subscriber", "subscribers"));
        Assert.Equal(10, SendProgress.RepeatMinutes);
    }

    // ================================================================ W06-04

    [Fact]
    public async Task One_hundred_and_twenty_bounces_reach_the_adviser_as_one_email_from_the_hourly_job()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "bounce");
        var adviserEmail = await db.AgentUsers.Where(a => a.Id == agentId).Select(a => a.Email).SingleAsync();
        var people = Enumerable.Range(0, 120).Select(i => Person(agentId, $"dead{i}", onNewsletterList: true)).ToList();
        db.Clients.AddRange(people);
        await db.SaveChangesAsync();
        var email = new ScriptedEmail();
        var consent = new EmailConsentService(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance,
            new IUnsubscribeNotifier[] { new UnsubscribeNotifier(db, email) });

        // As the provider's reports arrive: each address is suppressed, and nothing is emailed.
        foreach (var person in people) await consent.SuppressAllAsync(person, "ses:bounced:newsletter");
        Assert.Empty(email.Sent);
        db.ChangeTracker.Clear();
        Assert.Equal(120, await db.Clients.CountAsync(c => c.AgentUserId == agentId && c.EmailOptOutNoticeOwedAt != null));

        await NoticeJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        var notice = Assert.Single(email.Sent);
        Assert.Equal(adviserEmail, notice.To);
        Assert.Equal("Email to 120 of your clients has stopped", notice.Subject);
        Assert.Contains("Address bounced (120)", notice.Html);
        Assert.Contains("dead0 Reid", notice.Html);
        Assert.Contains("dead119 Reid", notice.Html);
        Assert.Contains("correct it", notice.Html);
        Assert.DoesNotContain("This email lists the first", notice.Html);
        Assert.False(string.IsNullOrWhiteSpace(notice.Text));
        // Tagged as bulk mail: it cannot use the slots kept back for sign-in codes and password resets.
        Assert.NotNull(notice.Tags);
        Assert.Equal(UnsubscribeNotifier.BulkEntity, notice.Tags!["ipro_entity"]);
        Assert.True(EmailSendGate.IsBulk(notice.Tags));
        Assert.False(notice.Tags.ContainsKey(AdviserSender.StreamTag));   // iPro's own mail to an adviser: the platform's provider
        Assert.Equal(0, await db.Clients.CountAsync(c => c.EmailOptOutNoticeOwedAt != null));

        // The next run has nothing to say.
        await NoticeJob(db, email).RunAsync();
        Assert.Single(email.Sent);
    }

    [Fact]
    public async Task At_most_one_notice_an_hour_and_a_long_list_is_cut_at_two_hundred_names()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "long");
        await SeedOwedAsync(db, agentId, "gone", 250, "one-click");
        var email = new ScriptedEmail();

        await NoticeJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        var notice = Assert.Single(email.Sent);
        Assert.Equal("Email to 250 of your clients has stopped", notice.Subject);
        Assert.Equal(UnsubscribeNotifier.MostListed, notice.Html.Split("<li>").Length - 1);
        Assert.Contains("This email lists the first 200 of 250.", notice.Html);
        Assert.Contains("The other 50 are in your iPro portal", notice.Html);
        Assert.Contains("/portal/Clients?newsletter=no", notice.Html);
        Assert.Equal(0, await db.Clients.CountAsync(c => c.EmailOptOutNoticeOwedAt != null));   // all 250 are told of, listed or not

        // Ten minutes later three more clients unsubscribe: the adviser's hour is used, so nothing is sent and
        // nothing is forgotten.
        await SeedOwedAsync(db, agentId, "later", 3, "ses:spamreport:newsletter");
        await NoticeJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Single(email.Sent);
        Assert.Equal(3, await db.Clients.CountAsync(c => c.EmailOptOutNoticeOwedAt != null));

        // The next hour: one email with the three.
        await EndAllowanceWindowsAsync(db);
        await NoticeJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(2, email.Sent.Count);
        Assert.Equal("Email to 3 of your clients has stopped", email.Sent[1].Subject);
        Assert.Contains("Reported as spam (3)", email.Sent[1].Html);
        Assert.Equal(0, await db.Clients.CountAsync(c => c.EmailOptOutNoticeOwedAt != null));
    }

    [Theory]
    [InlineData(true)]    // "not now": no send slot
    [InlineData(false)]   // refused outright
    public async Task The_markers_are_cleared_only_when_the_mail_provider_accepted_the_notice(bool deferred)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "keep");
        await SeedOwedAsync(db, agentId, "kept", 4, "ses:bounced:invoice");
        var refusing = new ScriptedEmail
        {
            Answer = _ => deferred ? EmailSendResult.Deferred(TimeSpan.FromMinutes(20)) : EmailSendResult.Failed("The provider refused the message.")
        };

        await NoticeJob(db, refusing).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(1, refusing.Attempts);
        Assert.Empty(refusing.Sent);
        Assert.Equal(4, await db.Clients.CountAsync(c => c.EmailOptOutNoticeOwedAt != null));   // still owed

        // The next hour, with the provider answering: the same four, once.
        await EndAllowanceWindowsAsync(db);
        var working = new ScriptedEmail();
        await NoticeJob(db, working).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal("Email to 4 of your clients has stopped", Assert.Single(working.Sent).Subject);
        Assert.Equal(0, await db.Clients.CountAsync(c => c.EmailOptOutNoticeOwedAt != null));
    }

    [Fact]
    public async Task Who_is_told_and_who_is_listed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var told = await SeedAdviserAsync(db, "told");
        var deactivated = await SeedAdviserAsync(db, "closed", active: false);
        var noAddress = await SeedAdviserAsync(db, "noaddr", emailAddress: string.Empty);
        var toldEmail = await db.AgentUsers.Where(a => a.Id == told).Select(a => a.Email).SingleAsync();
        await SeedOwedAsync(db, told, "stays", 1, "ses:bounced:newsletter");
        await SeedOwedAsync(db, told, "back", 1, "one-click");
        await SeedOwedAsync(db, deactivated, "c", 2, "one-click");
        await SeedOwedAsync(db, noAddress, "n", 2, "one-click");
        // One of them was switched back on before the hour came (they resubscribed): the marker is there, the stop is not.
        await db.Clients.Where(c => c.AgentUserId == told && c.FirstName.StartsWith("back"))
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.EmailOptOutAt, (DateTime?)null).SetProperty(c => c.EmailOptOutSource, string.Empty));
        var email = new ScriptedEmail();

        await NoticeJob(db, email).RunAsync();
        db.ChangeTracker.Clear();

        // One client left for the active adviser: the same email as before this change (538's wording).
        var notice = Assert.Single(email.Sent);
        Assert.Equal(toldEmail, notice.To);
        Assert.Equal("An email to stays0 Reid bounced", notice.Subject);
        Assert.DoesNotContain("back0", notice.Html);
        Assert.Equal(0, await db.Clients.CountAsync(c => c.AgentUserId == told && c.EmailOptOutNoticeOwedAt != null));
        // A deactivated account is not emailed and keeps its markers; one with no address has nobody to tell.
        Assert.Equal(2, await db.Clients.CountAsync(c => c.AgentUserId == deactivated && c.EmailOptOutNoticeOwedAt != null));
        Assert.Equal(0, await db.Clients.CountAsync(c => c.AgentUserId == noAddress && c.EmailOptOutNoticeOwedAt != null));
    }

    [Fact]
    public void The_notice_has_a_section_for_each_reason_with_what_to_do()
    {
        var stopped = new List<UnsubscribeNotifier.Stopped>
        {
            UnsubscribeNotifier.StoppedOf("Lee", "Park", "lee@example.test", "one-click"),
            UnsubscribeNotifier.StoppedOf("Dana", "Whitcombe", "typo@exmaple.test", "ses:bounced:invoice"),
            UnsubscribeNotifier.StoppedOf("Omar", "Haddad", "omar@example.test", "sendgrid:spamreport:newsletter"),
            UnsubscribeNotifier.StoppedOf("", "", "nameless@example.test", "link"),
            UnsubscribeNotifier.StoppedOf("<b>Eve</b>", "Tag", "eve@example.test", "ses:bounced:newsletter")
        };
        var (subject, html, text) = UnsubscribeNotifier.Compose(stopped, "https://app.example.test/portal/Clients?newsletter=no");

        Assert.Equal("Email to 5 of your clients has stopped", subject);
        Assert.Contains("Unsubscribed (2)", html);
        Assert.Contains("<li>Lee Park</li>", html);
        Assert.Contains("<li>nameless@example.test</li>", html);   // no name on file: the address
        Assert.Contains("If they chose to keep receiving birthday and anniversary greetings, those will still go out.", html);
        Assert.Contains("Address bounced (2)", html);
        Assert.Contains("<li>Dana Whitcombe at <strong>typo@exmaple.test</strong></li>", html);
        Assert.Contains("Saving the corrected address switches their email back on.", html);
        Assert.Contains("Reported as spam (1)", html);
        Assert.Contains("<li>Omar Haddad</li>", html);
        Assert.Contains("only they can change that", html);
        Assert.Contains("&lt;b&gt;Eve&lt;/b&gt; Tag", html);   // a name is text, never markup
        Assert.DoesNotContain("<b>Eve</b>", html);
        Assert.NotNull(text);
        Assert.Contains("- Dana Whitcombe at typo@exmaple.test", text!);

        // One client: the three emails of before, word for word (538).
        var one = UnsubscribeNotifier.Compose(stopped.Take(1).ToList(), "x");
        Assert.Equal("Lee Park unsubscribed from your emails", one.Subject);
        Assert.Contains("Lee Park has unsubscribed from your emails.", one.Html);
        Assert.Equal("An email to Dana Whitcombe bounced", UnsubscribeNotifier.Compose(stopped.Skip(1).Take(1).ToList(), "x").Subject);
        Assert.Equal("Omar Haddad reported one of your emails as spam", UnsubscribeNotifier.Compose(stopped.Skip(2).Take(1).ToList(), "x").Subject);

        // How the gate tells this mail from sign-in mail: by its tag.
        Assert.True(EmailSendGate.IsBulk(new Dictionary<string, string> { ["ipro_entity"] = UnsubscribeNotifier.BulkEntity }));
        Assert.True(EmailSendGate.IsBulk(new Dictionary<string, string> { ["ipro_entity"] = TemplateRetiredNoticeJob.BulkEntity }));
        Assert.False(EmailSendGate.IsBulk(null));
        Assert.Contains("RecurringJob.AddOrUpdate<UnsubscribeNoticeJob>(\"unsubscribe-notices\", job => job.RunAsync(), \"35 * * * *\");", Read(@"src\IPRO.Web\Program.cs"));
    }

    // ================================================================ S01-08

    [Fact]
    public async Task Advisers_take_turns_and_one_adviser_sends_at_most_two_hundred_campaign_emails_an_hour()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        // One adviser with a step due for 1,500 clients, and another with 3 that came due LATER than all of those.
        var big = await SeedCampaignAsync(db, "big", 1500, dueMinutesAgo: 60);
        var small = await SeedCampaignAsync(db, "small", 3, dueMinutesAgo: 5);
        var email = new ScriptedEmail();

        await DripJob(db, email).RunAsync();
        db.ChangeTracker.Clear();

        var to = email.Sent.Select(m => m.To).ToList();
        Assert.Equal(DripCampaignJob.EmailsPerAdviserPerHour, to.Count(a => a.StartsWith("big-", StringComparison.Ordinal)));
        Assert.Equal(3, to.Count(a => a.StartsWith("small-", StringComparison.Ordinal)));
        Assert.Equal(to.Count, to.Distinct().Count());   // nobody twice
        // The second adviser was not held up: their three went out within the first two turns, not after the 200.
        Assert.True(to.FindLastIndex(a => a.StartsWith("small-", StringComparison.Ordinal)) < 2 * DripCampaignJob.TurnSize + 3,
            "the small campaign waited behind the large one");
        Assert.Equal(200, DripCampaignJob.EmailsPerAdviserPerHour);
        Assert.Equal(1300, await db.DripCampaignEnrollments.CountAsync(e => e.AgentUserId == big.AdviserId && e.Status == DripCampaignEnrollmentStatus.Active && e.NextStepIndex == 0));
        Assert.Equal(0, await db.DripCampaignEnrollments.CountAsync(e => e.AgentUserId == small.AdviserId && e.Status == DripCampaignEnrollmentStatus.Active));
        Assert.Equal(0, await db.DripCampaignEnrollments.CountAsync(e => e.ClaimedAt != null));   // nothing left claimed

        // A second run in the same hour: the large campaign's hour is used, nothing more goes.
        await DripJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(203, email.Sent.Count);

        // The next hour: the next 200.
        await EndAllowanceWindowsAsync(db);
        await DripJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(403, email.Sent.Count);
        Assert.Equal(403, email.Sent.Select(m => m.To).Distinct().Count());
        Assert.Equal(1100, await db.DripCampaignEnrollments.CountAsync(e => e.AgentUserId == big.AdviserId && e.Status == DripCampaignEnrollmentStatus.Active && e.NextStepIndex == 0));
    }

    [Fact]
    public async Task One_run_sends_everything_that_is_due_when_it_is_under_the_hourly_share()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        // 130 for one adviser and 5 for another: the run used to stop at the 100 oldest.
        await SeedCampaignAsync(db, "first", 130, dueMinutesAgo: 60);
        await SeedCampaignAsync(db, "second", 5, dueMinutesAgo: 5);
        var email = new ScriptedEmail();

        await DripJob(db, email).RunAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(135, email.Sent.Count);
        Assert.Equal(135, email.Sent.Select(m => m.To).Distinct().Count());
        Assert.Equal(0, await db.DripCampaignEnrollments.CountAsync(e => e.Status == DripCampaignEnrollmentStatus.Active));
    }

    [Fact]
    public async Task The_step_sent_at_enrolment_draws_on_the_same_hour()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var campaign = await SeedCampaignAsync(db, "enrol", 203, dueMinutesAgo: 1);
        var email = new ScriptedEmail();

        // What Enroll queues: one "send immediately" run per person enrolled.
        var job = DripJob(db, email);
        foreach (var enrollmentId in campaign.EnrollmentIds)
        {
            await job.RunEnrollmentAsync(enrollmentId);
            db.ChangeTracker.Clear();
        }

        Assert.Equal(200, email.Sent.Count);
        Assert.Equal(200, email.Sent.Select(m => m.To).Distinct().Count());
        // The other three are untouched and still due: not failed, not counted as an attempt, not left claimed.
        var waiting = await db.DripCampaignEnrollments.AsNoTracking().Where(e => e.Status == DripCampaignEnrollmentStatus.Active).ToListAsync();
        Assert.Equal(3, waiting.Count);
        Assert.All(waiting, e =>
        {
            Assert.Equal(0, e.NextStepIndex);
            Assert.Equal(0, e.SendAttempts);
            Assert.Null(e.ClaimedAt);
            Assert.True(e.NextSendAt <= DateTime.UtcNow);
        });

        // The hourly run in the same hour sends none of them; in the next hour it sends the three.
        await DripJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(200, email.Sent.Count);
        await EndAllowanceWindowsAsync(db);
        await DripJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(203, email.Sent.Count);
        Assert.Equal(203, email.Sent.Select(m => m.To).Distinct().Count());
    }

    // Two workers' takes for one adviser can cross (the queue has five workers and enrolment queues one job per
    // client): the row then holds a "last send" a moment LATER than this worker's clock. That was read as "the hour
    // is used" and the first step waited an hour. Only the count in the window decides.
    [Fact]
    public async Task A_take_that_crossed_another_workers_is_not_read_as_the_hour_being_used()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var campaign = await SeedCampaignAsync(db, "cross", 1, dueMinutesAgo: 1);
        db.AdviserSendAllowances.Add(new AdviserSendAllowance
        {
            AgentUserId = campaign.AdviserId, Purpose = DripCampaignJob.HourAllowancePurpose,
            WindowStartedAt = DateTime.UtcNow.AddMinutes(-2), SentInWindow = 5, LastSentAt = DateTime.UtcNow.AddSeconds(40)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var email = new ScriptedEmail();

        await DripJob(db, email).RunEnrollmentAsync(campaign.EnrollmentIds[0]);
        db.ChangeTracker.Clear();

        Assert.Single(email.Sent);
        Assert.Equal(6, await db.AdviserSendAllowances.Where(a => a.AgentUserId == campaign.AdviserId && a.Purpose == DripCampaignJob.HourAllowancePurpose).Select(a => a.SentInWindow).SingleAsync());
    }

    // The hourly run's window is counted from the run's start, so an adviser whose turn came late in one run is
    // not refused in the next; a one-off run needs a longer gap before it opens a new 200.
    [Fact]
    public async Task The_hourly_run_counts_the_hour_from_its_own_start()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var campaign = await SeedCampaignAsync(db, "hour", 4, dueMinutesAgo: 1);
        // The last hourly run began 57 minutes ago and this adviser used their 200 in it.
        db.AdviserSendAllowances.Add(new AdviserSendAllowance
        {
            AgentUserId = campaign.AdviserId, Purpose = DripCampaignJob.HourAllowancePurpose,
            WindowStartedAt = DateTime.UtcNow.AddMinutes(-57), SentInWindow = DripCampaignJob.EmailsPerAdviserPerHour, LastSentAt = DateTime.UtcNow.AddMinutes(-50)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var email = new ScriptedEmail();

        // A "send immediately" run now does not open a second 200 beside it (65 minutes for a one-off).
        await DripJob(db, email).RunEnrollmentAsync(campaign.EnrollmentIds[0]);
        db.ChangeTracker.Clear();
        Assert.Empty(email.Sent);

        // The hourly run does: its hour is over (55 minutes), and the new window is dated from the run's start.
        var before = DateTime.UtcNow;
        await DripJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(4, email.Sent.Count);
        var row = await db.AdviserSendAllowances.AsNoTracking().SingleAsync(a => a.AgentUserId == campaign.AdviserId && a.Purpose == DripCampaignJob.HourAllowancePurpose);
        Assert.Equal(4, row.SentInWindow);
        Assert.True(row.WindowStartedAt >= before.AddSeconds(-1));
        Assert.Equal(row.WindowStartedAt, row.LastSentAt);   // every take of the run carries the run's start, not the time of that email
    }

    // ================================================================ A03-05

    [Fact]
    public async Task The_retirement_notice_goes_to_active_advisers_only_and_once_each()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedRetiredTemplateAsync(db);
        var email = new ScriptedEmail();

        Assert.Equal(new[] { site.ActiveOne, site.ActiveTwo }.OrderBy(i => i).ToArray(), (await TemplateRetiredNoticeJob.AdvisersToTellAsync(db, site.TemplateId)).ToArray());

        await new TemplateRetiredNoticeJob(db, email, NullLogger<TemplateRetiredNoticeJob>.Instance).RunAsync(site.TemplateId, 0);
        db.ChangeTracker.Clear();

        var activeAddresses = await db.AgentUsers.Where(a => a.Id == site.ActiveOne || a.Id == site.ActiveTwo).Select(a => a.Email).OrderBy(a => a).ToListAsync();
        Assert.Equal(activeAddresses, email.Sent.Select(m => m.To).OrderBy(a => a).ToList());   // not the deactivated account, not the one with no address
        Assert.All(email.Sent, m =>
        {
            Assert.Equal("Your website template has been retired", m.Subject);
            Assert.Contains("Retired &amp; gone", m.Html);   // the template's name, as text
            Assert.Contains("The iPro team", m.Html);
            Assert.Equal(TemplateRetiredNoticeJob.BulkEntity, m.Tags!["ipro_entity"]);
        });
        // One record per adviser told.
        var purpose = TemplateRetiredNoticeJob.Purpose(site.TemplateId);
        Assert.Equal(2, await db.AdviserSendAllowances.CountAsync(a => a.Purpose == purpose));
        Assert.Equal(2, (await TemplateRetiredNoticeJob.ToldAsync(db, site.TemplateId, DateTime.UtcNow)).Count);

        // The job again (a retry, or Retire pressed after a Restore): nobody is emailed a second time.
        await new TemplateRetiredNoticeJob(db, email, NullLogger<TemplateRetiredNoticeJob>.Instance).RunAsync(site.TemplateId, 1);
        Assert.Equal(2, email.Sent.Count);
    }

    [Fact]
    public async Task When_the_mail_provider_says_not_now_the_job_queues_itself_again_for_those_not_told()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedRetiredTemplateAsync(db);
        var jobs = new RecordingJobClient();
        // The first email is accepted, the second gets "not now".
        var email = new ScriptedEmail { Answer = attempt => attempt >= 2 ? EmailSendResult.Deferred(TimeSpan.FromMinutes(30)) : null };

        await new TemplateRetiredNoticeJob(db, email, NullLogger<TemplateRetiredNoticeJob>.Instance, jobs).RunAsync(site.TemplateId, 0);
        db.ChangeTracker.Clear();

        var first = Assert.Single(email.Sent);
        Assert.Equal(2, email.Attempts);
        var purpose = TemplateRetiredNoticeJob.Purpose(site.TemplateId);
        Assert.Equal(1, await db.AdviserSendAllowances.CountAsync(a => a.Purpose == purpose));   // the one not emailed does not count as told
        var queued = Assert.Single(jobs.Created);
        Assert.Equal(typeof(TemplateRetiredNoticeJob), queued.Type);
        Assert.Equal(nameof(TemplateRetiredNoticeJob.RunAsync), queued.Method.Name);
        Assert.Equal(new object[] { site.TemplateId, 1 }, queued.Args.ToArray());

        // The later pass, with the provider answering: only the adviser still owed.
        var working = new ScriptedEmail();
        await new TemplateRetiredNoticeJob(db, working, NullLogger<TemplateRetiredNoticeJob>.Instance, jobs).RunAsync(site.TemplateId, 1);
        db.ChangeTracker.Clear();
        var second = Assert.Single(working.Sent);
        Assert.NotEqual(first.To, second.To);
        Assert.Equal(2, await db.AdviserSendAllowances.CountAsync(a => a.Purpose == purpose));
        Assert.Single(jobs.Created);   // nothing more to queue

        // A template restored before its job runs: there is nothing true left to say.
        await db.WebsiteTemplates.Where(t => t.Id == site.TemplateId).ExecuteUpdateAsync(u => u.SetProperty(t => t.IsActive, true));
        await db.AdviserSendAllowances.Where(a => a.Purpose == purpose).ExecuteDeleteAsync();
        var none = new ScriptedEmail();
        await new TemplateRetiredNoticeJob(db, none, NullLogger<TemplateRetiredNoticeJob>.Instance, jobs).RunAsync(site.TemplateId, 0);
        Assert.Equal(0, none.Attempts);
    }

    [Fact]
    public async Task Retire_queues_the_notices_and_the_page_says_how_many_have_been_emailed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedRetiredTemplateAsync(db, active: true);
        var jobs = new RecordingJobClient();

        // No email service at all: the request sends nothing itself.
        var retire = Templates(db, jobs);
        Assert.IsType<RedirectToActionResult>(await retire.Retire(site.TemplateId));
        var said = Assert.IsType<string>(retire.TempData["Success"]);
        Assert.Contains("was retired.", said);
        Assert.Contains("2 active adviser(s) are being emailed in the background", said);
        db.ChangeTracker.Clear();
        Assert.False(await db.WebsiteTemplates.Where(t => t.Id == site.TemplateId).Select(t => t.IsActive).SingleAsync());
        var queued = Assert.Single(jobs.Created);
        Assert.Equal(typeof(TemplateRetiredNoticeJob), queued.Type);
        Assert.Equal(new object[] { site.TemplateId, 0 }, queued.Args.ToArray());

        // The list before the job has emailed anyone: no count at all. "0 of 2" would read as "nobody was told"
        // (it is also what a template retired before these records existed would show) and invite a second Retire.
        var before = Templates(db, jobs);
        Assert.IsType<ViewResult>(await before.Index());
        Assert.False(Assert.IsAssignableFrom<IDictionary<int, string>>(before.ViewData["NoticeProgress"]).ContainsKey(site.TemplateId));
        db.ChangeTracker.Clear();

        await new TemplateRetiredNoticeJob(db, new ScriptedEmail(), NullLogger<TemplateRetiredNoticeJob>.Instance).RunAsync(site.TemplateId, 0);
        db.ChangeTracker.Clear();
        var after = Templates(db, jobs);
        Assert.IsType<ViewResult>(await after.Index());
        Assert.Equal("Retirement notice: 2 of 2 active adviser(s) emailed",
            Assert.IsAssignableFrom<IDictionary<int, string>>(after.ViewData["NoticeProgress"])[site.TemplateId]);

        // Forty days on, the line still says so: the page's count has no time limit (the 30 days are only how long
        // the JOB treats an adviser as already told).
        var longAgo = DateTime.UtcNow.AddDays(-40);
        var purpose = TemplateRetiredNoticeJob.Purpose(site.TemplateId);
        await db.AdviserSendAllowances.Where(a => a.Purpose == purpose).ExecuteUpdateAsync(u => u
            .SetProperty(a => a.WindowStartedAt, longAgo)
            .SetProperty(a => a.LastSentAt, (DateTime?)longAgo));
        db.ChangeTracker.Clear();
        Assert.Empty(await TemplateRetiredNoticeJob.ToldAsync(db, site.TemplateId, DateTime.UtcNow));
        Assert.Equal(2, (await TemplateRetiredNoticeJob.EverToldAsync(db, site.TemplateId)).Count);
        var monthLater = Templates(db, jobs);
        Assert.IsType<ViewResult>(await monthLater.Index());
        Assert.Equal("Retirement notice: 2 of 2 active adviser(s) emailed",
            Assert.IsAssignableFrom<IDictionary<int, string>>(monthLater.ViewData["NoticeProgress"])[site.TemplateId]);
    }

    [Fact]
    public async Task Retire_with_no_job_queue_says_that_nobody_has_been_emailed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var site = await SeedRetiredTemplateAsync(db, active: true);

        var retire = Templates(db, jobs: null);
        Assert.IsType<RedirectToActionResult>(await retire.Retire(site.TemplateId));
        Assert.Null(retire.TempData["Success"]);
        Assert.Contains("The notification emails could not be queued, so nobody has been emailed.", Assert.IsType<string>(retire.TempData["Warning"]));
        db.ChangeTracker.Clear();
        Assert.False(await db.WebsiteTemplates.Where(t => t.Id == site.TemplateId).Select(t => t.IsActive).SingleAsync());   // the template is retired all the same
    }

    // ================================================================ harness

    private sealed record SentEmail(string To, string Subject, string Html, string? Text, IDictionary<string, string>? Tags);

    // Records what was accepted. Answer, when set, is asked with the number of the attempt (1 for the first email
    // asked for); what it returns is the provider's answer, null meaning "accepted".
    private sealed class ScriptedEmail : IEmailService
    {
        public List<SentEmail> Sent { get; } = new();
        public int Attempts { get; private set; }
        public Func<int, EmailSendResult?>? Answer { get; init; }

        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            Attempts++;
            var refused = Answer?.Invoke(Attempts);
            if (refused != null) return Task.FromResult(refused);
            Sent.Add(new SentEmail(toEmail, subject, htmlBody, textBody, customArgs));
            return Task.FromResult(EmailSendResult.Sent($"t13-{Sent.Count}"));
        }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => throw new NotSupportedException();
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => throw new NotSupportedException();
    }

    // An adviser whose mail may go out (SendingAdvisers: a trial that has not ended).
    private static async Task<int> SeedAdviserAsync(IPRODbContext db, string prefix, bool active = true, string? emailAddress = null)
    {
        var tag = Guid.NewGuid().ToString("N");
        var adviser = new AgentUser
        {
            UserName = $"t13-{prefix}-{tag}"[..20], Email = emailAddress ?? $"t13-{prefix}-{tag}"[..18] + "@example.test",
            FirstName = "Morgan", LastName = "Reid", CompanyName = "Reid Advisory", DomainName = $"t13-{prefix}-{tag}"[..24],
            Country = "Canada", Province = "Ontario", IsActive = active, TrialEndsAt = DateTime.UtcNow.AddDays(30)
        };
        db.Add(adviser);
        await db.SaveChangesAsync();
        return adviser.Id;
    }

    private static Client Person(int agentId, string firstName, bool onNewsletterList) => new()
    {
        AgentUserId = agentId, FirstName = firstName, LastName = "Reid", Email = $"{firstName}-{Guid.NewGuid():N}"[..20] + "@example.test",
        IsNewsletterSubscribed = onNewsletterList
    };

    // Clients whose email has stopped and about whom the adviser is owed a notice, as UnsubscribeNotifier leaves them.
    private static async Task SeedOwedAsync(IPRODbContext db, int agentId, string firstName, int count, string source)
    {
        var when = DateTime.UtcNow.AddMinutes(-5);
        db.Clients.AddRange(Enumerable.Range(0, count).Select(i => new Client
        {
            AgentUserId = agentId, FirstName = $"{firstName}{i}", LastName = "Reid", Email = $"{firstName}{i}-{Guid.NewGuid():N}"[..22] + "@example.test",
            IsNewsletterSubscribed = false, EmailOptOutAt = when, EmailOptOutSource = source, EmailOptOutNoticeOwedAt = when
        }));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    // An hour passes for every allowance row (the notice's hour, the campaign hour): its window and last send move back.
    private static async Task EndAllowanceWindowsAsync(IPRODbContext db)
    {
        var earlier = DateTime.UtcNow.AddHours(-2);
        await db.AdviserSendAllowances.ExecuteUpdateAsync(u => u
            .SetProperty(a => a.WindowStartedAt, earlier)
            .SetProperty(a => a.LastSentAt, (DateTime?)earlier));
        db.ChangeTracker.Clear();
    }

    private sealed record SeededCampaign(int AdviserId, List<int> EnrollmentIds);

    // One adviser, one running campaign with one step, and `people` clients whose step is due. Their addresses
    // start with the prefix, so a test can tell whose email was sent.
    private static async Task<SeededCampaign> SeedCampaignAsync(IPRODbContext db, string prefix, int people, int dueMinutesAgo)
    {
        var adviserId = await SeedAdviserAsync(db, prefix);
        var campaign = new DripCampaign { AgentUserId = adviserId, Name = $"Campaign {prefix}", IsActive = true };
        db.Add(campaign);
        await db.SaveChangesAsync();
        db.Add(new DripCampaignStep { DripCampaignId = campaign.Id, Subject = "Step one", HtmlBody = "<p>one</p>", DelayDays = 0, SortOrder = 0 });
        var clients = Enumerable.Range(0, people).Select(i => new Client
        {
            AgentUserId = adviserId, FirstName = $"{prefix}{i}", LastName = "Client", Email = $"{prefix}-{i}@example.test"
        }).ToList();
        db.AddRange(clients);
        await db.SaveChangesAsync();
        var due = DateTime.UtcNow.AddMinutes(-dueMinutesAgo);
        var enrollments = clients.Select(c => new DripCampaignEnrollment
        {
            AgentUserId = adviserId, DripCampaignId = campaign.Id, ClientId = c.Id, NextStepIndex = 0, NextSendAt = due,
            UnsubscribeToken = Guid.NewGuid().ToString("N")
        }).ToList();
        db.AddRange(enrollments);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new SeededCampaign(adviserId, enrollments.Select(e => e.Id).ToList());
    }

    private sealed record SeededTemplate(int TemplateId, int ActiveOne, int ActiveTwo, int Deactivated, int NoAddress);

    // A template (retired, unless active is asked for) with four advisers' sites on it: two active advisers, one
    // deactivated, one with no email address.
    private static async Task<SeededTemplate> SeedRetiredTemplateAsync(IPRODbContext db, bool active = false)
    {
        var template = new WebsiteTemplate { TemplateKey = $"t13-{Guid.NewGuid():N}"[..20], Name = "Retired & gone", BusinessType = "All", IsActive = active, IsDefault = false };
        db.Add(template);
        await db.SaveChangesAsync();
        var one = await SeedAdviserAsync(db, "site1");
        var two = await SeedAdviserAsync(db, "site2");
        var deactivated = await SeedAdviserAsync(db, "site3", active: false);
        var noAddress = await SeedAdviserAsync(db, "site4", emailAddress: string.Empty);
        foreach (var adviserId in new[] { one, two, deactivated, noAddress })
            db.Add(new AgentWebsite { AgentUserId = adviserId, TemplateId = template.Id, IsPublished = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new SeededTemplate(template.Id, one, two, deactivated, noAddress);
    }

    private static EmailConsentService Consent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static NewsletterController Newsletters(IPRODbContext db, int agentId, IEmailService email)
    {
        var uow = new UnitOfWork(db);
        var configuration = new ConfigurationBuilder().Build();
        return Lock583.Prepare(new NewsletterController(new NewsLetterService(uow, Consent(db), db), new ClientService(uow, db), new Lock583.GrantAll(), uow, db,
            new NewsLetterDispatcher(uow, db, email, configuration, NullLogger<NewsLetterDispatcher>.Instance), email, null!, null!, Consent(db), configuration,
            NullLogger<NewsletterController>.Instance), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
    }

    // The dispatcher is never reached by these controllers any more: "send now" only saves the send.
    private static ECardsController Cards(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new ECardsController(db, new Lock583.GrantAll(), null!), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));

    private static ELettersController Letters(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new ELettersController(db, new Lock583.GrantAll(), null!), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));

    private static IPRO.Admin.Controllers.WebsiteTemplatesController Templates(IPRODbContext db, Hangfire.IBackgroundJobClient? jobs)
    {
        var controller = new IPRO.Admin.Controllers.WebsiteTemplatesController(new UnitOfWork(db), null!,
            NullLogger<IPRO.Admin.Controllers.WebsiteTemplatesController>.Instance, new ConfigurationBuilder().Build(), new NoAudit(), jobs);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "admin13") }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    // The minutely jobs, as the portal's job server builds them.
    private static NewsLetterDispatchJob NewsletterJob(IPRODbContext db, IEmailService email) =>
        new(db, new NewsLetterDispatcher(new UnitOfWork(db), db, email, new ConfigurationBuilder().Build(), NullLogger<NewsLetterDispatcher>.Instance),
            NullLogger<NewsLetterDispatchJob>.Instance);

    private static ECardDispatchJob CardJob(IPRODbContext db, IEmailService email) =>
        new(db, new ECardDispatcher(db, email, Consent(db), new ConfigurationBuilder().Build(), NullLogger<ECardDispatcher>.Instance), NullLogger<ECardDispatchJob>.Instance);

    private static ELetterDispatchJob LetterJob(IPRODbContext db, IEmailService email) =>
        new(db, new ELetterDispatcher(db, email, Consent(db), new ConfigurationBuilder().Build(), NullLogger<ELetterDispatcher>.Instance), NullLogger<ELetterDispatchJob>.Instance);

    private static UnsubscribeNoticeJob NoticeJob(IPRODbContext db, IEmailService email) =>
        new(db, email, new ConfigurationBuilder().Build(), NullLogger<UnsubscribeNoticeJob>.Instance);

    private static DripCampaignJob DripJob(IPRODbContext db, IEmailService email) =>
        new(new UnitOfWork(db), db,
            new NewsLetterDispatcher(new UnitOfWork(db), db, email, new ConfigurationBuilder().Build(), NullLogger<NewsLetterDispatcher>.Instance),
            Consent(db), NullLogger<DripCampaignJob>.Instance);

    // What a status address answered: its sends, in order.
    private static List<(int Id, string State, string Text)> Sends(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(json.Value));
        return document.RootElement.GetProperty("sends").EnumerateArray()
            .Select(s => (s.GetProperty("id").GetInt32(), s.GetProperty("state").GetString()!, s.GetProperty("text").GetString()!))
            .ToList();
    }

    private sealed class NoAudit : IAdminAuditLogService
    {
        public Task LogAsync(int adminUserId, string adminUsername, string action, string details) => Task.CompletedTask;
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
