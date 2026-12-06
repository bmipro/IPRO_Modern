using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Admin.Models;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: a fifth batch of confirmed Medium findings.
//   W03-06, W12-03  a poll's totals loaded every recipient id and sent them back as one IN list
//   A01-07          the Audit Log read its whole table for every page, and printed a link for every page
//   W12-02          the cleaned-article cache counted entries, not size
//   A02-07          a setup-fee waiver ended at the end of its last day in UTC, hours early in Canada
//   A02-05          saving a changed package price paused checkout without saying so
public class FifthBatch683Tests
{
    // ---------------------------------------------------------------- W03-06, W12-03

    [Fact]
    public async Task A_polls_totals_are_counted_in_the_database_and_only_its_own_answers_count()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0306", "w0306@example.test");
        await using var db = testDb.CreateContext();
        async Task<(PollSurvey Survey, PollOption A, PollOption B)> PollAsync(string title)
        {
            var survey = new PollSurvey { AgentUserId = agentId, Title = title, Subject = title };
            db.Add(survey);
            await db.SaveChangesAsync();
            var question = new PollQuestion { PollSurveyId = survey.Id, Text = "Which?", SortOrder = 1 };
            db.Add(question);
            await db.SaveChangesAsync();
            var a = new PollOption { PollQuestionId = question.Id, Text = "A", SortOrder = 1 };
            var b = new PollOption { PollQuestionId = question.Id, Text = "B", SortOrder = 2 };
            db.AddRange(a, b);
            await db.SaveChangesAsync();
            return (survey, a, b);
        }
        async Task VoteAsync(PollSurvey survey, PollOption option, PollRecipientSource source)
        {
            var recipient = new PollRecipient { PollSurveyId = survey.Id, Source = source, Status = PollRecipientStatus.Responded, RespondedAt = DateTime.UtcNow, VoteToken = Guid.NewGuid().ToString("N") };
            db.Add(recipient);
            await db.SaveChangesAsync();
            db.Add(new PollAnswer { PollRecipientId = recipient.Id, PollQuestionId = option.PollQuestionId, PollOptionId = option.Id });
            survey.TotalResponded += 1;
            await db.SaveChangesAsync();
        }

        var (mine, a, b) = await PollAsync("Mine");
        var (other, otherA, _) = await PollAsync("Another poll");
        await VoteAsync(mine, a, PollRecipientSource.Email);
        await VoteAsync(mine, a, PollRecipientSource.Website);
        await VoteAsync(mine, b, PollRecipientSource.Website);
        await VoteAsync(other, otherA, PollRecipientSource.Email);
        // Someone who was sent the poll and has not answered counts for nothing.
        db.Add(new PollRecipient { PollSurveyId = mine.Id, Email = "silent-w0306@example.test", Status = PollRecipientStatus.Sent, SentAt = DateTime.UtcNow, VoteToken = Guid.NewGuid().ToString("N") });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var counts = await PollResultsBuilder.CountsByOptionAsync(db, mine.Id);
        Assert.Equal(2, counts[a.Id]);
        Assert.Equal(1, counts[b.Id]);
        Assert.Equal(2, counts.Count);
        Assert.Empty(await PollResultsBuilder.CountsByOptionAsync(db, mine.Id + 1000));

        // The public block's figures and the adviser's Results page read the same counts.
        var block = await PollResultsBuilder.AggregateAsync(db, await db.PollSurveys.AsNoTracking().SingleAsync(p => p.Id == mine.Id));
        Assert.Equal(new[] { 67, 33 }, Assert.Single(block.Questions).Options.Select(o => o.Percent));
        Assert.Equal(3, block.TotalResponded);
        var controller = Lock583.Prepare(new PollsController(db, new ClientService(new UnitOfWork(db), db), new Lock583.GrantAll(), null!),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
        Assert.IsType<ViewResult>(await controller.Results(mine.Id));
        var shown = Assert.IsType<Dictionary<int, int>>(controller.ViewData["AnswerCounts"]);
        Assert.Equal(2, shown[a.Id]);
        Assert.Equal(1, shown[b.Id]);

        // Neither reader loads the recipients' ids any more.
        Assert.DoesNotContain("recipientIds", Read(@"src\IPRO.Web\Infrastructure\PollResultsBuilder.cs"));
    }

    // ---------------------------------------------------------------- A01-07

    [Fact]
    public async Task The_audit_log_is_filtered_counted_and_paged_by_the_database()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var bossId = await Lock583.SeedAdminAsync(testDb, "boss");
        var staffId = await Lock583.SeedAdminAsync(testDb, "staff");
        await using var db = testDb.CreateContext();
        var start = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 1; i <= 120; i++)
            db.AdminAuditLogEntries.Add(new AdminAuditLogEntry
            {
                AdminUserId = i % 3 == 0 ? staffId : bossId, AdminUsername = i % 3 == 0 ? "staff" : "boss",
                Action = i % 10 == 0 ? "PackageEdit" : "LoginSucceeded",
                Details = i == 77 ? "Package 'IPro GOLD' pricing updated" : $"entry {i}",
                CreatedAt = start.AddHours(i)
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        AdminUsersController Screen() => Lock583.Prepare(new AdminUsersController(new UnitOfWork(db), new PasswordHasher<AdminUser>(),
                new AdminAuditLogService(new UnitOfWork(db)), new RecordingLogger().For<AdminUsersController>()),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, bossId.ToString()), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", "SuperAdmin")));
        static List<AdminAuditLogEntry> Rows(IActionResult result) => Assert.IsType<List<AdminAuditLogEntry>>(Assert.IsType<ViewResult>(result).Model);

        // Page 2 of everything: 50 rows, newest first, and nothing loaded that is not shown.
        var second = Screen();
        var rows = Rows(await second.AuditLog(page: 2));
        Assert.Equal(50, rows.Count);
        Assert.Equal("entry 70", rows[0].Details);
        Assert.Equal("entry 21", rows[^1].Details);
        Assert.Equal(3, second.ViewData["TotalPages"]);
        Assert.Equal(120, second.ViewData["TotalCount"]);
        Assert.Equal(120, second.ViewData["UnfilteredCount"]);
        Assert.Equal(false, second.ViewData["IsFiltered"]);
        Assert.Empty(db.ChangeTracker.Entries<AdminAuditLogEntry>());

        // A word in the action or in the details, whatever its case.
        var byWord = Screen();
        rows = Rows(await byWord.AuditLog(action: "  gold "));
        Assert.Equal("Package 'IPro GOLD' pricing updated", Assert.Single(rows).Details);
        Assert.Equal(1, byWord.ViewData["TotalCount"]);
        Assert.Equal(120, byWord.ViewData["UnfilteredCount"]);
        Assert.Equal(true, byWord.ViewData["IsFiltered"]);
        Assert.Equal(12, Rows(await Screen().AuditLog(action: "packageedit")).Count);

        // One admin, and a span of days (both ends included; 686: days on the SuperAdmin clock, Eastern here,
        // so 2 November starts at 05:00 UTC).
        Assert.Equal(40, Rows(await Screen().AuditLog(adminUserId: staffId)).Count);
        var days = Screen();
        rows = Rows(await days.AuditLog(from: new DateTime(2026, 11, 2), to: new DateTime(2026, 11, 3)));
        Assert.Equal(48, rows.Count);
        Assert.All(rows, r => Assert.InRange(r.CreatedAt, new DateTime(2026, 11, 2, 5, 0, 0), new DateTime(2026, 11, 4, 5, 0, 0).AddTicks(-1)));
        Assert.Equal("(GMT-05:00) Eastern Time (US & Canada)", days.ViewData["Zone"]);

        // A page past the end shows the last one.
        var past = Screen();
        rows = Rows(await past.AuditLog(page: 99));
        Assert.Equal(20, rows.Count);
        Assert.Equal(3, past.ViewData["Page"]);

        // The page prints a window of links, not one for every page.
        var view = Read(@"src\IPRO.Admin\Views\AdminUsers\AuditLog.cshtml");
        Assert.DoesNotContain("p <= (int)ViewBag.TotalPages; p++", view);
        Assert.Contains("shownPages", view);
    }

    // ---------------------------------------------------------------- W12-02

    [Fact]
    public void The_cleaned_article_cache_is_measured_in_characters_and_skips_a_very_long_text()
    {
        var marker = Guid.NewGuid().ToString("N");
        var ordinary = $"<p>An ordinary article {marker}.</p><script>alert(1)</script>";
        Assert.False(PublicArticleHtml.IsCached(ordinary));
        var cleaned = PublicArticleHtml.Clean(ordinary).ToString();
        Assert.Contains($"An ordinary article {marker}.", cleaned);
        Assert.DoesNotContain("<script", cleaned);
        Assert.True(PublicArticleHtml.IsCached(ordinary));

        // A text too long to be worth keeping is cleaned, shown, and not kept.
        var veryLong = $"<p>{marker}</p>" + string.Concat(Enumerable.Repeat("<p>All work and no play makes a long article.</p>", 6000));
        Assert.True(veryLong.Length > PublicArticleHtml.LongestCached);
        var shown = PublicArticleHtml.Clean(veryLong).ToString();
        Assert.Contains(marker, shown);
        Assert.False(PublicArticleHtml.IsCached(veryLong));

        // The whole cache: 20 million characters, about a hundred of the longest texts it keeps.
        Assert.Equal(20_000_000, PublicArticleHtml.CacheCharacters);
        Assert.Equal(200_000, PublicArticleHtml.LongestCached);
    }

    // ---------------------------------------------------------------- A02-07

    [Fact]
    public void A_setup_fee_waiver_lasts_until_its_last_day_ends_on_the_platforms_clock()
    {
        // As SuperAdmin stores it: "waived until 30 September" is the last instant of that day.
        var summer = new BillingRule { SetupFee = 200m, SetupFeeWaived = true, SetupFeeWaivedUntil = new DateTime(2026, 9, 30).AddDays(1).AddTicks(-1) };
        // 9:30 p.m. Eastern on the 30th is 01:30 UTC on 1 October: the waiver had already lapsed there.
        Assert.True(summer.IsSetupFeeWaivedOn(new DateTime(2026, 10, 1, 1, 30, 0, DateTimeKind.Utc)));
        Assert.Equal(0m, summer.EffectiveSetupFee(new DateTime(2026, 10, 1, 1, 30, 0, DateTimeKind.Utc)));
        // Decision 45 (2026-12-06): the day ends at midnight in British Columbia. 11:59 p.m. Pacific (daylight time,
        // UTC-7), then a minute past midnight there; a minute past midnight Eastern is still the 30th in Vancouver.
        Assert.True(summer.IsSetupFeeWaivedOn(new DateTime(2026, 10, 1, 4, 1, 0, DateTimeKind.Utc)));
        Assert.True(summer.IsSetupFeeWaivedOn(new DateTime(2026, 10, 1, 6, 59, 0, DateTimeKind.Utc)));
        Assert.False(summer.IsSetupFeeWaivedOn(new DateTime(2026, 10, 1, 7, 1, 0, DateTimeKind.Utc)));
        Assert.Equal(200m, summer.EffectiveSetupFee(new DateTime(2026, 10, 1, 7, 1, 0, DateTimeKind.Utc)));

        // In winter the day ends an hour later in UTC (standard time, UTC-8).
        var winter = new BillingRule { SetupFee = 200m, SetupFeeWaived = true, SetupFeeWaivedUntil = new DateTime(2026, 12, 31).AddDays(1).AddTicks(-1) };
        Assert.True(winter.IsSetupFeeWaivedOn(new DateTime(2027, 1, 1, 7, 59, 0, DateTimeKind.Utc)));
        Assert.False(winter.IsSetupFeeWaivedOn(new DateTime(2027, 1, 1, 8, 1, 0, DateTimeKind.Utc)));

        // No end date, and the switch off, are as they were.
        Assert.True(new BillingRule { SetupFee = 200m, SetupFeeWaived = true }.IsSetupFeeWaivedOn(DateTime.UtcNow));
        Assert.False(new BillingRule { SetupFee = 200m, SetupFeeWaived = false, SetupFeeWaivedUntil = DateTime.UtcNow.AddYears(1) }.IsSetupFeeWaivedOn(DateTime.UtcNow));

        // Both apps hand the rule the platform's zone at start-up.
        foreach (var program in new[] { @"src\IPRO.Web\Program.cs", @"src\IPRO.Admin\Program.cs" })
            Assert.Contains("IPRO.Entities.BillingRule.WaiverZone = IPRO.DataAccess.AgentLocalTime.Zone(app.Configuration[\"Admin:TimeZone\"]);", Read(program));
    }

    // ---------------------------------------------------------------- A02-05

    [Fact]
    public async Task Saving_a_price_that_no_longer_matches_the_PayPal_plan_says_checkout_is_paused()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var rule = new BillingRule
        {
            PackageName = "A0205 Gold", MonthlyPrice = 60m, AnnualPrice = 600m, IsActive = true,
            PayPalMonthlyPlanId = "P-MONTHLY", PayPalAnnualPlanId = "P-ANNUAL", PayPalMonthlyPlanPrice = 60m, PayPalAnnualPlanPrice = 600m
        };
        db.Add(rule);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        PackagesController Packages() => Lock583.Prepare(new PackagesController(new UnitOfWork(db), null!, new AdminAuditLogService(new UnitOfWork(db))),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", "SuperAdmin")));
        PackageEditViewModel Form(decimal monthly, decimal annual) => new()
        {
            Id = rule.Id, PackageName = "A0205 Gold", MonthlyPrice = monthly, AnnualPrice = annual, IsActive = true,
            PayPalMonthlyPlanId = "P-MONTHLY", PayPalAnnualPlanId = "P-ANNUAL"
        };

        // Nothing about the price changed: saved, and back to the list as before.
        var same = Packages();
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await same.Edit(Form(60m, 600m))).ActionName);
        Assert.Equal("Package updated.", same.TempData["Success"]);

        // The monthly price raised: saved, and the page says checkout on the package is paused, on the Edit page.
        db.ChangeTracker.Clear();
        var raised = Packages();
        var result = Assert.IsType<RedirectToActionResult>(await raised.Edit(Form(65m, 600m)));
        Assert.Equal("Edit", result.ActionName);
        Assert.Equal(rule.Id, result.RouteValues!["id"]);
        var said = Assert.IsType<string>(raised.TempData["Error"]);
        Assert.Contains("CHECKOUT ON A0205 Gold IS PAUSED", said);
        Assert.Contains("its monthly price", said);
        Assert.Equal(65m, await db.BillingRules.AsNoTracking().Where(r => r.Id == rule.Id).Select(r => r.MonthlyPrice).SingleAsync());

        // The list flags it until the plans are replaced.
        db.ChangeTracker.Clear();
        var list = Assert.IsAssignableFrom<IEnumerable<PackageListViewModel>>(Assert.IsType<ViewResult>(await Packages().Index()).Model).ToList();
        Assert.True(list.Single(p => p.Id == rule.Id).CheckoutPaused);

        // The rule itself: a plan with no recorded price is from before prices were recorded; an annual price of 0 is not sold.
        Assert.Equal(new[] { "monthly", "annual" }, PackagesController.PlanPricesBehind(new BillingRule { MonthlyPrice = 65m, AnnualPrice = 650m, PayPalMonthlyPlanPrice = 60m, PayPalAnnualPlanPrice = 600m }));
        Assert.Empty(PackagesController.PlanPricesBehind(new BillingRule { MonthlyPrice = 65m, AnnualPrice = 650m }));
        Assert.Empty(PackagesController.PlanPricesBehind(new BillingRule { MonthlyPrice = 60m, AnnualPrice = 0m, PayPalMonthlyPlanPrice = 60m, PayPalAnnualPlanPrice = 600m }));
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "IPRO.sln"))) dir = System.IO.Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return System.IO.File.ReadAllText(System.IO.Path.Combine(dir!, relative));
    }
}
