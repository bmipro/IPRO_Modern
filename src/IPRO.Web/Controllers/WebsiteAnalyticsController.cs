using System.Security.Claims;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class WebsiteAnalyticsController : Controller
{
    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public WebsiteAnalyticsController(IPRODbContext db, IPackageEntitlementService entitlements)
    {
        _db = db;
        _entitlements = entitlements;
    }

    public async Task<IActionResult> Index(int days = 30)
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.VisitorTracking);
        if (!access.IsIncluded)
        {
            TempData["Error"] = access.UpgradeMessage;
            return RedirectToAction("Index", "Billing");
        }

        days = days is 7 or 30 or 90 ? days : 30;
        var website = await _db.AgentWebsites.AsNoTracking().FirstOrDefaultAsync(w => w.AgentUserId == AgentId);
        if (website == null)
        {
            TempData["Error"] = "Create your website before opening analytics.";
            return RedirectToAction("Index", "Website");
        }

        // 683 (audit 2026-11-26, W08-16): the chart's days were UTC days (a Vancouver adviser's visits after 4 p.m.
        // counted under the next day) and a day with no views had no bar at all. The period is now the adviser's own
        // days: today and the days before it, each from local midnight, and every day of it has a bar, zero or not.
        var agentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        var today = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, agentTimeZone).Date;
        var firstDay = today.AddDays(-(days - 1));
        var cutoff = AgentTimeZoneHelper.ToUtc(firstDay, agentTimeZone);
        // The prior period is as long as this one so far (whole days plus today's part), so "vs prior period" compares
        // like with like at any hour of the day.
        var previousCutoff = cutoff - (DateTime.UtcNow - cutoff);
        var query = _db.WebsitePageViews.AsNoTracking()
            .Where(v => v.AgentWebsiteId == website.Id && v.CreatedAt >= cutoff);

        var totalViews = await query.CountAsync();
        var uniqueVisitors = await query.Select(v => v.VisitorHash).Distinct().CountAsync();
        var previousViews = await _db.WebsitePageViews.AsNoTracking()
            .CountAsync(v => v.AgentWebsiteId == website.Id && v.CreatedAt >= previousCutoff && v.CreatedAt < cutoff);
        var leads = await _db.WebsiteLeads.AsNoTracking()
            .CountAsync(l => l.AgentWebsiteId == website.Id && l.CreatedAt >= cutoff);

        // The database cannot group by the adviser's day, so the period's views come back as their time and visitor
        // only (two columns, read through the AgentWebsiteId + CreatedAt index) and are counted here.
        var viewTimes = await query
            .Select(v => new { v.CreatedAt, v.VisitorHash })
            .ToListAsync();
        var zone = AgentLocalTime.Zone(agentTimeZone);
        var byDay = viewTimes
            .GroupBy(v => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(v.CreatedAt, DateTimeKind.Utc), zone).Date)
            .ToDictionary(group => group.Key, group => (Views: group.Count(), Visitors: group.Select(v => v.VisitorHash).Distinct().Count()));
        var daily = Enumerable.Range(0, days)
            .Select(offset => firstDay.AddDays(offset))
            .Select(day => byDay.TryGetValue(day, out var point)
                ? new WebsiteAnalyticsDailyPoint(day, point.Views, point.Visitors)
                : new WebsiteAnalyticsDailyPoint(day, 0, 0))
            .ToList();

        var topPagesRaw = await query
            .GroupBy(v => v.Path)
            .Select(group => new
            {
                Label = group.Key,
                Views = group.Count(),
                Visitors = group.Select(v => v.VisitorHash).Distinct().Count()
            })
            .OrderByDescending(item => item.Views)
            .Take(10)
            .ToListAsync();
        var topPages = topPagesRaw
            .Select(item => new WebsiteAnalyticsBreakdown(item.Label, item.Views, item.Visitors))
            .ToList();

        var referrersRaw = await query
            .GroupBy(v => v.ReferrerHost)
            .Select(group => new
            {
                Label = group.Key,
                Views = group.Count(),
                Visitors = group.Select(v => v.VisitorHash).Distinct().Count()
            })
            .OrderByDescending(item => item.Views)
            .Take(10)
            .ToListAsync();
        var referrers = referrersRaw
            .Select(item => new WebsiteAnalyticsBreakdown(string.IsNullOrEmpty(item.Label) ? "Direct / unknown" : item.Label, item.Views, item.Visitors))
            .ToList();

        var domainsRaw = await query
            .GroupBy(v => v.SourceDomain)
            .Select(group => new
            {
                Label = group.Key,
                Views = group.Count(),
                Visitors = group.Select(v => v.VisitorHash).Distinct().Count()
            })
            .OrderByDescending(item => item.Views)
            .ToListAsync();
        var domains = domainsRaw
            .Select(item => new WebsiteAnalyticsBreakdown(item.Label, item.Views, item.Visitors))
            .ToList();

        return View(new WebsiteAnalyticsViewModel
        {
            PeriodDays = days,
            TotalViews = totalViews,
            UniqueVisitors = uniqueVisitors,
            Leads = leads,
            ConversionRate = totalViews == 0 ? 0 : Math.Round(leads * 100m / totalViews, 1),
            ViewChangePercent = previousViews == 0
                ? totalViews == 0 ? 0 : 100
                : Math.Round((totalViews - previousViews) * 100m / previousViews, 1),
            DailyViews = daily,
            TopPages = topPages,
            Referrers = referrers,
            Domains = domains
        });
    }
}
