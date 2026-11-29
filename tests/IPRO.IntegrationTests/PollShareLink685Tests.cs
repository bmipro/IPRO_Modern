using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPRO.IntegrationTests;

// 685, part B (the owner, 2026-11-28: "be able to have a link on social media to attract people/clients to poll"):
// a poll's share link. The adviser makes it on the poll's page; anyone who opens it votes once, anonymously.
public class PollShareLink685Tests
{
    [Fact]
    public async Task A_poll_gets_a_share_link_that_anyone_can_vote_through_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "s685", "s685@example.test");
        var otherId = await Lock583.SeedAgentAsync(testDb, "s685-other", "s685-other@example.test");
        await using var db = testDb.CreateContext();
        var (surveyId, questionId, firstOption, secondOption) = await SeedPollAsync(db, agentId);
        var empty = new PollSurvey { AgentUserId = agentId, Title = "Nothing asked yet", Subject = "Empty" };
        db.Add(empty);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // No link until the adviser asks for one; another adviser cannot ask for this poll; a poll with no question has none.
        var before = Polls(db, agentId);
        Assert.IsType<ViewResult>(await before.Preview(surveyId));
        Assert.Null(before.ViewData["ShareUrl"]);
        Assert.IsType<NotFoundResult>(await Polls(db, otherId).ShareLink(surveyId));
        var noQuestion = Polls(db, agentId);
        await noQuestion.ShareLink(empty.Id);
        Assert.Equal("Add at least one question before sharing this poll.", noQuestion.TempData["Error"]);
        Assert.Null(await db.PollSurveys.AsNoTracking().Where(p => p.Id == empty.Id).Select(p => p.ShareCode).SingleAsync());

        db.ChangeTracker.Clear();
        Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(await Polls(db, agentId).ShareLink(surveyId)).ActionName);
        var code = await db.PollSurveys.AsNoTracking().Where(p => p.Id == surveyId).Select(p => p.ShareCode).SingleAsync();
        Assert.True(PollShareLinks.LooksLikeCode(code));
        // Asked again, the link stays the same one.
        db.ChangeTracker.Clear();
        await Polls(db, agentId).ShareLink(surveyId);
        Assert.Equal(code, await db.PollSurveys.AsNoTracking().Where(p => p.Id == surveyId).Select(p => p.ShareCode).SingleAsync());
        db.ChangeTracker.Clear();
        var page = Polls(db, agentId);
        await page.Preview(surveyId);
        Assert.Equal($"https://app.example.test/Poll/Open/{code}", page.ViewData["ShareUrl"]);

        // Someone opens the link: the questions, and the business the poll is from.
        var opened = Visitor(db);
        var form = Assert.IsType<SharedPollPage>(Assert.IsType<ViewResult>(await opened.Open(code!)).Model);
        Assert.Equal("form", form.State);
        Assert.Equal("When was pickleball invented?", form.Title);
        Assert.Equal("Lee Advisory", form.Business);
        Assert.Equal(new[] { "1955", "1965" }, Assert.Single(form.Questions).Options.Select(o => o.Text));

        // A vote with a question left out is not taken.
        var incomplete = Visitor(db);
        Assert.Equal($"/Poll/Open/{code}?v=incomplete", Assert.IsType<LocalRedirectResult>(await incomplete.Open(code!, new SharedPollVote())).Url);
        Assert.Equal(0, await db.PollRecipients.AsNoTracking().CountAsync(r => r.PollSurveyId == surveyId));

        // A vote: recorded as an anonymous visitor's, counted in the poll, and the browser is remembered.
        var voting = Visitor(db);
        var vote = new SharedPollVote { Answers = new List<PollAnswerInput> { new() { QuestionId = questionId, OptionId = secondOption } } };
        Assert.Equal($"/Poll/Open/{code}?v=thanks", Assert.IsType<LocalRedirectResult>(await voting.Open(code!, vote)).Url);
        var recorded = await db.PollRecipients.AsNoTracking().SingleAsync(r => r.PollSurveyId == surveyId);
        Assert.Equal(PollRecipientSource.Website, recorded.Source);
        Assert.Equal(PollRecipientStatus.Responded, recorded.Status);
        Assert.Equal("Share link visitor", recorded.RecipientName);
        Assert.Equal(string.Empty, recorded.Email);
        Assert.Null(recorded.ClientId);
        Assert.Equal(secondOption, await db.PollAnswers.AsNoTracking().Where(a => a.PollRecipientId == recorded.Id).Select(a => a.PollOptionId).SingleAsync());
        Assert.Equal(1, await db.PollSurveys.AsNoTracking().Where(p => p.Id == surveyId).Select(p => p.TotalResponded).SingleAsync());
        Assert.Contains(PollVoteCookies.Name, voting.Response.Headers.SetCookie.ToString());

        // The same browser again: told it has voted, and no second vote. It sees the results (nobody was emailed).
        var again = Visitor(db, votedIn: surveyId);
        Assert.Equal($"/Poll/Open/{code}?v=already", Assert.IsType<LocalRedirectResult>(await again.Open(code!, vote)).Url);
        Assert.Equal(1, await db.PollRecipients.AsNoTracking().CountAsync(r => r.PollSurveyId == surveyId));
        var after = Visitor(db, votedIn: surveyId);
        var voted = Assert.IsType<SharedPollPage>(Assert.IsType<ViewResult>(await after.Open(code!)).Model);
        Assert.Equal("voted", voted.State);
        Assert.NotNull(voted.Results);
        Assert.Equal(1, voted.Results!.TotalResponded);

        // Nothing that is not a live code opens anything, and it is answered as not found.
        foreach (var wrong in new[] { "zzzzzzzzzzzz", "abc", code!.ToUpperInvariant() + "x", "../../portal", "" })
        {
            var stranger = Visitor(db);
            var result = Assert.IsType<SharedPollPage>(Assert.IsType<ViewResult>(await stranger.Open(wrong)).Model);
            Assert.Equal("invalid", result.State);
            Assert.Equal(404, stranger.Response.StatusCode);
        }
        Assert.IsType<NotFoundResult>(await Visitor(db).Open("zzzzzzzzzzzz", vote));

        // Turned off: the link is closed, the vote is kept; a new link is a new address.
        db.ChangeTracker.Clear();
        var off = Polls(db, agentId);
        await off.StopSharing(surveyId);
        Assert.StartsWith("The share link is turned off", off.TempData["Success"] as string);
        var closed = Visitor(db);
        Assert.Equal("invalid", Assert.IsType<SharedPollPage>(Assert.IsType<ViewResult>(await closed.Open(code!)).Model).State);
        Assert.Equal(404, closed.Response.StatusCode);
        Assert.Equal(1, await db.PollRecipients.AsNoTracking().CountAsync(r => r.PollSurveyId == surveyId));
        db.ChangeTracker.Clear();
        await Polls(db, agentId).ShareLink(surveyId);
        var newCode = await db.PollSurveys.AsNoTracking().Where(p => p.Id == surveyId).Select(p => p.ShareCode).SingleAsync();
        Assert.True(PollShareLinks.LooksLikeCode(newCode));
        Assert.NotEqual(code, newCode);
        _ = firstOption;
    }

    [Fact]
    public async Task A_suspended_advisers_share_link_is_closed_and_an_emailed_poll_keeps_its_ten_answer_rule()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "s685b", "s685b@example.test");
        await using var db = testDb.CreateContext();
        var (surveyId, questionId, firstOption, _) = await SeedPollAsync(db, agentId);
        var code = PollShareLinks.NewCode();
        await db.PollSurveys.Where(p => p.Id == surveyId).ExecuteUpdateAsync(u => u.SetProperty(p => p.ShareCode, code));
        // The poll was also emailed to a named client, so a handful of answers could be traced to people.
        db.Add(new PollRecipient { PollSurveyId = surveyId, Email = "named-685@example.test", Status = PollRecipientStatus.Sent, SentAt = DateTime.UtcNow, VoteToken = Guid.NewGuid().ToString("N") });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var vote = new SharedPollVote { Answers = new List<PollAnswerInput> { new() { QuestionId = questionId, OptionId = firstOption } } };
        Assert.EndsWith("?v=thanks", Assert.IsType<LocalRedirectResult>(await Visitor(db).Open(code, vote)).Url);
        var seen = Assert.IsType<SharedPollPage>(Assert.IsType<ViewResult>(await Visitor(db, votedIn: surveyId).Open(code)).Model);
        Assert.Equal("voted", seen.State);
        Assert.Null(seen.Results);   // one answer to a poll that named clients also got: not shown until ten

        await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.IsActive, false));
        var suspended = Visitor(db);
        Assert.Equal("invalid", Assert.IsType<SharedPollPage>(Assert.IsType<ViewResult>(await suspended.Open(code)).Model).State);
        Assert.Equal(404, suspended.Response.StatusCode);
        Assert.IsType<NotFoundResult>(await Visitor(db).Open(code, vote));
    }

    [Fact]
    public void A_code_is_twelve_unambiguous_characters_and_every_one_is_different()
    {
        var codes = Enumerable.Range(0, 200).Select(_ => PollShareLinks.NewCode()).ToList();
        Assert.All(codes, c => Assert.True(PollShareLinks.LooksLikeCode(c), c));
        Assert.All(codes, c => Assert.DoesNotContain(c, ch => "01loi".Contains(ch)));
        Assert.Equal(200, codes.Distinct().Count());
        Assert.False(PollShareLinks.LooksLikeCode(null));
        Assert.False(PollShareLinks.LooksLikeCode("ABCDEFGHJKMN"));
        Assert.Equal("https://www.example.test/Poll/Open/abcdefghjkmn", PollShareLinks.Url("https://www.example.test/", "abcdefghjkmn"));
    }

    [Fact]
    public void The_start_up_step_adds_the_column_and_its_index_and_the_public_page_is_its_own()
    {
        var repair = Read(@"src\IPRO.DataAccess\StartupSchemaRepair.cs");
        Assert.Contains("ADD COLUMN `ShareCode` varchar(32)", repair);
        Assert.Contains("ADD INDEX `IX_PollSurveys_ShareCode` (`ShareCode`)", repair);
        var view = Read(@"src\IPRO.Web\Views\PollVote\Open.cshtml");
        Assert.Contains("Layout = null;", view);
        Assert.Contains("property=\"og:title\"", view);
        Assert.Contains("@Html.AntiForgeryToken()", view);
    }

    // The pages as the Razor engine writes them: what a visitor's browser and a social network's preview receive.
    [Fact]
    public async Task The_voting_page_and_the_share_card_render()
    {
        var questions = new List<PollVoteQuestion>
        {
            new() { Id = 11, Text = "When was pickleball invented?", Options = { new PollVoteOption { Id = 21, Text = "1955" }, new PollVoteOption { Id = 22, Text = "1965" }, new PollVoteOption { Id = 23, Text = "1977" } } }
        };
        var none = new Dictionary<string, object?>();

        var form = await DomainGuideScreens595Tests.RenderWebAsync("~/Views/PollVote/Open.cshtml", new SharedPollPage
        {
            State = "form", Code = "abcdefghjkmn", Title = "When was pickleball invented?", Intro = "Love to engage clients in discussions that end with learning.",
            Business = "Lee & Sons <Advisory>", Questions = questions
        }, none);
        Assert.Contains("<html lang=\"en\">", form);
        Assert.Contains("<title>When was pickleball invented? - Lee &amp; Sons &lt;Advisory&gt;</title>", form);
        Assert.Contains("<meta property=\"og:title\" content=\"When was pickleball invented?\" />", form);
        Assert.Contains("<meta property=\"og:site_name\" content=\"Lee &amp; Sons &lt;Advisory&gt;\" />", form);
        Assert.Contains("<form method=\"post\" action=\"/Poll/Open/abcdefghjkmn\">", form);
        Assert.Contains("name=\"__RequestVerificationToken\"", form);
        Assert.Contains("<legend class=\"fw-semibold mb-2\" style=\"font-size:1rem;\">When was pickleball invented?</legend>", form);
        Assert.Contains("<input type=\"radio\" name=\"Answers[0].OptionId\" value=\"22\" required />", form);
        Assert.Contains("<input type=\"hidden\" name=\"Answers[0].QuestionId\" value=\"11\" />", form);
        Assert.DoesNotContain("Results so far", form);
        Write("share-form.html", form);

        var voted = await DomainGuideScreens595Tests.RenderWebAsync("~/Views/PollVote/Open.cshtml", new SharedPollPage
        {
            State = "voted", Code = "abcdefghjkmn", Title = "When was pickleball invented?", Business = "Lee Advisory", Questions = questions,
            Message = "Thanks for voting.", AgentSiteUrl = "https://www.example.test",
            Results = new PollResultsBlockData
            {
                TotalResponded = 12,
                Questions = { new PollResultsQuestion { Text = "When was pickleball invented?", Options = { new PollResultsOption { Text = "1955", Percent = 25 }, new PollResultsOption { Text = "1965", Percent = 58 }, new PollResultsOption { Text = "1977", Percent = 17 } } } }
            }
        }, none);
        Assert.Contains("<div class=\"alert alert-success\" role=\"status\">Thanks for voting.</div>", voted);
        Assert.Contains("Results so far", voted);
        Assert.Contains("12 responses", voted);
        Assert.Contains("<a class=\"btn btn-outline-primary\" href=\"https://www.example.test\">Visit Lee Advisory</a>", voted);
        Assert.DoesNotContain("<form", voted);
        Write("share-voted.html", voted);

        var closed = await DomainGuideScreens595Tests.RenderWebAsync("~/Views/PollVote/Open.cshtml", new SharedPollPage { State = "invalid" }, none);
        Assert.Contains("This poll is not available", closed);
        Assert.DoesNotContain("<form", closed);
        Write("share-closed.html", closed);

        // The adviser's card: before a link exists, and with one.
        var survey = new PollSurvey { Id = 5, AgentUserId = 7, Title = "When was pickleball invented?", Subject = "Do you have the answer", IntroText = "A quick one.", Status = PollSurveyStatus.Sent };
        Dictionary<string, object?> Data(string? shareUrl) => new()
        {
            ["Questions"] = new List<PollQuestion> { new() { Id = 11, PollSurveyId = 5, Text = "When was pickleball invented?" } },
            ["OptionsByQuestion"] = new Dictionary<int, List<PollOption>> { [11] = new() { new PollOption { Id = 21, PollQuestionId = 11, Text = "1955" } } },
            ["Sends"] = new List<PollSend>(),
            ["ResponseCount"] = 1,
            ["AgentTimeZone"] = "America/Toronto",
            ["ShareUrl"] = shareUrl
        };
        var without = await DomainGuideScreens595Tests.RenderWebAsync("~/Views/Polls/Preview.cshtml", survey, Data(null));
        Assert.Contains("Create a Share Link", without);
        Assert.Contains("Anyone who opens it can vote once, without signing in.", without);
        Assert.DoesNotContain("id=\"pollShareUrl\"", without);
        Assert.Contains("Send to More People", without);          // part A, on a sent poll
        var with = await DomainGuideScreens595Tests.RenderWebAsync("~/Views/Polls/Preview.cshtml", survey, Data("https://www.example.test/Poll/Open/abcdefghjkmn"));
        Assert.Contains("<input type=\"text\" class=\"form-control\" id=\"pollShareUrl\" value=\"https://www.example.test/Poll/Open/abcdefghjkmn\" readonly aria-label=\"Share link for this poll\" />", with);
        Assert.Contains("id=\"copyPollShareUrl\"", with);
        Assert.Contains("Turn Off This Link", with);
        Assert.Contains("Open the Voting Page", with);
        Assert.Contains("<script nonce=\"render595\">", with);
        Assert.DoesNotContain("Create a Share Link", with);
        Write("share-card.html", "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            "<link href=\"https://cdn.jsdelivr.net/npm/bootstrap@5.3.0/dist/css/bootstrap.min.css\" rel=\"stylesheet\">" +
            "<link href=\"https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.6.0/css/all.min.css\" rel=\"stylesheet\">" +
            "</head><body style=\"background:#f4f6fb\"><main class=\"container py-4\" style=\"max-width:900px\">" + with + "</main></body></html>");
    }

    // For the eye only: written when a folder is named.
    private static void Write(string name, string html)
    {
        var folder = Environment.GetEnvironmentVariable("POLL_SHARE_SCREENS_OUT");
        if (!string.IsNullOrEmpty(folder)) File.WriteAllText(Path.Combine(folder, name), html);
    }

    private static async Task<(int SurveyId, int QuestionId, int FirstOption, int SecondOption)> SeedPollAsync(IPRODbContext db, int agentId)
    {
        var survey = new PollSurvey { AgentUserId = agentId, Title = "When was pickleball invented?", Subject = "Do you have the answer", IntroText = "A quick one." };
        db.Add(survey);
        await db.SaveChangesAsync();
        var question = new PollQuestion { PollSurveyId = survey.Id, Text = "When was pickleball invented?", SortOrder = 1 };
        db.Add(question);
        await db.SaveChangesAsync();
        var first = new PollOption { PollQuestionId = question.Id, Text = "1955", SortOrder = 1 };
        var second = new PollOption { PollQuestionId = question.Id, Text = "1965", SortOrder = 2 };
        db.AddRange(first, second);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (survey.Id, question.Id, first.Id, second.Id);
    }

    // The adviser's poll screens; the page reads the app's own address from configuration.
    private static PollsController Polls(IPRODbContext db, int agentId)
    {
        var controller = Lock583.Prepare(new PollsController(db, new ClientService(new UnitOfWork(db), db), new Lock583.GrantAll(), null!),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(Lock583.Config);
        controller.HttpContext.RequestServices = services.BuildServiceProvider();
        return controller;
    }

    // Someone with the link and no sign-in; `votedIn` is the cookie a browser carries after voting.
    private static PollVoteController Visitor(IPRODbContext db, int? votedIn = null)
    {
        var controller = Lock583.Prepare(new PollVoteController(db));
        if (votedIn is { } id) controller.HttpContext.Request.Headers.Cookie = $"{PollVoteCookies.Name}={id}";
        return controller;
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
