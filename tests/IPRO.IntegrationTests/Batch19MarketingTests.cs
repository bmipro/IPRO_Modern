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
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 19, group A: newsletters, e-cards, campaigns, the marketing calendar.
// W05-16  "Schedule for later" with no date (read as the year 1) or a time gone by is refused, not sent at once.
// W05-17  the Marketing Calendar opens this month for a month or year out of range instead of an error page.
// W05-21  a campaign's enrollments page 50 at a time, active ones first, so every one can be stopped.
// W05-25  the newsletter's Edit page reads its state and totals from its sends, not the unwritten fields.
// W05-27  an e-card design that is no longer offered sends the form back instead of the first design.
// W05-28  a blank Edition is titled with the adviser's month.
// (W05-18 and W11-08 were already fixed in batch 17: AgentLocalTime.ToUtc, D01-15 and W03-16.)
public class Batch19MarketingTests
{
    // ============================================================================================ W05-16 ==

    [Fact]
    public void A_time_for_later_must_be_a_real_time_that_has_not_gone_by()
    {
        var now = new DateTime(2026, 12, 4, 15, 0, 0, DateTimeKind.Utc);   // 10:00 a.m. Eastern
        const string eastern = AgentTimeZoneHelper.DefaultTimeZone;

        Assert.False(AgentTimeZoneHelper.IsLaterThanNow(default, eastern, now));                          // the box emptied
        Assert.False(AgentTimeZoneHelper.IsLaterThanNow(new DateTime(2026, 12, 4, 9, 0, 0), eastern, now)); // an hour ago
        Assert.True(AgentTimeZoneHelper.IsLaterThanNow(new DateTime(2026, 12, 4, 10, 0, 0), eastern, now)); // this minute still counts
        Assert.True(AgentTimeZoneHelper.IsLaterThanNow(new DateTime(2026, 12, 4, 11, 0, 0), eastern, now)); // an hour from now
    }

    [Fact]
    public async Task An_e_card_scheduled_for_later_with_no_date_or_a_past_date_comes_back_and_nothing_is_made()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, UniqueName("b19c"), $"{Guid.NewGuid():N}@example.test");
        await using var db = testDb.CreateContext();
        db.Add(new ECardDesign { Key = "b19-birthday", Name = "Birthday", Occasion = "Birthday", IsActive = true, SortOrder = 1 });
        var client = new Client { AgentUserId = agentId, FirstName = "Avery", LastName = "Stone", Email = "avery.b19@example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        var noDate = Cards(db, agentId);
        Assert.IsType<ViewResult>(await noDate.Create("b19-birthday", "Happy birthday", "Many happy returns.", new[] { client.Id }, default, false));
        Assert.Equal(AgentTimeZoneHelper.ChooseALaterTime, noDate.TempData["Error"]);
        var posted = Assert.IsType<PostedSend>((object)noDate.ViewBag.Posted);
        Assert.Equal(("b19-birthday", "Happy birthday"), (posted.Design, posted.Subject));

        var yesterday = Cards(db, agentId);
        var pastLocal = DateTime.SpecifyKind(DateTime.UtcNow.AddDays(-1), DateTimeKind.Unspecified);
        Assert.IsType<ViewResult>(await yesterday.Create("b19-birthday", "Happy birthday", "Many happy returns.", new[] { client.Id }, pastLocal, false));
        Assert.Equal(AgentTimeZoneHelper.ChooseALaterTime, yesterday.TempData["Error"]);
        Assert.False(await db.ECards.AnyAsync());

        // A real time ahead is scheduled as before.
        var ahead = Cards(db, agentId);
        var nextWeek = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(7).AddHours(9), DateTimeKind.Unspecified);
        Assert.IsType<RedirectToActionResult>(await ahead.Create("b19-birthday", "Happy birthday", "Many happy returns.", new[] { client.Id }, nextWeek, false));
        Assert.Null(ahead.TempData["Error"]);
        db.ChangeTracker.Clear();
        var card = Assert.Single(await db.ECards.AsNoTracking().ToListAsync());
        Assert.True(card.ScheduledAt > DateTime.UtcNow.AddDays(6));
    }

    [Fact]
    public async Task A_newsletter_scheduled_with_no_date_is_refused_and_no_send_is_made()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, UniqueName("b19n"), $"{Guid.NewGuid():N}@example.test");
        await using var db = testDb.CreateContext();
        var newsletter = new NewsLetter { AgentUserId = agentId, Subject = "December news", HtmlBody = "<p>Hello</p>" };
        db.NewsLetters.Add(newsletter);
        await db.SaveChangesAsync();

        var controller = Newsletters(db, agentId);
        Assert.IsType<RedirectToActionResult>(await controller.Schedule(newsletter.Id, default));
        Assert.Equal(AgentTimeZoneHelper.ChooseALaterTime, controller.TempData["Error"]);
        Assert.Null(controller.TempData["Success"]);
        Assert.False(await db.NewsLetterSends.AnyAsync());
    }

    [Fact]
    public async Task An_e_letter_scheduled_for_later_with_no_date_comes_back_and_nothing_is_made()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, UniqueName("b19l"), $"{Guid.NewGuid():N}@example.test");
        await using var db = testDb.CreateContext();
        var client = new Client { AgentUserId = agentId, FirstName = "Rowan", LastName = "Hale", Email = "rowan.b19@example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        var letters = Lock583.Prepare(new ELettersController(db, new Lock583.GrantAll(), null!), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
        Assert.IsType<ViewResult>(await letters.Create("welcome", "Hello", "Dear client", new[] { client.Id }, default, false));
        Assert.Equal(AgentTimeZoneHelper.ChooseALaterTime, letters.TempData["Error"]);
        Assert.False(await db.ELetters.AnyAsync());
    }

    // ============================================================================================ W05-17 ==

    [Theory]
    [InlineData(2026, 13)]
    [InlineData(2026, 0)]
    [InlineData(0, 5)]
    [InlineData(9999, 12)]
    [InlineData(null, -3)]
    public async Task A_marketing_calendar_month_or_year_out_of_range_opens_this_month(int? year, int? month)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, UniqueName("b19k"), $"{Guid.NewGuid():N}@example.test");
        await using var db = testDb.CreateContext();
        var controller = Lock583.Prepare(new MarketingCalendarController(db), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));

        Assert.IsType<ViewResult>(await controller.Index(year, month));
        var today = (DateTime)controller.ViewBag.Today;
        Assert.Equal(new DateTime(today.Year, today.Month, 1), (DateTime)controller.ViewBag.MonthStart);
    }

    [Fact]
    public async Task A_marketing_calendar_month_in_range_still_opens_that_month()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, UniqueName("b19k"), $"{Guid.NewGuid():N}@example.test");
        await using var db = testDb.CreateContext();
        var controller = Lock583.Prepare(new MarketingCalendarController(db), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));

        Assert.IsType<ViewResult>(await controller.Index(2100, 12));
        Assert.Equal(new DateTime(2100, 12, 1), (DateTime)controller.ViewBag.MonthStart);
        Assert.Equal(new DateTime(2101, 1, 1), (DateTime)controller.ViewBag.NextMonth);
    }

    // ============================================================================================ W05-21 ==

    [Fact]
    public async Task Every_enrollment_of_a_large_campaign_can_be_reached_and_the_active_ones_come_first()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, UniqueName("b19e"), $"{Guid.NewGuid():N}@example.test");
        await using var db = testDb.CreateContext();
        var campaign = new DripCampaign { AgentUserId = agentId, Name = "Welcome series", IsActive = true };
        db.Add(campaign);
        var many = new Client { AgentUserId = agentId, FirstName = "Many", LastName = "Done", Email = "many.b19@example.test" };
        var target = new Client { AgentUserId = agentId, FirstName = "Target", LastName = "Active", Email = "target.b19@example.test" };
        db.Clients.AddRange(many, target);
        await db.SaveChangesAsync();
        var start = DateTime.UtcNow.AddDays(-30);
        // The active one is the OLDEST: by start date alone it is the 56th row, past the first 50.
        db.Add(Enrollment(agentId, campaign.Id, target.Id, DripCampaignEnrollmentStatus.Active, start));
        for (var i = 1; i <= 55; i++)
            db.Add(Enrollment(agentId, campaign.Id, many.Id, DripCampaignEnrollmentStatus.Completed, start.AddMinutes(i)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var first = Campaigns(db, agentId);
        var firstPage = Assert.IsType<CampaignDetailsViewModel>(Assert.IsType<ViewResult>(await first.Details(campaign.Id)).Model);
        Assert.Equal(CampaignsController.EnrollmentsAPage, firstPage.Enrollments.Count);
        Assert.Equal(target.Id, firstPage.Enrollments[0].ClientId);   // the one Stop applies to, at the top
        Assert.Equal(2, (int)first.ViewBag.EnrollmentPages);
        Assert.Equal(56, (int)first.ViewBag.EnrollmentCount);

        var second = Campaigns(db, agentId);
        var secondPage = Assert.IsType<CampaignDetailsViewModel>(Assert.IsType<ViewResult>(await second.Details(campaign.Id, 2)).Model);
        Assert.Equal(6, secondPage.Enrollments.Count);
        Assert.Equal(2, (int)second.ViewBag.EnrollmentPage);
        Assert.Empty(secondPage.Enrollments.Select(e => e.Id).Intersect(firstPage.Enrollments.Select(e => e.Id)));

        // A page past the end shows the last page.
        var beyond = Campaigns(db, agentId);
        Assert.IsType<ViewResult>(await beyond.Details(campaign.Id, 99));
        Assert.Equal(2, (int)beyond.ViewBag.EnrollmentPage);
    }

    [Fact]
    public void The_enrollment_list_has_a_pager()
    {
        var view = Read(@"src\IPRO.Web\Views\Campaigns\Details.cshtml");
        Assert.Contains("<nav class=\"mt-3\" aria-label=\"Enrollment pages\">", view);
        Assert.Contains("?enrollmentPage={target}", view);
    }

    // ============================================================================================ W05-25 ==

    [Fact]
    public async Task The_newsletter_edit_page_reads_its_state_and_totals_from_its_sends()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, UniqueName("b19s"), $"{Guid.NewGuid():N}@example.test");
        await using var db = testDb.CreateContext();
        // The newsletter's own fields are as the code leaves them after a send: Draft, nothing counted.
        var newsletter = new NewsLetter { AgentUserId = agentId, Subject = "November news", HtmlBody = "<p>Hello</p>", Status = NewsLetterStatus.Draft };
        db.NewsLetters.Add(newsletter);
        await db.SaveChangesAsync();
        var sentAt = DateTime.UtcNow.AddDays(-2);
        var send = new NewsLetterSend { NewsLetterId = newsletter.Id, AgentUserId = agentId, Status = NewsLetterSendStatus.Sent, ScheduledAt = sentAt, SentAt = sentAt, TotalRecipients = 4, TotalSent = 3 };
        db.NewsLetterSends.Add(send);
        await db.SaveChangesAsync();
        for (var i = 0; i < 4; i++)
        {
            db.NewsLetterRecipients.Add(new NewsLetterRecipient
            {
                NewsLetterId = newsletter.Id, NewsLetterSendId = send.Id, Email = $"reader{i}.b19@example.test", RecipientName = $"Reader {i}",
                Status = i < 3 ? NewsLetterRecipientStatus.Sent : NewsLetterRecipientStatus.Failed,
                SentAt = i < 3 ? sentAt.AddMinutes(i) : null
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = Newsletters(db, agentId);
        Assert.IsType<ViewResult>(await controller.Edit(newsletter.Id));
        var summary = Assert.IsType<NewsletterSendSummary>((object)controller.ViewBag.SendSummary);
        Assert.Equal("Sent", summary.State);
        Assert.Equal(3, summary.Emailed);
        Assert.Equal(1, summary.Sends);
        Assert.NotNull(summary.LastEmailedAtUtc);

        // A newsletter never sent is a draft.
        var fresh = new NewsLetter { AgentUserId = agentId, Subject = "Fresh", HtmlBody = "<p>New</p>" };
        db.NewsLetters.Add(fresh);
        await db.SaveChangesAsync();
        Assert.Equal(NewsletterSendSummary.Draft, await NewsletterSendSummary.ForAsync(db, fresh.Id, agentId));
        // Another adviser asking about it sees nothing of it.
        Assert.Equal(NewsletterSendSummary.Draft, await NewsletterSendSummary.ForAsync(db, newsletter.Id, agentId + 1000));
    }

    [Fact]
    public void The_edit_page_no_longer_reads_the_newsletters_own_status_and_totals()
    {
        var view = Read(@"src\IPRO.Web\Views\Newsletter\Edit.cshtml");
        Assert.Contains("<div class=\"display-6 fw-bold text-success\">@sendSummary.Emailed</div>", view);
        Assert.Contains(">@sendSummary.State</span>", view);
        Assert.DoesNotContain("@Model.TotalSent", view);
        Assert.DoesNotContain("@Model.TotalRecipients", view);
        Assert.DoesNotContain(">@Model.Status</span>", view);
    }

    // ============================================================================================ W05-27 ==

    [Fact]
    public async Task An_e_card_whose_design_is_no_longer_offered_comes_back_and_no_other_design_is_sent()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, UniqueName("b19d"), $"{Guid.NewGuid():N}@example.test");
        await using var db = testDb.CreateContext();
        db.AddRange(
            new ECardDesign { Key = "b19-birthday", Name = "Birthday", Occasion = "Birthday", IsActive = true, SortOrder = 1 },
            new ECardDesign { Key = "b19-sympathy", Name = "Sympathy", Occasion = "Sympathy", IsActive = false, SortOrder = 2 });
        var client = new Client { AgentUserId = agentId, FirstName = "Blake", LastName = "Moss", Email = "blake.b19@example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        // Retired while the page was open.
        var retired = Cards(db, agentId);
        Assert.IsType<ViewResult>(await retired.Create("b19-sympathy", "With sympathy", "Thinking of you.", new[] { client.Id }, default, true));
        Assert.Equal("The design you picked is no longer offered. Pick another design and send again.", retired.TempData["Error"]);
        var posted = Assert.IsType<PostedSend>((object)retired.ViewBag.Posted);
        Assert.Equal(("b19-sympathy", "With sympathy", "Thinking of you."), (posted.Design, posted.Subject, posted.Text));
        Assert.Equal(new[] { client.Id }, posted.ClientIds.ToArray());

        // Never existed.
        var unknown = Cards(db, agentId);
        Assert.IsType<ViewResult>(await unknown.Create("no-such-design", "Hello", "Hi.", new[] { client.Id }, default, true));
        Assert.Equal("The design you picked is no longer offered. Pick another design and send again.", unknown.TempData["Error"]);

        Assert.False(await db.ECards.AnyAsync());   // the birthday card did not go in its place
    }

    // ============================================================================================ W05-28 ==

    [Fact]
    public void A_blank_edition_is_titled_with_the_advisers_month()
    {
        var agent = new AgentUser { FirstName = "Morgan", LastName = "Reid", Email = "morgan.b19@example.test", DomainName = "b19-reid", TimeZone = AgentTimeZoneHelper.DefaultTimeZone };
        var lateOnTheThirtieth = new DateTime(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc);   // 8 p.m. Eastern on 30 November

        var html = NewsletterHtmlComposer.Wrap(new NewsLetter { HtmlBody = "<p>News</p>" }, agent, "https://app.example.test", siteHost: "www.example.com", nowUtc: lateOnTheThirtieth);

        Assert.Contains($"{new DateTime(2026, 11, 1):MMMM yyyy} Newsletter", html);
        Assert.DoesNotContain($"{new DateTime(2026, 12, 1):MMMM yyyy} Newsletter", html);
        // An Edition the adviser typed is used as it is.
        Assert.Contains("Holiday Edition", NewsletterHtmlComposer.Wrap(new NewsLetter { Edition = "Holiday Edition", HtmlBody = "<p>News</p>" }, agent, "https://app.example.test", siteHost: "www.example.com", nowUtc: lateOnTheThirtieth));
    }

    [Fact]
    public void The_edition_boxes_suggest_the_advisers_month()
    {
        var create = Read(@"src\IPRO.Web\Views\Newsletter\Create.cshtml");
        var edit = Read(@"src\IPRO.Web\Views\Newsletter\Edit.cshtml");
        Assert.Contains("placeholder=\"@((ViewBag.AgentNow as DateTime? ?? DateTime.UtcNow).ToString(\"MMMM yyyy\")) Newsletter\"", create);
        Assert.Contains("placeholder=\"@agentNow.ToString(\"MMMM yyyy\") Newsletter\"", edit);
        foreach (var view in new[] { create, edit })
            Assert.DoesNotContain("placeholder=\"@DateTime.UtcNow.ToString(\"MMMM yyyy\") Newsletter\"", view);
    }

    // ---------------------------------------------------------------- harness

    private static string UniqueName(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..16];

    // The dispatcher is never reached: these tests stop at a refusal or schedule for later.
    private static ECardsController Cards(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new ECardsController(db, new Lock583.GrantAll(), null!), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));

    private static CampaignsController Campaigns(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new CampaignsController(db, new Lock583.GrantAll(), null!, null!), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));

    // Edit and Schedule send nothing: no dispatcher, mailer or AI service is needed.
    private static NewsletterController Newsletters(IPRODbContext db, int agentId)
    {
        var uow = new UnitOfWork(db);
        var configuration = new ConfigurationBuilder().Build();
        var consent = new EmailConsentService(db, configuration, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        return Lock583.Prepare(new NewsletterController(new NewsLetterService(uow, consent, db), new ClientService(uow, db), new Lock583.GrantAll(), uow, db,
                null!, null!, null!, null!, consent, configuration, NullLogger<NewsletterController>.Instance),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
    }

    private static DripCampaignEnrollment Enrollment(int agentId, int campaignId, int clientId, DripCampaignEnrollmentStatus status, DateTime startedAt) => new()
    {
        AgentUserId = agentId,
        DripCampaignId = campaignId,
        ClientId = clientId,
        Status = status,
        NextStepIndex = 0,
        StartedAt = startedAt,
        NextSendAt = startedAt.AddDays(1),
        UnsubscribeToken = Guid.NewGuid().ToString("N")
    };

    private static string Read(string relative) => Lock583.Read(relative);
}
