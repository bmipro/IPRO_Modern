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

// 683 (audit 2026-11-26), batch 18 group E: polls. W03-09 the response rate is emailed answers over emails sent;
// W03-10 the ten-answer floor counts the emailed clients' answers; W03-15 poll texts are checked for length on the
// server; TODO 729 (4) "Sent to N" counts the clients emailed, not the website voters.
public class Batch18PollTests
{
    // ---------------------------------------------------------------- TODO 729 (4)

    [Fact]
    public async Task A_polls_sent_total_counts_the_clients_emailed_not_its_website_voters()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "e1804", "e1804@example.test");
        var seed = await SeedPollAsync(testDb, agentId, "Best month for a review?");
        await using var db = testDb.CreateContext();
        await AddRecipientsAsync(db, seed, PollRecipientSource.Email, PollRecipientStatus.Sent, 1);
        await AddRecipientsAsync(db, seed, PollRecipientSource.Email, PollRecipientStatus.Responded, 1);
        await AddRecipientsAsync(db, seed, PollRecipientSource.Email, PollRecipientStatus.Failed, 1);
        await AddRecipientsAsync(db, seed, PollRecipientSource.Website, PollRecipientStatus.Responded, 3);

        var survey = await db.PollSurveys.SingleAsync(s => s.Id == seed.SurveyId);
        await PollAudience.RefreshTotalsAsync(db, survey);

        Assert.Equal(2, survey.TotalSent);         // mailed, and mailed and answered; not the three website votes
        Assert.Equal(3, survey.TotalRecipients);   // the three clients the poll was emailed to
        Assert.Equal(1, survey.TotalFailed);
    }

    [Fact]
    public async Task The_polls_list_counts_sent_from_the_emailed_clients_whatever_total_was_stored()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "e1804b", "e1804b@example.test");
        var seed = await SeedPollAsync(testDb, agentId, "Best month for a review?");
        await using var db = testDb.CreateContext();
        await AddRecipientsAsync(db, seed, PollRecipientSource.Email, PollRecipientStatus.Sent, 2);
        await AddRecipientsAsync(db, seed, PollRecipientSource.Website, PollRecipientStatus.Responded, 4);
        // Stored before the fix: the website voters counted as sent.
        await db.PollSurveys.Where(s => s.Id == seed.SurveyId).ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalSent, 6).SetProperty(s => s.TotalResponded, 4));
        db.ChangeTracker.Clear();

        var controller = Polls(db, agentId);
        Assert.IsType<ViewResult>(await controller.Index());

        var emailed = Assert.IsType<Dictionary<int, int>>(controller.ViewData["EmailedCounts"]);
        Assert.Equal(2, emailed[seed.SurveyId]);
        var index = File.ReadAllText(FindRepoFile(@"src\IPRO.Web\Views\Polls\Index.cshtml"));
        Assert.Contains("@emailedCounts.GetValueOrDefault(poll.Id) / @(", index);
        Assert.DoesNotContain("@poll.TotalSent", index);
        // W03-09 (the owner: "Show apart"): no emailed answers, four website votes.
        var split = Assert.IsType<Dictionary<int, (int Emailed, int Website)>>(controller.ViewData["ResponseSplit"]);
        Assert.Equal((0, 4), split[seed.SurveyId]);
    }

    [Fact]
    public async Task The_polls_list_shows_website_votes_apart_from_the_emailed_clients_answers()
    {
        var polls = new List<PollSurvey>
        {
            new() { Id = 5, AgentUserId = 7, Title = "Best month for a review?", Status = PollSurveyStatus.Sent, TotalSent = 40, TotalResponded = 33 },
            new() { Id = 6, AgentUserId = 7, Title = "Year-end check", Status = PollSurveyStatus.Sent, TotalSent = 8, TotalResponded = 4 }
        };
        var html = await DomainGuideScreens595Tests.RenderWebAsync("~/Views/Polls/Index.cshtml", (IReadOnlyCollection<PollSurvey>)polls, new Dictionary<string, object?>
        {
            ["WithResponses"] = new HashSet<int> { 5, 6 },
            ["EmailedCounts"] = new Dictionary<int, int> { [5] = 10, [6] = 8 },
            ["ResponseSplit"] = new Dictionary<int, (int Emailed, int Website)> { [5] = (3, 30), [6] = (4, 0) },
            ["AgentTimeZone"] = "(GMT-05:00) Eastern Time (US & Canada)"
        });
        var flat = System.Text.RegularExpressions.Regex.Replace(html, @"\s+", " ");

        Assert.Contains("10 / 3 + 30 website", flat);     // emailed to 10, 3 answered, 30 website votes
        Assert.DoesNotContain("10 / 33", flat);
        Assert.Matches(@"8 / 4 ?</td>", flat);             // no website votes: as before, nothing added
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(flat, @"\+ \d+ website"));
    }

    // ---------------------------------------------------------------- W03-09

    [Fact]
    public async Task The_response_rate_is_the_emailed_clients_who_answered_over_the_clients_emailed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "e1809", "e1809@example.test");
        var seed = await SeedPollAsync(testDb, agentId, "Best month for a review?");
        await using var db = testDb.CreateContext();
        // Emailed to ten clients, three answered; thirty visitors voted on the website.
        await AddRecipientsAsync(db, seed, PollRecipientSource.Email, PollRecipientStatus.Sent, 7);
        await AddRecipientsAsync(db, seed, PollRecipientSource.Email, PollRecipientStatus.Responded, 3);
        await AddRecipientsAsync(db, seed, PollRecipientSource.Website, PollRecipientStatus.Responded, 30);
        // A stored total that counted the website voters as sent.
        await db.PollSurveys.Where(s => s.Id == seed.SurveyId).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.Status, PollSurveyStatus.Sent).SetProperty(s => s.TotalSent, 40).SetProperty(s => s.TotalResponded, 33));
        db.ChangeTracker.Clear();

        var controller = Polls(db, agentId);
        var view = Assert.IsType<ViewResult>(await controller.Results(seed.SurveyId));
        var survey = Assert.IsType<PollSurvey>(view.Model);
        Assert.Equal(10, survey.TotalSent);
        Assert.Equal(3, (int)controller.ViewData["EmailResponses"]!);
        Assert.Equal(30, (int)controller.ViewData["WebsiteVotes"]!);
        // Counted for the page, never saved from it.
        Assert.Equal(40, await db.PollSurveys.AsNoTracking().Where(s => s.Id == seed.SurveyId).Select(s => s.TotalSent).SingleAsync());

        var html = await DomainGuideScreens595Tests.RenderWebAsync("~/Views/Polls/Results.cshtml", survey, new Dictionary<string, object?>
        {
            ["Questions"] = new List<PollQuestion>(),
            ["OptionsByQuestion"] = new Dictionary<int, List<PollOption>>(),
            ["AnswerCounts"] = new Dictionary<int, int>(),
            ["WebsiteVotes"] = 30,
            ["EmailResponses"] = 3
        });
        Assert.Contains("Sent to 10 &middot; 3 responded (30%)", html);
        Assert.DoesNotContain("330", html);
        Assert.Contains("Also 30 responses from your website poll block or share link", html);
    }

    // ---------------------------------------------------------------- W03-10

    [Fact]
    public async Task A_share_link_poll_that_was_emailed_needs_ten_client_answers_not_ten_votes_of_any_kind()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "e1810", "e1810@example.test");
        var seed = await SeedPollAsync(testDb, agentId, "Best month for a review?");
        var code = PollShareLinks.NewCode();
        await using var db = testDb.CreateContext();
        await db.PollSurveys.Where(s => s.Id == seed.SurveyId).ExecuteUpdateAsync(u => u.SetProperty(s => s.ShareCode, code));
        // One named client answered; nine anonymous votes bring the poll to ten.
        await AddRecipientsAsync(db, seed, PollRecipientSource.Email, PollRecipientStatus.Responded, 1);
        await AddRecipientsAsync(db, seed, PollRecipientSource.Website, PollRecipientStatus.Responded, 9);
        Assert.Equal(10, await db.PollSurveys.AsNoTracking().Where(s => s.Id == seed.SurveyId).Select(s => s.TotalResponded).SingleAsync());

        var seen = Assert.IsType<SharedPollPage>(Assert.IsType<ViewResult>(await Visitor(db, seed.SurveyId).Open(code)).Model);
        Assert.Equal("voted", seen.State);
        Assert.Null(seen.Results);   // the one client's answer stays hidden

        // Ten emailed clients have answered: the results show.
        await AddRecipientsAsync(db, seed, PollRecipientSource.Email, PollRecipientStatus.Responded, 9);
        var later = Assert.IsType<SharedPollPage>(Assert.IsType<ViewResult>(await Visitor(db, seed.SurveyId).Open(code)).Model);
        Assert.NotNull(later.Results);
    }

    [Fact]
    public async Task A_poll_nobody_was_emailed_still_shows_its_results_from_the_first_vote()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "e1810b", "e1810b@example.test");
        var seed = await SeedPollAsync(testDb, agentId, "Best month for a review?");
        await using var db = testDb.CreateContext();
        await AddRecipientsAsync(db, seed, PollRecipientSource.Website, PollRecipientStatus.Responded, 1);
        var survey = await db.PollSurveys.AsNoTracking().SingleAsync(s => s.Id == seed.SurveyId);

        Assert.True(await PollAnonymityFloor.AllowsAsync(db, survey, showAnonymousAtOnce: true));
        Assert.False(await PollAnonymityFloor.AllowsAsync(db, survey, showAnonymousAtOnce: false));   // the results block waits for ten
        await AddRecipientsAsync(db, seed, PollRecipientSource.Website, PollRecipientStatus.Responded, 9);
        survey = await db.PollSurveys.AsNoTracking().SingleAsync(s => s.Id == seed.SurveyId);
        Assert.True(await PollAnonymityFloor.AllowsAsync(db, survey, showAnonymousAtOnce: false));
    }

    // Needs the coordinator's hand-over edits to PollVoteBuilder and PollResultsBuilder (handover_E.md).
    [Fact]
    public async Task The_website_vote_and_results_blocks_need_ten_client_answers_when_clients_were_emailed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "e1810c", "e1810c@example.test");
        var seed = await SeedPollAsync(testDb, agentId, "Best month for a review?");
        await using var db = testDb.CreateContext();
        await AddRecipientsAsync(db, seed, PollRecipientSource.Email, PollRecipientStatus.Responded, 2);
        await AddRecipientsAsync(db, seed, PollRecipientSource.Website, PollRecipientStatus.Responded, 10);

        var settings = new WebsitePollResultsSettings { PollSurveyId = seed.SurveyId }.ToJson();
        var page = new WebsitePage
        {
            Blocks = new List<WebsiteContentBlock>
            {
                new() { Id = 901, BlockType = WebsiteBlockTypes.PollVote, IsVisible = true, SettingsJson = settings },
                new() { Id = 902, BlockType = WebsiteBlockTypes.PollResults, IsVisible = true, SettingsJson = settings }
            }
        };

        var vote = (await PollVoteBuilder.BuildAsync(db, agentId, page, new HashSet<int>()))[901];
        Assert.False(vote.ShowResults);
        Assert.Null(vote.Results);
        Assert.False((await PollResultsBuilder.BuildAsync(db, agentId, page)).ContainsKey(902));
        // The adviser's own preview still sees the numbers.
        Assert.True((await PollVoteBuilder.BuildAsync(db, agentId, page, new HashSet<int>(), isOwnerPreview: true))[901].ShowResults);
        var preview = (await PollResultsBuilder.BuildAsync(db, agentId, page, isOwnerPreview: true))[902];
        // Batch 18 review: the preview note says the live site hides the block, counting the emailed clients' answers.
        Assert.True(preview.HiddenOnLiveSite);
        Assert.Equal(2, preview.FloorCount);
        foreach (var view in new[] { "_ClassicManagedPage", "_EditorialManagedPage", "_ModernManagedPage" })
        {
            var source = File.ReadAllText(FindRepoFile($"src/IPRO.Web/Views/PublicWebsite/{view}.cshtml"));
            Assert.Contains("PollData.HiddenOnLiveSite){", source);
            Assert.DoesNotContain("PollData.TotalResponded < 10", source);
        }

        await AddRecipientsAsync(db, seed, PollRecipientSource.Email, PollRecipientStatus.Responded, 8);
        Assert.True((await PollVoteBuilder.BuildAsync(db, agentId, page, new HashSet<int>()))[901].ShowResults);
        Assert.True((await PollResultsBuilder.BuildAsync(db, agentId, page)).ContainsKey(902));
        Assert.False((await PollResultsBuilder.BuildAsync(db, agentId, page, isOwnerPreview: true))[902].HiddenOnLiveSite);
    }

    // ---------------------------------------------------------------- W03-15

    [Fact]
    public async Task Poll_texts_longer_than_their_columns_come_back_with_a_message_and_nothing_is_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "e1815", "e1815@example.test");
        await using var db = testDb.CreateContext();

        var cases = new (string Field, PollSurveyBuilderViewModel Model, string Message)[]
        {
            ("IntroText", Builder(intro: new string('i', 2500)), "Keep the intro text to 2000 characters or fewer."),
            ("Title", Builder(title: new string('t', 201)), "Keep the poll title to 200 characters or fewer."),
            ("Subject", Builder(subject: new string('s', 201)), "Keep the email subject to 200 characters or fewer."),
            ("", Builder(question: new string('q', 501)), "Keep each question to 500 characters or fewer."),
            ("", Builder(option: new string('o', 301)), "Keep each answer option to 300 characters or fewer."),
        };
        foreach (var (field, model, message) in cases)
        {
            var controller = Polls(db, agentId);
            var result = Assert.IsType<ViewResult>(await controller.Create(model));
            Assert.Same(model, result.Model);   // the draft comes back to the form, not lost
            Assert.Contains(message, controller.ModelState[field]!.Errors.Select(e => e.ErrorMessage));
        }
        Assert.Equal(0, await db.PollSurveys.AsNoTracking().CountAsync(p => p.AgentUserId == agentId));

        // At the limits it saves.
        var fits = Polls(db, agentId);
        var saved = await fits.Create(Builder(title: new string('t', 200), subject: new string('s', 200), intro: new string('i', 2000),
            question: new string('q', 500), option: new string('o', 300)));
        Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(saved).ActionName);
    }

    [Fact]
    public async Task An_intro_the_browser_lets_through_is_accepted_with_its_line_breaks_counted_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "e1815b", "e1815b@example.test");
        await using var db = testDb.CreateContext();
        // Ten lines of 199 characters: 1,999 as the browser counts it, 2,008 as posted with CRLF line breaks.
        var intro = string.Join("\r\n", Enumerable.Repeat(new string('i', 199), 10));
        Assert.Equal(2008, intro.Length);

        var controller = Polls(db, agentId);
        Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(await controller.Create(Builder(intro: intro))).ActionName);
        var stored = await db.PollSurveys.AsNoTracking().Where(p => p.AgentUserId == agentId).Select(p => p.IntroText).SingleAsync();
        Assert.Equal(1999, stored.Length);
        Assert.DoesNotContain("\r", stored);

        foreach (var view in new[] { @"src\IPRO.Web\Views\Polls\Create.cshtml", @"src\IPRO.Web\Views\Polls\Edit.cshtml" })
            Assert.Contains("<textarea asp-for=\"IntroText\" class=\"form-control\" rows=\"3\" maxlength=\"2000\"", File.ReadAllText(FindRepoFile(view)));
    }

    [Fact]
    public async Task Duplicating_a_poll_with_a_long_title_shortens_it_to_fit_the_copy_marker()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "e1815c", "e1815c@example.test");
        var longTitle = new string('a', 150) + " " + new string('b', 44);   // 195 characters
        var seed = await SeedPollAsync(testDb, agentId, longTitle);
        await using var db = testDb.CreateContext();

        var controller = Polls(db, agentId);
        Assert.Equal("Edit", Assert.IsType<RedirectToActionResult>(await controller.Duplicate(seed.SurveyId)).ActionName);

        var copy = await db.PollSurveys.AsNoTracking().Where(p => p.AgentUserId == agentId && p.Id != seed.SurveyId).Select(p => p.Title).SingleAsync();
        Assert.True(copy.Length <= 200, $"copy title is {copy.Length} characters");
        Assert.EndsWith(" (copy)", copy);
        Assert.StartsWith(longTitle[..193], copy);

        // A short title is copied as before, and a cut never splits a two-part character.
        Assert.Equal("Year-end check (copy)", PollsController.CopyTitle("Year-end check"));
        var pair = new string(new[] { (char)0xD83D, (char)0xDE00 });
        var awkward = new string('x', 192) + pair + "tail";
        var cut = PollsController.CopyTitle(awkward);
        Assert.Equal(new string('x', 192) + " (copy)", cut);
    }

    // ---------------------------------------------------------------- harness

    private sealed record SeededPoll(int SurveyId, int QuestionId, int OptionId);

    private static async Task<SeededPoll> SeedPollAsync(TestDatabase testDb, int agentId, string title)
    {
        await using var db = testDb.CreateContext();
        var survey = new PollSurvey { AgentUserId = agentId, Title = title, Subject = "Quick question", IntroText = "A quick one." };
        db.Add(survey);
        await db.SaveChangesAsync();
        var question = new PollQuestion { PollSurveyId = survey.Id, Text = "Which month suits you?", SortOrder = 1 };
        db.Add(question);
        await db.SaveChangesAsync();
        var option = new PollOption { PollQuestionId = question.Id, Text = "March", SortOrder = 1 };
        db.Add(option);
        db.Add(new PollOption { PollQuestionId = question.Id, Text = "April", SortOrder = 2 });
        await db.SaveChangesAsync();
        return new SeededPoll(survey.Id, question.Id, option.Id);
    }

    // Recipient rows as a send or a vote leaves them; an answer, and one more on the poll's count, for each Responded row.
    private static async Task AddRecipientsAsync(IPRODbContext db, SeededPoll seed, PollRecipientSource source, PollRecipientStatus status, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var emailed = source == PollRecipientSource.Email;
            var recipient = new PollRecipient
            {
                PollSurveyId = seed.SurveyId, Source = source, Status = status,
                Email = emailed ? $"c-{Guid.NewGuid():N}@example.test" : string.Empty,
                RecipientName = emailed ? "A Client" : "Website visitor",
                VoteToken = Guid.NewGuid().ToString("N"),
                SentAt = emailed && status != PollRecipientStatus.Failed ? DateTime.UtcNow.AddHours(-1) : null,
                RespondedAt = status == PollRecipientStatus.Responded ? DateTime.UtcNow : null
            };
            db.PollRecipients.Add(recipient);
            await db.SaveChangesAsync();
            if (status == PollRecipientStatus.Responded)
            {
                db.PollAnswers.Add(new PollAnswer { PollRecipientId = recipient.Id, PollQuestionId = seed.QuestionId, PollOptionId = seed.OptionId });
                await db.SaveChangesAsync();
                await db.PollSurveys.Where(s => s.Id == seed.SurveyId).ExecuteUpdateAsync(u => u.SetProperty(s => s.TotalResponded, s => s.TotalResponded + 1));
            }
        }
        db.ChangeTracker.Clear();
    }

    private static PollSurveyBuilderViewModel Builder(string title = "Spring check-in", string subject = "One question", string intro = "A quick one.",
        string question = "Shall we meet in April?", string option = "Yes") => new()
    {
        Title = title, Subject = subject, IntroText = intro,
        Questions = new List<PollQuestionInput> { new() { Text = question, Options = new List<string> { option, "No" } } }
    };

    // The real dispatcher behind the controller, with an email service that records (Batch17PollTests).
    private static PollsController Polls(IPRODbContext db, int agentId)
    {
        var consent = new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var dispatcher = new PollDispatcher(db, new TestEmailRecorder(), consent, Lock583.Config, NullLogger<PollDispatcher>.Instance);
        return Lock583.Prepare(new PollsController(db, new ClientService(new UnitOfWork(db), db), new Lock583.GrantAll(), dispatcher, consent),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
    }

    // Someone with the share link and no sign-in; `votedIn` is the cookie a browser carries after voting.
    private static PollVoteController Visitor(IPRODbContext db, int? votedIn = null)
    {
        var controller = Lock583.Prepare(new PollVoteController(db));
        if (votedIn is { } id) controller.HttpContext.Request.Headers.Cookie = $"{PollVoteCookies.Name}={id}";
        return controller;
    }

    private static string FindRepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return Path.Combine(dir!, relative.Replace('\\', Path.DirectorySeparatorChar));
    }
}
