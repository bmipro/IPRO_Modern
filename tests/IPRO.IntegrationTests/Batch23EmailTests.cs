using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 23, group E: email senders, campaigns, newsletters, letters and a few helpers.
//   W06-10  e-cards and e-letters re-read the client before mailing; the newsletter loop asks consent per recipient
//   W06-20  a drip step's plain-text part is read from the untracked HTML (no /t/c/ redirects in it)
//   W05-22  the letter preview is posted, not put in the address
//   W05-23  "Share to Social" carries the opening of the text, not all of it
//   W05-24  "Draft with AI" knows the plan on the template page and on a refused post
//   S01-15  the drip job no longer mails Pending legacy Scheduler rows
//   S01-21  follow-up reminders: the longest unserved go first
//   DAT-6   the platform's daily AI log is added to in the database
//   W12-05  two overlapping first publishes end with one website
//   W12-13  a sign-up early in a month still finds last month's campaign view
//   TODO 735 (5) the preview's package card keeps cents; (6) the claim comments say what SendClaims says
// Found already fixed: W05-19 (D03-08, 5df245b9), S01-11 (5df245b9), D01-12 (W02-09, f56ed7a7).
public class Batch23EmailTests
{
    private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/129.0";

    // ---- W06-10 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_client_who_unsubscribes_while_cards_are_going_out_is_not_sent_one_later_in_the_same_pass()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        // One context throughout, as the dispatch job shares one across a pass: the clients are already held by it.
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        var clients = await SeedClientsAsync(db, agentId, "card");
        var design = new ECardDesign
        {
            Key = ($"b23e-{Guid.NewGuid():N}")[..20], Occasion = "Birthday", Name = "Simple birthday",
            ImageUrl = "/images/ecard-art/simple-birthday.jpg", Width = 540, Height = 396, IsActive = true
        };
        db.Add(design);
        var card = new ECard
        {
            AgentUserId = agentId, Occasion = design.Key, Subject = "Happy birthday", Message = "Many happy returns.",
            Status = ECardStatuses.Scheduled, ScheduledAt = DateTime.UtcNow.AddMinutes(-1), TotalRecipients = 2
        };
        db.Add(card);
        await db.SaveChangesAsync();
        foreach (var c in clients)
            db.Add(new ECardRecipient { ECardId = card.Id, ClientId = c.Id, Email = c.Email, RecipientName = c.FirstName });
        await db.SaveChangesAsync();

        var email = UnsubscribeOthers(testDb, agentId);
        await new ECardDispatcher(db, email, Consent(db), Config(), NullLogger<ECardDispatcher>.Instance).DispatchAsync(card.Id);

        var mailed = Assert.Single(email.To);
        await using var check = testDb.CreateContext();
        var skipped = await check.ECardRecipients.AsNoTracking().SingleAsync(r => r.ECardId == card.Id && r.Email != mailed);
        Assert.Equal(ECardRecipientStatuses.Failed, skipped.Status);
        Assert.Null(skipped.SentAt);
    }

    [Fact]
    public async Task A_client_who_unsubscribes_while_letters_are_going_out_is_not_sent_one_later_in_the_same_pass()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        var clients = await SeedClientsAsync(db, agentId, "letter");
        var letter = new ELetter
        {
            AgentUserId = agentId, Subject = "A note", Body = "<p>Hello</p>",
            Status = ELetterStatuses.Scheduled, ScheduledAt = DateTime.UtcNow.AddMinutes(-1), TotalRecipients = 2
        };
        db.Add(letter);
        await db.SaveChangesAsync();
        foreach (var c in clients)
            db.Add(new ELetterRecipient { ELetterId = letter.Id, ClientId = c.Id, Email = c.Email, RecipientName = c.FirstName });
        await db.SaveChangesAsync();

        var email = UnsubscribeOthers(testDb, agentId);
        await new ELetterDispatcher(db, email, Consent(db), Config(), NullLogger<ELetterDispatcher>.Instance).DispatchAsync(letter.Id);

        var mailed = Assert.Single(email.To);
        await using var check = testDb.CreateContext();
        var skipped = await check.ELetterRecipients.AsNoTracking().SingleAsync(r => r.ELetterId == letter.Id && r.Email != mailed);
        Assert.Equal(ELetterRecipientStatuses.Failed, skipped.Status);
        Assert.Null(skipped.SentAt);
    }

    [Fact]
    public async Task A_client_who_unsubscribes_while_a_newsletter_is_going_out_is_not_mailed_later_in_the_same_pass()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int agentId, sendId;
        await using (var setup = testDb.CreateContext())
        {
            agentId = await SeedAgentAsync(setup);
            await SeedClientsAsync(setup, agentId, "news");
            var newsletter = new NewsLetter { AgentUserId = agentId, Subject = "December news", HtmlBody = "<p>Hello</p>" };
            setup.NewsLetters.Add(newsletter);
            await setup.SaveChangesAsync();
            var send = new NewsLetterSend
            {
                NewsLetterId = newsletter.Id, AgentUserId = agentId, AudienceType = NewsLetterAudienceType.AllSubscribers,
                Status = NewsLetterSendStatus.Scheduled, ScheduledAt = DateTime.UtcNow.AddMinutes(-1)
            };
            setup.NewsLetterSends.Add(send);
            await setup.SaveChangesAsync();
            sendId = send.Id;
        }

        var email = UnsubscribeOthers(testDb, agentId);
        await using (var db = testDb.CreateContext())
            await new NewsLetterDispatcher(new UnitOfWork(db), db, email, Config(), NullLogger<NewsLetterDispatcher>.Instance).DispatchSendAsync(sendId);

        Assert.Single(email.To);
        await using var check = testDb.CreateContext();
        var rows = await check.NewsLetterRecipients.AsNoTracking().Where(r => r.NewsLetterSendId == sendId).ToListAsync();
        Assert.Equal(2, rows.Count);
        var skipped = Assert.Single(rows, r => r.Email != email.To[0]);
        Assert.Equal(NewsLetterRecipientStatus.Failed, skipped.Status);
        Assert.Equal("Recipient unsubscribed before this send could be completed.", skipped.FailureReason);
        Assert.Null(skipped.SentAt);
        Assert.Equal(1, (await check.NewsLetterSends.AsNoTracking().SingleAsync(s => s.Id == sendId)).TotalSent);
    }

    // ---- W06-20 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_drip_steps_plain_text_names_the_real_link_not_the_tracking_redirect()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        var campaign = new DripCampaign { AgentUserId = agentId, Name = "Welcome", IsActive = true };
        db.Add(campaign);
        await db.SaveChangesAsync();
        db.Add(new DripCampaignStep
        {
            DripCampaignId = campaign.Id, SortOrder = 0, Subject = "Our rates", DelayDays = 0,
            HtmlBody = "<p>See <a href=\"https://example.com/rates\">our rates</a> this week.</p>"
        });
        var client = new Client { AgentUserId = agentId, FirstName = "Ava", LastName = "Drip", Email = "ava.drip@example.com", IsNewsletterSubscribed = true };
        db.Add(client);
        await db.SaveChangesAsync();
        var enrollment = new DripCampaignEnrollment
        {
            AgentUserId = agentId, DripCampaignId = campaign.Id, ClientId = client.Id, Status = DripCampaignEnrollmentStatus.Active,
            NextStepIndex = 0, StartedAt = DateTime.UtcNow, NextSendAt = DateTime.UtcNow.AddMinutes(-1), UnsubscribeToken = Guid.NewGuid().ToString("N")
        };
        db.Add(enrollment);
        await db.SaveChangesAsync();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:BaseUrl"] = "https://app.example.test",
            ["Email:TrackingSigningKey"] = "batch23-test-signing-key"
        }).Build();
        var email = new TextRecorder();
        var result = await new NewsLetterDispatcher(new UnitOfWork(db), db, email, config, NullLogger<NewsLetterDispatcher>.Instance)
            .DispatchDripStepAsync(campaign.Id, 0, client.Email, "Ava Drip", enrollment.UnsubscribeToken, enrollment.Id);

        Assert.True(result!.Success);
        var sent = Assert.Single(email.Sent);
        Assert.Contains("/t/c/drip/", sent.Html);                 // the HTML's links are tracked
        Assert.NotNull(sent.Text);                                  // before: none, so the provider read the tracked HTML
        Assert.Contains("our rates (https://example.com/rates)", sent.Text);
        Assert.DoesNotContain("/t/c/", sent.Text);
        Assert.Contains("/Newsletter/Unsubscribe?token=", sent.Text);
    }

    // ---- W05-22 -----------------------------------------------------------------------------------------------

    [Fact]
    public void The_letter_preview_is_posted_with_the_anti_forgery_token_not_put_in_the_address()
    {
        var action = typeof(ELettersController).GetMethod(nameof(ELettersController.PreviewLetter))!;
        Assert.NotNull(action.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        Assert.Null(action.GetCustomAttribute<HttpGetAttribute>());

        var view = Read(@"src\IPRO.Web\Views\ELetters\Create.cshtml");
        Assert.DoesNotContain("PreviewLetter?", view);
        Assert.Contains("post.action = '/portal/ELetters/PreviewLetter';", view);
        Assert.Contains("post.target = 'letterPreview';", view);
        Assert.Contains("name=\"letterPreview\"", view);
        Assert.Contains("__RequestVerificationToken", view);
    }

    // ---- W05-23 -----------------------------------------------------------------------------------------------

    [Fact]
    public void Share_to_Social_carries_the_opening_of_a_long_text_cut_at_a_word()
    {
        var words = string.Join(" ", Enumerable.Range(0, 400).Select(i => $"word{i}"));
        var excerpt = SocialShareSeed.Excerpt(words);

        Assert.True(excerpt.Length <= SocialShareSeed.MaxLength + 3, $"the excerpt is {excerpt.Length} characters");
        Assert.EndsWith("...", excerpt);
        var kept = excerpt[..^3];
        Assert.StartsWith(kept, words);
        Assert.Equal(' ', words[kept.Length]);                     // cut between two words, never inside one

        Assert.Equal("A short note.", SocialShareSeed.Excerpt("  A short note.  "));
        Assert.Equal(string.Empty, SocialShareSeed.Excerpt(null));

        var edit = Read(@"src\IPRO.Web\Views\Newsletter\Edit.cshtml");
        Assert.Contains("SocialShareSeed.Excerpt(Model.TextBody)", edit);
        Assert.Contains("SocialShareSeed.Excerpt(StripHtml(a.Content))", edit);
        Assert.DoesNotContain("EscapeDataString(Model.TextBody", edit);
    }

    // ---- W05-24 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Draft_with_AI_knows_the_plan_on_the_template_page_and_on_a_refused_post()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        var template = new NewsLetterTemplate { Name = "Year end", Subject = "Year-end checklist", HtmlBody = "<p>Checklist</p>", TextBody = "Checklist", IsActive = true };
        db.NewsLetterTemplates.Add(template);
        await db.SaveChangesAsync();

        var fromTemplate = Newsletters(db, agentId);
        var view = Assert.IsType<ViewResult>(await fromTemplate.CreateFromTemplate(template.Id));
        Assert.Equal("Create", view.ViewName);
        Assert.True(Assert.IsType<PackageFeatureAccess>(fromTemplate.ViewData["AiAccess"]).IsIncluded);

        var refused = Newsletters(db, agentId);
        refused.ModelState.AddModelError("Subject", "Please enter a subject.");
        Assert.IsType<ViewResult>(await refused.Create(new NewsLetter { Subject = "", HtmlBody = "" }));
        Assert.True(Assert.IsType<PackageFeatureAccess>(refused.ViewData["AiAccess"]).IsIncluded);
    }

    // ---- W05-22 / W05-23 / W05-24: the parts the coordinator applied in other groups' files -------------------

    [Fact]
    public void The_card_preview_is_posted_with_the_anti_forgery_token_not_put_in_the_address()
    {
        var action = typeof(ECardsController).GetMethod(nameof(ECardsController.PreviewCard))!;
        Assert.NotNull(action.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        Assert.Null(action.GetCustomAttribute<HttpGetAttribute>());

        var view = Read(@"src\IPRO.Web\Views\ECards\Create.cshtml");
        Assert.DoesNotContain("PreviewCard?", view);
        Assert.Contains("post.action = '/portal/ECards/PreviewCard';", view);
        Assert.Contains("post.target = 'cardPreview';", view);
        Assert.Contains("name=\"cardPreview\"", view);
        Assert.Contains("__RequestVerificationToken", view);
    }

    [Fact]
    public void The_page_editors_share_button_carries_the_opening_of_the_blocks_text()
    {
        var edit = Read(@"src\IPRO.Web\Views\WebsitePages\Edit.cshtml");
        Assert.Contains("seedBody=@Uri.EscapeDataString(IPRO.Web.Infrastructure.SocialShareSeed.Excerpt(StripHtml(block.Body)))", edit);
        Assert.DoesNotContain("seedBody=@Uri.EscapeDataString(StripHtml(block.Body))", edit);
    }

    [Fact]
    public async Task Draft_with_AI_knows_the_plan_on_a_refused_article_or_social_post()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        var post = new SocialPostDraft { AgentUserId = agentId, Topic = "Tax tips", Body = "Three tips" };
        db.SocialPostDrafts.Add(post);
        await db.SaveChangesAsync();

        var article = WithAdviser(new ArticlesController(db, new GrantAll(), null!, null!), agentId);
        var shown = Assert.IsType<ViewResult>(await article.Create(new Article { Title = "" }, null));
        Assert.Equal("Create", shown.ViewName);
        Assert.True(Assert.IsType<PackageFeatureAccess>(article.ViewData["AiAccess"]).IsIncluded);

        var created = WithAdviser(new SocialPostsController(db, null!, new GrantAll()), agentId);
        Assert.IsType<ViewResult>(await created.Create(new SocialPostDraft { Topic = "Tax tips", Body = "  " }));
        Assert.True(Assert.IsType<PackageFeatureAccess>(created.ViewData["AiAccess"]).IsIncluded);

        var edited = WithAdviser(new SocialPostsController(db, null!, new GrantAll()), agentId);
        Assert.IsType<ViewResult>(await edited.Edit(new SocialPostDraft { Id = post.Id, Topic = "Tax tips", Body = "" }));
        Assert.True(Assert.IsType<PackageFeatureAccess>(edited.ViewData["AiAccess"]).IsIncluded);
        Assert.NotNull(edited.ViewData["AgentTimeZone"]);
    }

    private static T WithAdviser<T>(T controller, int agentId) where T : Controller
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString(CultureInfo.InvariantCulture)) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    // ---- S01-15 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_pending_legacy_drip_scheduler_row_is_not_mailed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        var campaign = new DripCampaign { AgentUserId = agentId, Name = "Old", IsActive = true };
        db.Add(campaign);
        await db.SaveChangesAsync();
        db.Add(new DripCampaignStep { DripCampaignId = campaign.Id, SortOrder = 0, Subject = "S1", HtmlBody = "<p>one</p>", DelayDays = 0 });
        var legacy = new IPRO.Entities.Scheduler
        {
            AgentUserId = agentId, Type = SchedulerType.DripCampaign, ReferenceId = campaign.Id,
            Status = SchedulerStatus.Pending, ScheduledAt = DateTime.UtcNow.AddHours(-1)
        };
        db.Schedulers.Add(legacy);
        await db.SaveChangesAsync();

        var dispatcher = new CountingDispatcher(db);
        await new IPRO.Scheduler.DripCampaignJob(new UnitOfWork(db), db, dispatcher, Consent(db), NullLogger<IPRO.Scheduler.DripCampaignJob>.Instance).RunAsync();

        Assert.Equal(0, dispatcher.Calls);
        await using var check = testDb.CreateContext();
        Assert.Equal(SchedulerStatus.Pending, (await check.Schedulers.AsNoTracking().SingleAsync(s => s.Id == legacy.Id)).Status);
    }

    // ---- S01-21 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Follow_up_reminders_start_with_the_adviser_served_longest_ago()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        // Monday 2026-09-21, 11:30 UTC: 07:30 in Toronto. The first adviser (lower id) had yesterday's email; the
        // second was left out two days running.
        var servedYesterday = await SeedAgentAsync(db, AgentLocalTime.DefaultTimeZone);
        var leftOut = await SeedAgentAsync(db, AgentLocalTime.DefaultTimeZone);
        foreach (var (agentId, lastDecided) in new[] { (servedYesterday, new DateTime(2026, 9, 20)), (leftOut, new DateTime(2026, 9, 19)) })
        {
            var client = new Client { AgentUserId = agentId, FirstName = "Dana", LastName = "Example", Email = $"{Guid.NewGuid():N}"[..12] + "@example.com" };
            db.Add(client);
            await db.SaveChangesAsync();
            db.Add(new ClientFollowUp { ClientId = client.Id, Title = "Call about the renewal", DueAt = new DateTime(2026, 9, 21) });
            db.Add(new AgentFollowUpReminder { AgentUserId = agentId, IsEnabled = true, LastDecidedOn = lastDecided, UpdatedAt = DateTime.UtcNow });
        }
        await db.SaveChangesAsync();
        var leftOutEmail = await db.AgentUsers.AsNoTracking().Where(a => a.Id == leftOut).Select(a => a.Email).SingleAsync();
        db.ChangeTracker.Clear();

        // The provider has no slot for the first email of the pass: the pass stops there.
        var email = new DeferEverything();
        await new IPRO.Scheduler.FollowUpReminderJob(db, new GrantAll(), email, Config(), NullLogger<IPRO.Scheduler.FollowUpReminderJob>.Instance)
        {
            Clock = () => new DateTime(2026, 9, 21, 11, 30, 0, DateTimeKind.Utc)
        }.RunAsync();

        Assert.Equal(new[] { leftOutEmail }, email.To);
    }

    // ---- DAT-6 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_first_AI_calls_of_a_day_finishing_together_make_one_row_with_both_counts()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var first = testDb.CreateContext();
        await using var second = testDb.CreateContext();

        // Both record before either saves, as two requests finishing in the same moment do.
        await AiUsageRecorder.RecordAsync(first, 2, 100, 50);
        await AiUsageRecorder.RecordAsync(second, 3, 200, 70);
        await first.SaveChangesAsync();
        await second.SaveChangesAsync();
        await AiUsageRecorder.RecordAsync(first, 1, 10, 5);

        await using var check = testDb.CreateContext();
        var row = await check.AiUsageDailyLogs.AsNoTracking().SingleAsync();
        Assert.Equal(DateTime.UtcNow.Date, row.Date.Date);
        Assert.Equal(6, row.CallCount);
        Assert.Equal(310L, row.InputTokens);
        Assert.Equal(125L, row.OutputTokens);
    }

    // ---- W12-05 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_overlapping_first_publishes_end_with_one_website()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        AgentUser agent;
        int existingId;
        await using (var setup = testDb.CreateContext())
        {
            // Production's index (StartupSchemaRepair). The EF model does not declare it: other tests seed two
            // websites for one adviser on purpose (website leads told apart by site).
            await setup.Database.ExecuteSqlRawAsync(
                "ALTER TABLE `AgentWebsites` ADD UNIQUE INDEX `UX_AgentWebsites_AgentUserId` (`AgentUserId`)");
            await WebsiteTemplateSeeder.SeedAsync(setup);
            await WebsiteStarterContentSeeder.SeedAsync(setup);
            await WebsiteStarterContentSeeder.SeedNavV2AdditionsAsync(setup);
            await WebsiteStarterContentSeeder.SeedGenericEditionAsync(setup);
            await WebsiteStarterFormSeeder.SeedAsync(setup);
            await WebsiteStarterArticleSeeder.SeedAsync(setup);
            setup.ChangeTracker.Clear();
            var agentId = await SeedAgentAsync(setup);
            agent = await setup.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId);
            // The other request: it made the site first.
            existingId = (await WebsiteProvisioning.EnsurePublishedAsync(setup, new WebsiteService(new UnitOfWork(setup)), agent)).Id;
        }

        await using (var db = testDb.CreateContext())
        {
            // This request looked before the other one's site existed.
            var site = await WebsiteProvisioning.EnsurePublishedAsync(db, new FirstLookFindsNothing(new WebsiteService(new UnitOfWork(db))), agent);
            Assert.Equal(existingId, site.Id);
        }

        await using var check = testDb.CreateContext();
        Assert.Equal(1, await check.AgentWebsites.CountAsync(w => w.AgentUserId == agent.Id));
    }

    [Fact]
    public async Task The_start_up_step_adds_one_website_per_adviser_only_when_no_adviser_has_two()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        var template = new WebsiteTemplate { TemplateKey = $"b23e-{Guid.NewGuid():N}"[..16], Name = "Test", BusinessType = "All" };
        db.Add(template);
        await db.SaveChangesAsync();
        db.AgentWebsites.Add(new AgentWebsite { AgentUserId = agentId, TemplateId = template.Id, SiteTitle = "First", CustomDomain = $"one-{Guid.NewGuid():N}"[..14] + ".example.test" });
        db.AgentWebsites.Add(new AgentWebsite { AgentUserId = agentId, TemplateId = template.Id, SiteTitle = "Second", CustomDomain = $"two-{Guid.NewGuid():N}"[..14] + ".example.test" });
        await db.SaveChangesAsync();

        // Two sites for one adviser: the index waits (nothing is deleted, start-up goes on).
        await StartupSchemaRepair.EnsureAgentWebsitePerAdviserAsync(db);
        Assert.False(await UniqueSiteIndexExistsAsync(db));
        Assert.Equal(2, await db.AgentWebsites.CountAsync(w => w.AgentUserId == agentId));

        // Resolved by hand: the next start-up adds it, and the one after finds it there.
        await db.AgentWebsites.Where(w => w.AgentUserId == agentId && w.SiteTitle == "Second").ExecuteDeleteAsync();
        await StartupSchemaRepair.EnsureAgentWebsitePerAdviserAsync(db);
        Assert.True(await UniqueSiteIndexExistsAsync(db));
        await StartupSchemaRepair.EnsureAgentWebsitePerAdviserAsync(db);
        Assert.True(await UniqueSiteIndexExistsAsync(db));
    }

    private static async Task<bool> UniqueSiteIndexExistsAsync(IPRODbContext db) =>
        (await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS `Value` FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = DATABASE() " +
            "AND TABLE_NAME = 'AgentWebsites' AND INDEX_NAME = 'UX_AgentWebsites_AgentUserId'").ToListAsync()).Single() > 0;

    // Review fix (batch 23), BE-8: My Website's first Save, at the moment Publish (or the PayPal return, or sign-up) made
    // the site: the unique index refused the second row and the adviser got the error page. The save goes onto that site.
    [Fact]
    public async Task A_first_save_at_the_moment_another_request_made_the_site_goes_onto_that_site()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE `AgentWebsites` ADD UNIQUE INDEX `UX_AgentWebsites_AgentUserId` (`AgentUserId`)");
        var rule = new BillingRule { PackageName = ($"T23w-{Guid.NewGuid():N}")[..20], MonthlyPrice = 60m, AnnualPrice = 600m, IsActive = true };
        var template = new WebsiteTemplate { Name = "Modern", TemplateKey = ($"t23w-{Guid.NewGuid():N}")[..16], BusinessType = "All", IsActive = true };
        db.AddRange(rule, template);
        await db.SaveChangesAsync();
        db.Add(new PackageFeature { BillingRuleId = rule.Id, FeatureCode = PackageFeatureCodes.InstantWebsite, FeatureName = "Website", IsIncluded = true });
        var agent = new AgentUser
        {
            UserName = ($"t23w-{Guid.NewGuid():N}")[..20], Email = ($"t23w-{Guid.NewGuid():N}")[..14] + "@example.test",
            FirstName = "Lena", LastName = "Baker", CompanyName = "Baker Advisory",
            DomainName = ($"t23w-{Guid.NewGuid():N}")[..24], Country = "Canada", Province = "Ontario", PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.Add(new IPRO.Entities.Billing
        {
            AgentUserId = agent.Id, BillingRuleId = rule.Id, Amount = 60m, Status = BillingStatus.Active,
            Period = BillingPeriod.Monthly, StartDate = DateTime.UtcNow.AddDays(-40), NextBillingDate = DateTime.UtcNow.AddDays(20)
        });
        // The other request's site, made after this Save looked and found none.
        var other = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, SiteTitle = "Published first" };
        db.Add(other);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = new WebsiteController(
            new FirstLookFindsNothing(new WebsiteService(new UnitOfWork(db))), null!, new PackageEntitlementService(new UnitOfWork(db), db),
            new AgentService(new UnitOfWork(db), new Microsoft.AspNetCore.Identity.PasswordHasher<AgentUser>()), new ConfigurationBuilder().Build(), db,
            null!, null!, NullLogger<WebsiteController>.Instance);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agent.Id.ToString(CultureInfo.InvariantCulture)) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());

        var result = await controller.Save(new AgentWebsite
        {
            TemplateId = template.Id, SiteTitle = "Mine", TagLine = "A line", ThemeColor = "#224466",
            CustomDomain = string.Empty, CustomDomainDisplay = string.Empty
        }, logo: null);

        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);   // (Before: DbUpdateException, the error page.)
        await using var check = testDb.CreateContext();
        var site = await check.AgentWebsites.AsNoTracking().SingleAsync(w => w.AgentUserId == agent.Id);
        Assert.Equal(other.Id, site.Id);
        Assert.Equal("Mine", site.SiteTitle);
    }

    // ---- W12-13 -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_sign_up_early_in_a_month_finds_last_months_campaign_view()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db);
        const string ip = "203.0.113.44";
        var now = DateTime.UtcNow;
        db.PlatformPageViews.AddRange(
            // From a campaign, under last month's hash (the visit was before the month turned).
            new PlatformPageView
            {
                Host = "www.example.com", Path = "/", Source = "linkedin", Medium = "social", Campaign = "spring",
                VisitorHash = PlatformVisits.VisitorHash(ip, Browser, now.AddMonths(-1)), CreatedAt = now.AddDays(-3)
            },
            // The same person this month, straight to the sign-up page.
            new PlatformPageView
            {
                Host = "www.example.com", Path = "/Account/Register",
                VisitorHash = PlatformVisits.VisitorHash(ip, Browser, now), CreatedAt = now.AddMinutes(-5)
            });
        await db.SaveChangesAsync();

        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        http.Request.Headers.UserAgent = Browser;
        await PlatformVisitRecorder.RecordSignupAsync(http, db, agentId);

        var origin = await db.PlatformSignupOrigins.AsNoTracking().SingleAsync(o => o.AgentUserId == agentId);
        Assert.Equal("spring", origin.Campaign);
        Assert.Equal("linkedin", origin.Source);
    }

    // ---- TODO 735 (5) and (6) -----------------------------------------------------------------------------------

    [Fact]
    public void The_preview_package_card_prints_prices_with_their_cents()
    {
        var card = Read(@"src\IPRO.Web\Views\Preview\_PackageContextCard.cshtml");
        Assert.Contains("PackagePriceText.Money(Model.MonthlyPrice)", card);
        Assert.Contains("PackagePriceText.Money(Model.SetupFee)", card);
        Assert.DoesNotContain("ToString(\"N0\")", card);
    }

    [Fact]
    public void The_send_entities_say_what_SendClaims_says_about_matched_rows()
    {
        foreach (var entity in new[] { "ECard", "ELetter", "NewsLetterSend", "PollSend" })
        {
            var source = Read($@"src\IPRO.Entities\{entity}.cs");
            Assert.DoesNotContain("pins MySqlConnector with UseAffectedRows on", source);
            Assert.Contains("an UPDATE reports the rows its WHERE matched", source);
        }
    }

    // ---- harness ----------------------------------------------------------------------------------------------

    private static IConfiguration Config() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "https://app.example.test" }).Build();

    private static EmailConsentService Consent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static async Task<int> SeedAgentAsync(IPRODbContext db, string? timeZone = null)
    {
        var rule = new BillingRule { PackageName = ($"T23e-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m, IsActive = true };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t23e-{Guid.NewGuid():N}")[..20], Email = $"t23e-{Guid.NewGuid():N}"[..14] + "@example.test",
            FirstName = "Morgan", LastName = "Reid", CompanyName = "Reid Advisory",
            DomainName = ($"t23e-{Guid.NewGuid():N}")[..24], CompanyAddress = "123 Main Street", City = "Toronto",
            Province = "Ontario", PostalCode = "M5V 1A1", Country = "Canada", TimeZone = timeZone ?? "America/Toronto",
            PackageId = rule.Id, IsActive = true, TrialEndsAt = DateTime.UtcNow.AddDays(30)
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<List<Client>> SeedClientsAsync(IPRODbContext db, int agentId, string tag)
    {
        var clients = new List<Client>
        {
            new() { AgentUserId = agentId, FirstName = "Ava", LastName = "First", Email = $"ava.{tag}@example.com", IsNewsletterSubscribed = true },
            new() { AgentUserId = agentId, FirstName = "Ben", LastName = "Second", Email = $"ben.{tag}@example.com", IsNewsletterSubscribed = true }
        };
        db.Clients.AddRange(clients);
        await db.SaveChangesAsync();
        return clients;
    }

    // The first email goes out; meanwhile every other client of the adviser presses Unsubscribe (another request,
    // another context).
    private static UnsubscribeOthersOnFirstSend UnsubscribeOthers(TestDatabase testDb, int agentId) => new(async firstTo =>
    {
        await using var other = testDb.CreateContext();
        await other.Clients.Where(c => c.AgentUserId == agentId && c.Email != firstTo)
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.EmailOptOutAt, DateTime.UtcNow)
                .SetProperty(c => c.EmailOptOutSource, "link:batch23-test")
                .SetProperty(c => c.IsNewsletterSubscribed, false));
    });

    private static NewsletterController Newsletters(IPRODbContext db, int agentId)
    {
        var uow = new UnitOfWork(db);
        var configuration = new ConfigurationBuilder().Build();
        var email = new TextRecorder();
        var controller = new NewsletterController(new NewsLetterService(uow, Consent(db), db), new ClientService(uow, db), new GrantAll(), uow, db,
            new NewsLetterDispatcher(uow, db, email, configuration, NullLogger<NewsLetterDispatcher>.Instance), email, null!, null!, Consent(db), configuration,
            NullLogger<NewsletterController>.Instance);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString(CultureInfo.InvariantCulture)) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }

    private sealed class GrantAll : IPackageEntitlementService
    {
        public Task<PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new PackageFeatureAccess { FeatureCode = featureCode, IsIncluded = true });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(true);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.Distinct().ToDictionary(a => a, _ => true));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class UnsubscribeOthersOnFirstSend : IEmailService
    {
        private readonly Func<string, Task> _afterFirst;
        public List<string> To { get; } = new();

        public UnsubscribeOthersOnFirstSend(Func<string, Task> afterFirst) => _afterFirst = afterFirst;

        public async Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            To.Add(toEmail);
            if (To.Count == 1) await _afterFirst(toEmail);
            return EmailSendResult.Sent($"msg-{To.Count}");
        }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);

        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }

    private sealed class TextRecorder : IEmailService
    {
        public List<(string To, string Html, string? Text)> Sent { get; } = new();

        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            Sent.Add((toEmail, htmlBody, textBody));
            return Task.FromResult(EmailSendResult.Sent($"msg-{Sent.Count}"));
        }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);

        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }

    private sealed class DeferEverything : IEmailService
    {
        public List<string> To { get; } = new();

        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            To.Add(toEmail);
            return Task.FromResult(EmailSendResult.Deferred(TimeSpan.FromMinutes(10)));
        }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);

        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }

    // The drip job's one-off and legacy paths reach the dispatcher through this; counting is all the test needs.
    private sealed class CountingDispatcher : NewsLetterDispatcher
    {
        public int Calls;
        public CountingDispatcher(IPRODbContext db) : base(
            new UnitOfWork(db), db, new TextRecorder(), new ConfigurationBuilder().Build(), NullLogger<NewsLetterDispatcher>.Instance)
        { }

        public override Task<EmailSendResult?> DispatchDripStepAsync(int campaignId, int stepIndex, string toEmail, string toName, string? unsubscribeToken = null, int enrollmentId = 0)
        {
            Calls++;
            return Task.FromResult<EmailSendResult?>(EmailSendResult.Sent());
        }
    }

    // A request that looked for the adviser's site a moment before another request made it.
    private sealed class FirstLookFindsNothing : IWebsiteService
    {
        private readonly IWebsiteService _inner;
        private bool _looked;
        public FirstLookFindsNothing(IWebsiteService inner) => _inner = inner;

        public Task<AgentWebsite?> GetByAgentIdAsync(int agentId)
        {
            if (_looked) return _inner.GetByAgentIdAsync(agentId);
            _looked = true;
            return Task.FromResult<AgentWebsite?>(null);
        }
        public Task<AgentWebsite?> GetByDomainAsync(string domain) => _inner.GetByDomainAsync(domain);
        public Task<AgentWebsite> CreateAsync(AgentWebsite website) => _inner.CreateAsync(website);
        public Task UpdateAsync(AgentWebsite website) => _inner.UpdateAsync(website);
        public Task PublishAsync(int agentId) => _inner.PublishAsync(agentId);
        public Task UnpublishAsync(int agentId) => _inner.UnpublishAsync(agentId);
        public Task<IEnumerable<WebsiteTemplate>> GetTemplatesAsync() => _inner.GetTemplatesAsync();
        public Task<WebsiteTemplate?> GetTemplateByIdAsync(int id) => _inner.GetTemplateByIdAsync(id);
        public Task<WebsiteTemplate> EnsureDefaultTemplateAsync(string? businessType = null) => _inner.EnsureDefaultTemplateAsync(businessType);
        public Task<WebsiteTemplate> EnsureDefaultTemplateForPackageAsync(int? packageId, string? businessType = null) =>
            _inner.EnsureDefaultTemplateForPackageAsync(packageId, businessType);
    }
}
