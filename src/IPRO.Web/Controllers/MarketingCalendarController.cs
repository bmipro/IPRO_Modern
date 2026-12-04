using System.Security.Claims;
using IPRO.DataAccess;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class MarketingCalendarController : Controller
{
    private readonly IPRODbContext _db;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public MarketingCalendarController(IPRODbContext db)
    {
        _db = db;
    }

    // 462(c) (2026-09-09): events sit on the agent's local date, the way Email Activity shows them.
    // Timestamps are UTC; a newsletter sent at 22:30 Pacific used to land on the next day, and one
    // sent at 21:00 on the 30th fell off the month. The month is bounded by local midnights too.
    public async Task<IActionResult> Index(int? year, int? month)
    {
        var timeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        var today = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, timeZone).Date;
        // 683 (audit 2026-11-26, W05-17): a month outside 1-12 or a year outside 2000-2100 (a mistyped or stale link)
        // threw in new DateTime or AddMonths and answered 500; such a link now opens this month, as the Calendar does
        // (W02-12).
        var validMonth = (year is null or (>= 2000 and <= 2100)) && (month is null or (>= 1 and <= 12));
        var selectedMonth = validMonth
            ? new DateTime(year.GetValueOrDefault(today.Year), month.GetValueOrDefault(today.Month), 1)
            : new DateTime(today.Year, today.Month, 1);
        var monthStart = selectedMonth.Date;
        var monthEnd = monthStart.AddMonths(1);
        var monthStartUtc = AgentTimeZoneHelper.ToUtc(monthStart, timeZone);
        var monthEndUtc = AgentTimeZoneHelper.ToUtc(monthEnd, timeZone);
        DateTime LocalDate(DateTime utc) => AgentTimeZoneHelper.FromUtc(utc, timeZone).Date;

        ViewBag.MonthStart = monthStart;
        ViewBag.PreviousMonth = monthStart.AddMonths(-1);
        ViewBag.NextMonth = monthStart.AddMonths(1);
        ViewBag.Today = today;

        var events = new List<MarketingCalendarEvent>();

        // 638 (found 2026-11-20 checking DOCS/24): a cancelled send keeps its row, and the calendar showed it on its
        // date as though it would still go out.
        //
        // 683 (W05-15): the month is asked for in SQL and only the three values the page shows are read. Every view
        // used to load every send the adviser ever made, each with its whole newsletter (the email's full HTML), to
        // keep one month of them. The SQL bounds are a day wide of the month on each side; the exact test on the
        // adviser's own date stays below, as it was.
        var fromUtc = monthStartUtc.AddDays(-1);
        var toUtc = monthEndUtc.AddDays(1);
        var newsletterSends = await _db.NewsLetterSends
            .AsNoTracking()
            .Where(s => s.AgentUserId == AgentId && s.Status != IPRO.Entities.NewsLetterSendStatus.Cancelled
                        && (s.SentAt ?? s.ScheduledAt) >= fromUtc && (s.SentAt ?? s.ScheduledAt) < toUtc)
            .Select(s => new { When = s.SentAt ?? s.ScheduledAt, s.NewsLetterId, Subject = s.NewsLetter.Subject })
            .ToListAsync();
        foreach (var send in newsletterSends)
        {
            var date = LocalDate(send.When);
            if (date < monthStart || date >= monthEnd) continue;
            events.Add(new MarketingCalendarEvent
            {
                Date = date,
                Type = "Newsletter",
                Title = send.Subject is { Length: > 0 } subject ? subject : "Newsletter",
                Url = IPRO.Utility.PortalPaths.To($"/Newsletter/Edit/{send.NewsLetterId}")
            });
        }

        // 683 (W05-15): the same for social posts (whole rows with their text, every one ever dated). A posted post
        // is an instant; "Schedule for" is a plain date, compared with the month's own dates.
        var fromDate = monthStart.AddDays(-1);
        var toDate = monthEnd.AddDays(1);
        var socialPosts = await _db.SocialPostDrafts
            .AsNoTracking()
            .Where(p => p.AgentUserId == AgentId &&
                        ((p.PostedAt != null && p.PostedAt >= fromUtc && p.PostedAt < toUtc) ||
                         (p.PostedAt == null && p.ScheduledAt != null && p.ScheduledAt >= fromDate && p.ScheduledAt < toDate)))
            .Select(p => new { p.Id, p.Topic, p.PostedAt, p.ScheduledAt })
            .ToListAsync();
        foreach (var post in socialPosts)
        {
            // 638: "Schedule for" is a plain date the adviser picked (no time, no zone); read as a UTC instant and
            // turned into local time it landed on the day before in every Canadian zone. A posted post's PostedAt is
            // a real instant and is still converted.
            var date = post.PostedAt is { } postedAt ? LocalDate(postedAt) : post.ScheduledAt!.Value.Date;
            if (date < monthStart || date >= monthEnd) continue;
            events.Add(new MarketingCalendarEvent
            {
                Date = date,
                Type = "Social",
                Title = string.IsNullOrWhiteSpace(post.Topic) ? "Social post" : post.Topic,
                Url = IPRO.Utility.PortalPaths.To($"/SocialPosts/Edit/{post.Id}")
            });
        }

        // 683 (W05-15): three values per recipient row; it used to bring the step's whole email with each one.
        var campaignSends = await _db.DripCampaignStepSends
            .AsNoTracking()
            .Where(s => s.DripCampaignStep.DripCampaign.AgentUserId == AgentId &&
                        s.SentAt != null && s.SentAt >= monthStartUtc && s.SentAt < monthEndUtc)
            .Select(s => new { SentAt = s.SentAt!.Value, s.DripCampaignStep.DripCampaignId, s.DripCampaignStep.DripCampaign.Name })
            .ToListAsync();
        foreach (var group in campaignSends.GroupBy(s => new
                 {
                     Date = LocalDate(s.SentAt),
                     s.DripCampaignId,
                     s.Name
                 }))
        {
            events.Add(new MarketingCalendarEvent
            {
                Date = group.Key.Date,
                Type = "Campaign",
                Title = $"{group.Key.Name}: sent to {group.Count()}",
                Url = IPRO.Utility.PortalPaths.To($"/Campaigns/Details/{group.Key.DripCampaignId}")
            });
        }

        return View(events.OrderBy(e => e.Date).ToList());
    }
}
