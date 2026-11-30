using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 462(c) (2026-09-09). The Marketing Calendar placed events on the calendar date of their UTC
// timestamp, while Email Activity and every other portal page show the agent's local time. A
// newsletter sent at 22:30 Pacific on the 9th sat on the 10th; a post at 21:00 on September 30
// fell off September altogether. Events now sit on the agent's local date, and the month is
// bounded by local midnights.
public class MarketingCalendarTimeZoneTests
{
    private const string Pacific = "(GMT-08:00) Pacific Time (US & Canada)";

    [Fact]
    public async Task Events_sit_on_the_agents_local_date_not_the_utc_date()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, Pacific);

        // 05:30 UTC on the 10th is 22:30 on the 9th in Pacific time (September: UTC-7).
        await SeedNewsletterSendAsync(db, agentId, "Late-evening newsletter", new DateTime(2026, 9, 10, 5, 30, 0, DateTimeKind.Utc));

        var september = await ListAsync(db, agentId, 2026, 9);
        var newsletter = Assert.Single(september);
        Assert.Equal("Newsletter", newsletter.Type);
        Assert.Equal(new DateTime(2026, 9, 9), newsletter.Date);
    }

    [Fact]
    public async Task The_month_is_bounded_by_local_midnight_not_utc_midnight()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, Pacific);

        // 04:00 UTC on October 1 is 21:00 on September 30 Pacific: a September post.
        await SeedSocialPostAsync(db, agentId, "Last post of the month", new DateTime(2026, 10, 1, 4, 0, 0, DateTimeKind.Utc));
        // 05:00 UTC on October 1 is 22:00 on September 30 Pacific: a September campaign send.
        await SeedCampaignSendAsync(db, agentId, "Welcome series", new DateTime(2026, 10, 1, 5, 0, 0, DateTimeKind.Utc));
        // 03:00 UTC on September 1 is 20:00 on August 31 Pacific: not a September event at all.
        await SeedNewsletterSendAsync(db, agentId, "August newsletter", new DateTime(2026, 9, 1, 3, 0, 0, DateTimeKind.Utc));

        var september = await ListAsync(db, agentId, 2026, 9);
        Assert.Equal(new[] { "Campaign", "Social" }, september.Select(e => e.Type).OrderBy(t => t).ToArray());
        Assert.All(september, e => Assert.Equal(new DateTime(2026, 9, 30), e.Date));

        var august = await ListAsync(db, agentId, 2026, 8);
        var newsletter = Assert.Single(august);
        Assert.Equal("Newsletter", newsletter.Type);
        Assert.Equal(new DateTime(2026, 8, 31), newsletter.Date);

        Assert.Empty(await ListAsync(db, agentId, 2026, 10));
    }

    // 638 (found 2026-11-20 checking DOCS/24): a cancelled newsletter kept its place on the calendar as though it would
    // still go out, and a social post's "Schedule for" date (a plain date, no time) was read as UTC midnight and so
    // showed the day before in every Canadian zone.
    [Fact]
    public async Task A_cancelled_newsletter_is_left_off_and_a_planned_post_shows_on_the_date_picked()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, Pacific);

        var cancelled = new NewsLetter { AgentUserId = agentId, Subject = "Cancelled one", Status = NewsLetterStatus.Draft };
        db.NewsLetters.Add(cancelled);
        await db.SaveChangesAsync();
        db.NewsLetterSends.Add(new NewsLetterSend
        {
            NewsLetterId = cancelled.Id, AgentUserId = agentId,
            Status = NewsLetterSendStatus.Cancelled, ScheduledAt = new DateTime(2026, 11, 12, 15, 0, 0, DateTimeKind.Utc)
        });
        db.SocialPostDrafts.Add(new SocialPostDraft
        {
            AgentUserId = agentId, Topic = "Planned post", Body = "Soon.", Status = SocialPostStatus.Draft,
            ScheduledAt = new DateTime(2026, 11, 20)   // what the "Schedule for" date box posts
        });
        await db.SaveChangesAsync();

        var november = await ListAsync(db, agentId, 2026, 11);
        var post = Assert.Single(november);
        Assert.Equal(("Social", new DateTime(2026, 11, 20)), (post.Type, post.Date));
    }

    // 683 (W05-15): each view of a month loaded every newsletter send the adviser ever made (each with its whole
    // newsletter, the email's full HTML), every dated social post with its text, and the month's campaign sends
    // each with its step's whole email, all tracked, to draw one month. The month is asked for in SQL now and only
    // the values the page shows are read: the same events, and nothing left loaded behind them.
    [Fact]
    public async Task A_month_shows_its_own_events_and_loads_no_newsletter_post_or_campaign_to_do_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, Pacific);
        var otherId = await SeedAgentAsync(db, Pacific);

        // March.
        await SeedNewsletterSendAsync(db, agentId, "March newsletter", new DateTime(2026, 3, 10, 18, 0, 0, DateTimeKind.Utc));
        await SeedSocialPostAsync(db, agentId, "March post", new DateTime(2026, 3, 11, 18, 0, 0, DateTimeKind.Utc));
        await SeedCampaignSendAsync(db, agentId, "March series", new DateTime(2026, 3, 12, 18, 0, 0, DateTimeKind.Utc));
        // September: one of each that has gone out, a newsletter still waiting for its time, a post planned for a date.
        await SeedNewsletterSendAsync(db, agentId, "September newsletter", new DateTime(2026, 9, 15, 18, 0, 0, DateTimeKind.Utc));
        await SeedSocialPostAsync(db, agentId, "September post", new DateTime(2026, 9, 16, 18, 0, 0, DateTimeKind.Utc));
        await SeedCampaignSendAsync(db, agentId, "September series", new DateTime(2026, 9, 17, 18, 0, 0, DateTimeKind.Utc));
        var waiting = new NewsLetter { AgentUserId = agentId, Subject = "Waiting newsletter", Status = NewsLetterStatus.Draft };
        db.NewsLetters.Add(waiting);
        await db.SaveChangesAsync();
        db.NewsLetterSends.Add(new NewsLetterSend
        {
            NewsLetterId = waiting.Id, AgentUserId = agentId,
            Status = NewsLetterSendStatus.Scheduled, ScheduledAt = new DateTime(2026, 9, 25, 18, 0, 0, DateTimeKind.Utc)
        });
        db.SocialPostDrafts.Add(new SocialPostDraft
        {
            AgentUserId = agentId, Topic = "Planned post", Body = "Soon.", Status = SocialPostStatus.Draft, ScheduledAt = new DateTime(2026, 9, 20)
        });
        // A draft with no date at all is on no month.
        db.SocialPostDrafts.Add(new SocialPostDraft { AgentUserId = agentId, Topic = "Undated draft", Body = "One day." });
        await db.SaveChangesAsync();
        // Another adviser's September is their own.
        await SeedNewsletterSendAsync(db, otherId, "Their newsletter", new DateTime(2026, 9, 15, 18, 0, 0, DateTimeKind.Utc));
        await SeedSocialPostAsync(db, otherId, "Their post", new DateTime(2026, 9, 16, 18, 0, 0, DateTimeKind.Utc));
        await SeedCampaignSendAsync(db, otherId, "Their series", new DateTime(2026, 9, 17, 18, 0, 0, DateTimeKind.Utc));
        db.ChangeTracker.Clear();

        var september = await ListAsync(db, agentId, 2026, 9);

        Assert.Equal(new[]
        {
            ("Newsletter", new DateTime(2026, 9, 15), "September newsletter"),
            ("Social", new DateTime(2026, 9, 16), "September post"),
            ("Campaign", new DateTime(2026, 9, 17), "September series: sent to 1"),
            ("Social", new DateTime(2026, 9, 20), "Planned post"),
            ("Newsletter", new DateTime(2026, 9, 25), "Waiting newsletter")
        }, september.Select(e => (e.Type, e.Date, e.Title)).ToArray());

        // Nothing of the adviser's history is left loaded in the request: before, every send, every newsletter, every
        // dated post and the month's steps and campaigns were.
        Assert.Empty(db.ChangeTracker.Entries<NewsLetterSend>());
        Assert.Empty(db.ChangeTracker.Entries<NewsLetter>());
        Assert.Empty(db.ChangeTracker.Entries<SocialPostDraft>());
        Assert.Empty(db.ChangeTracker.Entries<DripCampaignStepSend>());
        Assert.Empty(db.ChangeTracker.Entries<DripCampaignStep>());
        Assert.Empty(db.ChangeTracker.Entries<DripCampaign>());

        // The other months are as they were.
        Assert.Equal(new[] { "March newsletter", "March post", "March series: sent to 1" }, (await ListAsync(db, agentId, 2026, 3)).Select(e => e.Title).ToArray());
        Assert.Empty(await ListAsync(db, agentId, 2026, 6));
    }

    // ---- harness ------------------------------------------------------------------------------

    private static async Task<List<MarketingCalendarEvent>> ListAsync(IPRODbContext db, int agentId, int year, int month)
    {
        var controller = new MarketingCalendarController(db);
        var ctx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        var result = Assert.IsType<ViewResult>(await controller.Index(year, month));
        return Assert.IsAssignableFrom<IEnumerable<MarketingCalendarEvent>>(result.Model).ToList();
    }

    private static async Task<int> SeedAgentAsync(IPRODbContext db, string timeZone)
    {
        var rule = new BillingRule { PackageName = ($"T462-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t462-{Guid.NewGuid():N}")[..20],
            Email = $"{Guid.NewGuid():N}@example.test",
            FirstName = "Cal", LastName = "Agent", CompanyName = "Cal Co",
            DomainName = ($"t462-{Guid.NewGuid():N}")[..24],
            PackageId = rule.Id,
            TimeZone = timeZone
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task SeedNewsletterSendAsync(IPRODbContext db, int agentId, string subject, DateTime sentAtUtc)
    {
        var newsletter = new NewsLetter { AgentUserId = agentId, Subject = subject, Status = NewsLetterStatus.Sent, SentAt = sentAtUtc };
        db.NewsLetters.Add(newsletter);
        await db.SaveChangesAsync();
        db.NewsLetterSends.Add(new NewsLetterSend
        {
            NewsLetterId = newsletter.Id, AgentUserId = agentId,
            Status = NewsLetterSendStatus.Sent, ScheduledAt = sentAtUtc, SentAt = sentAtUtc
        });
        await db.SaveChangesAsync();
    }

    private static async Task SeedSocialPostAsync(IPRODbContext db, int agentId, string topic, DateTime postedAtUtc)
    {
        db.SocialPostDrafts.Add(new SocialPostDraft
        {
            AgentUserId = agentId, Topic = topic, Body = "Posted.", Status = SocialPostStatus.Posted, PostedAt = postedAtUtc
        });
        await db.SaveChangesAsync();
    }

    private static async Task SeedCampaignSendAsync(IPRODbContext db, int agentId, string name, DateTime sentAtUtc)
    {
        var campaign = new DripCampaign { AgentUserId = agentId, Name = name };
        db.DripCampaigns.Add(campaign);
        await db.SaveChangesAsync();
        var step = new DripCampaignStep { DripCampaignId = campaign.Id, Subject = "Step 1", HtmlBody = "<p>Hello</p>" };
        db.Add(step);
        var client = new Client { AgentUserId = agentId, FirstName = "Cal", LastName = "Endar", Email = $"cal-{Guid.NewGuid():N}@example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var enrollment = new DripCampaignEnrollment
        {
            AgentUserId = agentId, DripCampaignId = campaign.Id, ClientId = client.Id, UnsubscribeToken = Guid.NewGuid().ToString("N")
        };
        db.Add(enrollment);
        await db.SaveChangesAsync();
        db.DripCampaignStepSends.Add(new DripCampaignStepSend
        {
            DripCampaignEnrollmentId = enrollment.Id, DripCampaignStepId = step.Id,
            Email = client.Email, RecipientName = "Cal", SentAt = sentAtUtc
        });
        await db.SaveChangesAsync();
    }
}
