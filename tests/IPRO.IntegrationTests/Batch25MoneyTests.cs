using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using AdminAgentsController = IPRO.Admin.Controllers.AgentsController;
using AdminReportsController = IPRO.Admin.Controllers.ReportsController;
using EBilling = IPRO.Entities.Billing;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 25, group C: SuperAdmin's money views, packages and sends.
//   Decision 52   Reports > Subscriptions and an adviser's amounts, invoices and PayPal ids on Details are for the
//                 Super Admin role; a Support account reads the plan's name and status and nothing else is loaded
//   L01-18        ClientService's five unused methods are gone (TODO 737 (12))
//   D02-18        SendClaims' Release helpers, called by tests only, are gone
//   O01-08        the unused PayPal SDK is no longer referenced
//   W05-30        e-card, e-letter, social post and newsletter Send: whose clients a send reaches, and when
// Every id, name and amount is invented.
public class Batch25MoneyTests
{
    private const string Pacific = "(GMT-08:00) Pacific Time (US & Canada)";

    // ---------------------------------------------------------------- Decision 52: Subscriptions

    [Fact]
    public void The_Subscriptions_report_needs_the_Super_Admin_role_and_Agent_Stats_stays_open()
    {
        var actions = typeof(AdminReportsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .ToList();

        var subscriptions = Assert.Single(actions, m => m.Name == "Subscriptions");
        Assert.True(subscriptions.GetCustomAttributes<AuthorizeAttribute>().Any(a => a.Policy == "SuperAdmin"),
            "ReportsController.Subscriptions shows prices, invoices and PayPal ids and must need the Super Admin role");

        // Agent Stats has no money in it and stays open to every admin (the class's own rule).
        Assert.Empty(Assert.Single(actions, m => m.Name == "Agents").GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal("AdminAccess", Assert.Single(typeof(AdminReportsController).GetCustomAttributes<AuthorizeAttribute>()).Policy);
    }

    [Fact]
    public void The_menu_shows_Subscriptions_to_Super_Admins_only()
    {
        var layout = Lock583.Read(@"src\IPRO.Admin\Views\Shared\_Layout.cshtml");
        var link = layout.IndexOf("href=\"/Reports/Subscriptions\"", StringComparison.Ordinal);
        Assert.True(link > 0, "the Subscriptions menu item moved; this pin needs updating");
        Assert.Equal(link, layout.LastIndexOf("href=\"/Reports/Subscriptions\"", StringComparison.Ordinal));   // one menu item

        // The check opens just before the link: one brace opened, none closed, and no other menu item in between.
        var before = layout[..link];
        var check = before.LastIndexOf("@if (User.HasClaim(\"Role\", IPRO.Entities.AdminRoles.SuperAdmin))", StringComparison.Ordinal);
        Assert.True(check > 0);
        var between = before[check..];
        Assert.Equal(1, between.Count(c => c == '{'));
        Assert.Equal(0, between.Count(c => c == '}'));
        Assert.DoesNotContain("<a class=\"nav-link", between[..between.LastIndexOf("<a class=\"nav-link", StringComparison.Ordinal)]);

        // Agent Stats, the item before it, is outside the check.
        var stats = layout.IndexOf("href=\"/Reports/Agents\"", StringComparison.Ordinal);
        Assert.True(stats > 0 && stats < check);
    }

    // ---------------------------------------------------------------- Decision 52: an adviser's Details page

    [Fact]
    public async Task A_Support_account_reads_the_plan_name_and_status_on_Details_and_no_money_is_loaded_for_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedMoneyAsync(testDb);

        await using (var db = testDb.CreateContext())
        {
            var support = Details(db, Support());
            var view = Assert.IsType<ViewResult>(await support.Details(seed.AgentId));

            // Nothing about the money was read for this role.
            Assert.Null(support.ViewData["Subscription"]);
            Assert.Null(support.ViewData["NextCharge"]);
            Assert.Empty(Assert.IsAssignableFrom<IEnumerable<EBilling>>(support.ViewData["Billings"]));
            Assert.Empty(Assert.IsAssignableFrom<IEnumerable<SubscriptionChange>>(support.ViewData["SubscriptionChanges"]));
            Assert.Empty(Assert.IsAssignableFrom<IEnumerable<Invoice>>(support.ViewData["Invoices"]));
            Assert.Empty(Assert.IsAssignableFrom<IEnumerable<Invoice>>(support.ViewData["OpenInvoices"]));
            Assert.Empty(Assert.IsAssignableFrom<IEnumerable<Invoice>>(support.ViewData["FailedPaymentInvoices"]));
            Assert.Empty(Assert.IsAssignableFrom<IEnumerable<OperateLog>>(support.ViewData["BillingLogs"]));
            Assert.Empty(Assert.IsAssignableFrom<IEnumerable<OperateLog>>(support.ViewData["InvoiceEmailLogs"]));
            // The activity log keeps the ordinary entry and leaves the billing one out.
            var log = Assert.IsAssignableFrom<IEnumerable<OperateLog>>(support.ViewData["Logs"]).ToList();
            Assert.Contains(log, l => l.Description == "Profile changed by the adviser");
            Assert.DoesNotContain(log, l => l.Module == "Billing");

            // What it does get: the plan's name and status.
            var plan = Assert.IsType<AdminAgentsController.PlanSummary>(support.ViewData["PlanSummary"]);
            Assert.Equal((seed.PackageName, BillingStatus.Active), (plan.PackageName, plan.Status));

            var html = await RenderAdminAsync("~/Views/Agents/Details.cshtml", view.ViewData, support.User);
            Assert.Contains("Current package: " + seed.PackageName, html);
            Assert.Contains("Status: Active", html);
            Assert.Contains("Amounts, invoices and PayPal ids are shown to a Super Admin only.", html);
            AssertNoMoney(html);
        }

        // The Super Admin sees it all, as before.
        await using (var db = testDb.CreateContext())
        {
            var owner = Details(db, SuperAdmin());
            var view = Assert.IsType<ViewResult>(await owner.Details(seed.AgentId));
            Assert.IsType<EBilling>(owner.ViewData["Subscription"]);
            Assert.Single(Assert.IsAssignableFrom<IEnumerable<Invoice>>(owner.ViewData["Invoices"]));
            Assert.Single(Assert.IsAssignableFrom<IEnumerable<EBilling>>(owner.ViewData["Billings"]));
            Assert.Null(owner.ViewData["PlanSummary"]);
            Assert.Contains(Assert.IsAssignableFrom<IEnumerable<OperateLog>>(owner.ViewData["Logs"]), l => l.Module == "Billing");

            var html = await RenderAdminAsync("~/Views/Agents/Details.cshtml", view.ViewData, owner.User);
            Assert.Contains("Current package: " + seed.PackageName, html);
            Assert.Contains(InvoiceNumber, html);
            Assert.Contains("113.00", html);
            Assert.Contains(SubscriptionId, html);
            Assert.Contains(TransactionId, html);
            Assert.Contains("Subscription History", html);
            Assert.Contains("Open Invoices", html);
            Assert.Contains(EmailInvoiceButton, html);
        }
    }

    // The view's own half: handed the money (as if the action had read it), it still shows none of it to Support.
    [Fact]
    public async Task The_Details_view_leaves_the_money_panels_out_for_a_Support_account_whatever_it_is_handed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedMoneyAsync(testDb);

        await using var db = testDb.CreateContext();
        var owner = Details(db, SuperAdmin());
        var view = Assert.IsType<ViewResult>(await owner.Details(seed.AgentId));
        Assert.Single(Assert.IsAssignableFrom<IEnumerable<Invoice>>(view.ViewData["Invoices"]));   // the money is in what the view gets
        // The activity log is one list for every role in the view; the action is what leaves its billing entries out.
        view.ViewData["Logs"] = new List<OperateLog>();

        var html = await RenderAdminAsync("~/Views/Agents/Details.cshtml", view.ViewData, Support());
        AssertNoMoney(html);
        Assert.Contains("Amounts, invoices and PayPal ids are shown to a Super Admin only.", html);
        Assert.Contains(seed.PackageName, html);   // the Profile card still names the package
    }

    [Fact]
    public async Task The_plan_summary_is_the_active_subscription_or_else_the_newest_one()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int withBoth, cancelledOnly, none;
        await using (var db = testDb.CreateContext())
        {
            var silver = new BillingRule { PackageName = "B25 Silver", MonthlyPrice = 40m };
            var gold = new BillingRule { PackageName = "B25 Gold", MonthlyPrice = 60m };
            db.AddRange(silver, gold);
            await db.SaveChangesAsync();
            var first = NewAgent(silver.Id);
            var second = NewAgent(silver.Id);
            var third = NewAgent(silver.Id);
            db.AddRange(first, second, third);
            await db.SaveChangesAsync();
            (withBoth, cancelledOnly, none) = (first.Id, second.Id, third.Id);
            db.AddRange(
                // The active subscription is the OLDER row; a newer cancelled one must not be picked over it.
                NewBilling(first.Id, silver.Id, BillingStatus.Active, "I-B25PLAN0001", DateTime.UtcNow.AddMonths(-3)),
                NewBilling(first.Id, gold.Id, BillingStatus.Cancelled, "I-B25PLAN0002", DateTime.UtcNow.AddMonths(-1)),
                NewBilling(second.Id, silver.Id, BillingStatus.Expired, "I-B25PLAN0003", DateTime.UtcNow.AddMonths(-5)),
                NewBilling(second.Id, gold.Id, BillingStatus.Cancelled, "I-B25PLAN0004", DateTime.UtcNow.AddMonths(-2)));
            await db.SaveChangesAsync();
        }

        await using var read = testDb.CreateContext();
        var active = await AdminAgentsController.PlanSummaryAsync(read, withBoth);
        Assert.Equal(("B25 Silver", BillingStatus.Active), (active!.PackageName, active.Status));
        var newest = await AdminAgentsController.PlanSummaryAsync(read, cancelledOnly);
        Assert.Equal(("B25 Gold", BillingStatus.Cancelled), (newest!.PackageName, newest.Status));
        Assert.Null(await AdminAgentsController.PlanSummaryAsync(read, none));

        // The summary type carries a name and a status and nothing else.
        Assert.Equal(new[] { "PackageName", "Status" },
            typeof(AdminAgentsController.PlanSummary).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(p => p.Name).Where(n => n != "EqualityContract").OrderBy(n => n).ToArray());
    }

    [Fact]
    public void Resending_an_invoice_from_Details_needs_the_Super_Admin_role()
    {
        var action = typeof(AdminAgentsController).GetMethod(nameof(AdminAgentsController.EmailInvoice))!;
        Assert.True(action.GetCustomAttributes<AuthorizeAttribute>().Any(a => a.Policy == "SuperAdmin"),
            "AgentsController.EmailInvoice acts on an invoice a Support account is not shown");
        // Details itself stays open to every admin.
        Assert.Empty(typeof(AdminAgentsController).GetMethod(nameof(AdminAgentsController.Details))!.GetCustomAttributes<AuthorizeAttribute>());
    }

    // ---------------------------------------------------------------- L01-18 (TODO 737 (12))

    [Fact]
    public void The_client_service_and_its_interface_no_longer_have_the_five_unused_methods()
    {
        foreach (var name in new[] { "CreateAsync", "UpdateAsync", "DeleteAsync", "SearchAsync", "ImportClientsAsync" })
        {
            Assert.DoesNotContain(typeof(ClientService).GetMethods(), m => m.Name == name);
            Assert.DoesNotContain(typeof(IClientService).GetMethods(), m => m.Name == name);
        }
        // What the pages use stays.
        foreach (var name in new[] { "GetByAgentAsync", "GetByIdAsync", "GetNewsletterSubscribersAsync", "GetCountAsync", "AddCommentAsync", "GetCommentsAsync" })
            Assert.Contains(typeof(IClientService).GetMethods(), m => m.Name == name);
    }

    // ---------------------------------------------------------------- D02-18

    [Fact]
    public void SendClaims_has_no_release_helper_that_only_tests_called()
    {
        Assert.DoesNotContain(typeof(SendClaims).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static),
            m => m.Name.StartsWith("Release", StringComparison.Ordinal));

        // The rule they stood for is where it runs: each dispatcher clears the claim in its own terminal write.
        foreach (var dispatcher in new[] { "NewsLetterDispatcher", "ECardDispatcher", "ELetterDispatcher", "PollDispatcher" })
            Assert.Contains("ClaimedAt, (DateTime?)null)", Lock583.Read($@"src\IPRO.Email\{dispatcher}.cs"));
    }

    // ---------------------------------------------------------------- O01-08

    [Fact]
    public void The_unused_PayPal_SDK_is_referenced_nowhere_and_the_Newtonsoft_pin_stays()
    {
        var root = Lock583.RepoRoot();
        var props = Lock583.Read("Directory.Packages.props");
        Assert.DoesNotContain("Include=\"PayPalCheckoutSdk\"", props);
        Assert.DoesNotContain("Include=\"PayPalHttp\"", props);
        // Hangfire.Core still asks for Newtonsoft.Json 11.0.1, so the pin past the advisory is still needed.
        Assert.Contains("<PackageVersion Include=\"Newtonsoft.Json\" Version=\"[13.0.2]\" />", props);

        var projects = new[] { "src", "tests" }
            .SelectMany(folder => Directory.GetFiles(Path.Combine(root, folder), "*.csproj", SearchOption.AllDirectories))
            .Where(NotBuildOutput)
            .ToList();
        Assert.NotEmpty(projects);
        foreach (var project in projects)
            Assert.False(File.ReadAllText(project).Contains("PayPalCheckoutSdk", StringComparison.OrdinalIgnoreCase), $"{project} still references the PayPal SDK");

        // No source file uses either of its namespaces (iPro calls PayPal's REST API with HttpClient).
        foreach (var file in Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories).Where(NotBuildOutput))
        {
            var source = File.ReadAllText(file);
            Assert.False(source.Contains("using PayPalCheckoutSdk", StringComparison.Ordinal) || source.Contains("using PayPalHttp", StringComparison.Ordinal)
                         || source.Contains("PayPalCheckoutSdk.", StringComparison.Ordinal) || source.Contains("PayPalHttp.", StringComparison.Ordinal),
                $"{file} uses the PayPal SDK");
        }
    }

    private static bool NotBuildOutput(string path) =>
        !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
        && !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
        && !path.Contains(Path.DirectorySeparatorChar + "publish" + Path.DirectorySeparatorChar);

    // ---------------------------------------------------------------- W05-30: e-cards

    [Fact]
    public async Task An_e_card_goes_to_the_advisers_own_ticked_clients_and_never_to_another_advisers()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var mine = await SeedAdviserAsync(db, "cardmine");
        var theirs = await SeedAdviserAsync(db, "cardtheirs");
        db.Add(new ECardDesign { Key = "b25-birthday", Name = "Birthday", Occasion = "Birthday", ImageUrl = "/images/ecard-art/simple-birthday.jpg", Width = 540, Height = 396, IsActive = true, SortOrder = 1 });
        var ticked = Person(mine, "cardticked");
        var notTicked = Person(mine, "cardnotticked");
        var stranger = Person(theirs, "cardstranger");
        db.Clients.AddRange(ticked, notTicked, stranger);
        await db.SaveChangesAsync();
        var email = new RecordingEmail();

        // Only another adviser's client is posted: refused, nothing is made.
        var onlyTheirs = Cards(db, mine);
        Assert.IsType<ViewResult>(await onlyTheirs.Create("b25-birthday", "Happy birthday", "Many happy returns.", new[] { stranger.Id }, default, true));
        Assert.Equal("None of the selected clients have an email address on file.", onlyTheirs.TempData["Error"]);
        Assert.False(await db.ECards.AnyAsync());
        Assert.False(await db.ECardRecipients.AnyAsync());

        // One of their own and the other adviser's: the card is made for their own client alone.
        var mixed = Cards(db, mine);
        Assert.IsType<RedirectToActionResult>(await mixed.Create("b25-birthday", "Happy birthday", "Many happy returns.", new[] { ticked.Id, stranger.Id }, default, true));
        Assert.Null(mixed.TempData["Error"]);
        db.ChangeTracker.Clear();
        var card = await db.ECards.AsNoTracking().SingleAsync();
        Assert.Equal((mine, 1, ECardStatuses.Scheduled), (card.AgentUserId, card.TotalRecipients, card.Status));
        Assert.True(card.ScheduledAt <= DateTime.UtcNow, "a card sent now is due at once");
        var recipient = await db.ECardRecipients.AsNoTracking().SingleAsync();
        Assert.Equal((card.Id, ticked.Id, ticked.Email), (recipient.ECardId, recipient.ClientId, recipient.Email));

        // The minutely job mails that one person: not the client left unticked, not the other adviser's.
        await CardJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(new[] { ticked.Email }, email.To.ToArray());
    }

    [Fact]
    public async Task An_e_card_scheduled_for_later_is_kept_for_that_time_on_the_advisers_clock_and_is_not_sent_before()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "cardlater", Pacific);
        db.Add(new ECardDesign { Key = "b25-birthday", Name = "Birthday", Occasion = "Birthday", ImageUrl = "/images/ecard-art/simple-birthday.jpg", Width = 540, Height = 396, IsActive = true, SortOrder = 1 });
        var client = Person(agentId, "cardlater");
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var email = new RecordingEmail();
        var nineNextWeek = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(7).AddHours(9), DateTimeKind.Unspecified);

        var later = Cards(db, agentId);
        Assert.IsType<RedirectToActionResult>(await later.Create("b25-birthday", "Happy birthday", "Many happy returns.", new[] { client.Id }, nineNextWeek, false));
        Assert.Equal("E-card scheduled for 1 client(s).", later.TempData["Success"]);
        db.ChangeTracker.Clear();
        var card = await db.ECards.AsNoTracking().SingleAsync();
        AssertPacificNine(nineNextWeek, card.ScheduledAt);
        Assert.Equal(ECardStatuses.Scheduled, card.Status);

        await CardJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Empty(email.To);
        Assert.Equal(ECardStatuses.Scheduled, (await db.ECards.AsNoTracking().SingleAsync()).Status);
    }

    // ---------------------------------------------------------------- W05-30: e-letters

    [Fact]
    public async Task An_e_letter_goes_to_the_advisers_own_ticked_clients_and_never_to_another_advisers()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var mine = await SeedAdviserAsync(db, "lettermine");
        var theirs = await SeedAdviserAsync(db, "lettertheirs");
        var ticked = Person(mine, "letterticked");
        var notTicked = Person(mine, "letternotticked");
        var stranger = Person(theirs, "letterstranger");
        db.Clients.AddRange(ticked, notTicked, stranger);
        await db.SaveChangesAsync();
        var email = new RecordingEmail();

        var onlyTheirs = Letters(db, mine);
        Assert.IsType<ViewResult>(await onlyTheirs.Create(string.Empty, "A note from us", "Thank you for your business.", new[] { stranger.Id }, default, true));
        Assert.Equal("None of the selected clients have an email address on file.", onlyTheirs.TempData["Error"]);
        Assert.False(await db.ELetters.AnyAsync());
        Assert.False(await db.ELetterRecipients.AnyAsync());

        var mixed = Letters(db, mine);
        Assert.IsType<RedirectToActionResult>(await mixed.Create(string.Empty, "A note from us", "Thank you for your business.", new[] { ticked.Id, stranger.Id }, default, true));
        Assert.Null(mixed.TempData["Error"]);
        db.ChangeTracker.Clear();
        var letter = await db.ELetters.AsNoTracking().SingleAsync();
        Assert.Equal((mine, 1, ELetterStatuses.Scheduled), (letter.AgentUserId, letter.TotalRecipients, letter.Status));
        Assert.True(letter.ScheduledAt <= DateTime.UtcNow, "a letter sent now is due at once");
        var recipient = await db.ELetterRecipients.AsNoTracking().SingleAsync();
        Assert.Equal((letter.Id, ticked.Id, ticked.Email), (recipient.ELetterId, recipient.ClientId, recipient.Email));

        await LetterJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(new[] { ticked.Email }, email.To.ToArray());
    }

    [Fact]
    public async Task An_e_letter_scheduled_for_later_is_kept_for_that_time_on_the_advisers_clock_and_is_not_sent_before()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "letterlater", Pacific);
        var client = Person(agentId, "letterlater");
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var email = new RecordingEmail();
        var nineNextWeek = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(7).AddHours(9), DateTimeKind.Unspecified);

        var later = Letters(db, agentId);
        Assert.IsType<RedirectToActionResult>(await later.Create(string.Empty, "Year-end note", "See you in January.", new[] { client.Id }, nineNextWeek, false));
        Assert.Equal("Letter scheduled for 1 client(s).", later.TempData["Success"]);
        db.ChangeTracker.Clear();
        var letter = await db.ELetters.AsNoTracking().SingleAsync();
        AssertPacificNine(nineNextWeek, letter.ScheduledAt);
        Assert.Equal(ELetterStatuses.Scheduled, letter.Status);

        await LetterJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Empty(email.To);
        Assert.Equal(ELetterStatuses.Scheduled, (await db.ELetters.AsNoTracking().SingleAsync()).Status);
    }

    // ---------------------------------------------------------------- W05-30: social posts

    [Fact]
    public async Task A_social_post_is_saved_for_the_signed_in_adviser_and_another_advisers_post_cannot_be_touched()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var mine = await SeedAdviserAsync(db, "postmine");
        var theirs = await SeedAdviserAsync(db, "posttheirs");
        var foreign = new SocialPostDraft { AgentUserId = theirs, Topic = "Their topic", Body = "Their words" };
        db.SocialPostDrafts.Add(foreign);
        await db.SaveChangesAsync();
        var foreignId = foreign.Id;
        db.ChangeTracker.Clear();

        // The posted form names another adviser: the post is saved for the one who is signed in.
        var day = DateTime.UtcNow.Date.AddDays(3);
        Assert.IsType<RedirectToActionResult>(await Posts(db, mine).Create(new SocialPostDraft
        {
            AgentUserId = theirs, Topic = "  RRSP season  ", Body = "  Three things to check before March.  ", ScheduledAt = day,
            Status = SocialPostStatus.Posted
        }));
        db.ChangeTracker.Clear();
        var saved = await db.SocialPostDrafts.AsNoTracking().SingleAsync(p => p.Id != foreignId);
        Assert.Equal((mine, "RRSP season", "Three things to check before March.", (DateTime?)day, SocialPostStatus.Draft),
            (saved.AgentUserId, saved.Topic, saved.Body, saved.ScheduledAt, saved.Status));

        // Their own list has their own post only.
        var list = Assert.IsAssignableFrom<IEnumerable<SocialPostDraft>>(Assert.IsType<ViewResult>(await Posts(db, mine).Index(null)).Model).ToList();
        Assert.Equal(new[] { saved.Id }, list.Select(p => p.Id).ToArray());
        db.ChangeTracker.Clear();

        // Another adviser's post: not opened, not changed, not marked, not deleted.
        Assert.IsType<NotFoundResult>(await Posts(db, mine).Edit(foreignId));
        Assert.IsType<NotFoundResult>(await Posts(db, mine).Edit(new SocialPostDraft { Id = foreignId, Topic = "Taken", Body = "Over" }));
        Assert.IsType<NotFoundResult>(await Posts(db, mine).MarkPosted(foreignId));
        Assert.IsType<NotFoundResult>(await Posts(db, mine).Delete(foreignId));
        db.ChangeTracker.Clear();
        var untouched = await db.SocialPostDrafts.AsNoTracking().SingleAsync(p => p.Id == foreignId);
        Assert.Equal((theirs, "Their topic", "Their words", SocialPostStatus.Draft), (untouched.AgentUserId, untouched.Topic, untouched.Body, untouched.Status));

        // Their own post can be marked and deleted.
        Assert.IsType<RedirectToActionResult>(await Posts(db, mine).MarkPosted(saved.Id));
        db.ChangeTracker.Clear();
        Assert.Equal(SocialPostStatus.Posted, (await db.SocialPostDrafts.AsNoTracking().SingleAsync(p => p.Id == saved.Id)).Status);
        Assert.IsType<RedirectToActionResult>(await Posts(db, mine).Delete(saved.Id));
        db.ChangeTracker.Clear();
        Assert.Equal(new[] { foreignId }, (await db.SocialPostDrafts.AsNoTracking().Select(p => p.Id).ToListAsync()).ToArray());
    }

    // ---------------------------------------------------------------- W05-30: the newsletter Send action

    [Fact]
    public async Task A_newsletter_send_reaches_exactly_the_audience_that_was_chosen()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "nlaud");
        var other = await SeedAdviserAsync(db, "nlother");
        var inGroupA = Person(agentId, "nlgroupa", onNewsletterList: true);
        var inGroupB = Person(agentId, "nlgroupb", onNewsletterList: true);
        var listedOnly = Person(agentId, "nllisted", onNewsletterList: true);
        var groupNotListed = Person(agentId, "nlnolist", onNewsletterList: false);   // in the group, not on the newsletter list
        var stranger = Person(other, "nlstranger", onNewsletterList: true);
        db.Clients.AddRange(inGroupA, inGroupB, listedOnly, groupNotListed, stranger);
        var group = new ClientCategory { AgentUserId = agentId, Name = "Retirees" };
        group.Clients.Add(inGroupA);
        group.Clients.Add(inGroupB);
        group.Clients.Add(groupNotListed);
        db.ClientCategories.Add(group);
        var newsletter = new NewsLetter { AgentUserId = agentId, Subject = "December news", HtmlBody = "<p>Hello</p>" };
        db.NewsLetters.Add(newsletter);
        await db.SaveChangesAsync();
        var (newsletterId, groupId) = (newsletter.Id, group.Id);
        db.ChangeTracker.Clear();

        // One group: its members who are on the newsletter list.
        var toGroup = await SendNowAsync(db, agentId, new NewsLetterSendViewModel
        {
            NewsLetterId = newsletterId, AudienceType = NewsLetterAudienceType.AccountType, ClientCategoryId = groupId, SendNow = true
        });
        Assert.Equal(Sorted(inGroupA.Email, inGroupB.Email), toGroup);
        var groupSend = await db.NewsLetterSends.AsNoTracking().SingleAsync(s => s.AudienceType == NewsLetterAudienceType.AccountType);
        Assert.Equal((agentId, (int?)groupId, (int?)null), (groupSend.AgentUserId, groupSend.ClientCategoryId, groupSend.ClientId));

        // One client: that client.
        var toOne = await SendNowAsync(db, agentId, new NewsLetterSendViewModel
        {
            NewsLetterId = newsletterId, AudienceType = NewsLetterAudienceType.IndividualClient, ClientId = listedOnly.Id, SendNow = true
        });
        Assert.Equal(Sorted(listedOnly.Email), toOne);
        var oneSend = await db.NewsLetterSends.AsNoTracking().SingleAsync(s => s.AudienceType == NewsLetterAudienceType.IndividualClient);
        Assert.Equal(((int?)null, (int?)listedOnly.Id), (oneSend.ClientCategoryId, oneSend.ClientId));

        // Everyone: every client of this adviser on the newsletter list, and nobody else's.
        var toAll = await SendNowAsync(db, agentId, new NewsLetterSendViewModel
        {
            NewsLetterId = newsletterId, AudienceType = NewsLetterAudienceType.AllSubscribers, SendNow = true
        });
        Assert.Equal(Sorted(inGroupA.Email, inGroupB.Email, listedOnly.Email), toAll);
        var allSend = await db.NewsLetterSends.AsNoTracking().SingleAsync(s => s.AudienceType == NewsLetterAudienceType.AllSubscribers);
        Assert.Equal(((int?)null, (int?)null), (allSend.ClientCategoryId, allSend.ClientId));

        Assert.Equal(3, await db.NewsLetterSends.CountAsync());
        Assert.All(await db.NewsLetterSends.AsNoTracking().ToListAsync(), s => Assert.Equal(NewsLetterSendStatus.Sent, s.Status));
    }

    [Fact]
    public async Task A_newsletter_send_for_another_advisers_newsletter_group_or_client_makes_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "nlmine");
        var other = await SeedAdviserAsync(db, "nltheirs");
        var listed = Person(agentId, "nlminelisted", onNewsletterList: true);
        var stranger = Person(other, "nltheirslisted", onNewsletterList: true);
        db.Clients.AddRange(listed, stranger);
        var theirGroup = new ClientCategory { AgentUserId = other, Name = "Their group" };
        theirGroup.Clients.Add(stranger);
        db.ClientCategories.Add(theirGroup);
        var mine = new NewsLetter { AgentUserId = agentId, Subject = "Mine", HtmlBody = "<p>Hello</p>" };
        var theirs = new NewsLetter { AgentUserId = other, Subject = "Theirs", HtmlBody = "<p>Hello</p>" };
        db.NewsLetters.AddRange(mine, theirs);
        await db.SaveChangesAsync();
        var (mineId, theirsId, theirGroupId, strangerId) = (mine.Id, theirs.Id, theirGroup.Id, stranger.Id);
        db.ChangeTracker.Clear();
        var email = new RecordingEmail();
        var nextWeek = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(7).AddHours(9), DateTimeKind.Unspecified);

        // Another adviser's newsletter: not found, for the page and for the press.
        Assert.IsType<NotFoundResult>(await Newsletters(db, agentId, email).Send(theirsId));
        Assert.IsType<NotFoundResult>(await Newsletters(db, agentId, email).Send(new NewsLetterSendViewModel
        {
            NewsLetterId = theirsId, AudienceType = NewsLetterAudienceType.AllSubscribers, SendNow = true
        }));

        // Their own newsletter to another adviser's group or client, now or for later: nothing is made.
        foreach (var sendNow in new[] { true, false })
        {
            var toTheirGroup = Newsletters(db, agentId, email);
            await toTheirGroup.Send(new NewsLetterSendViewModel
            {
                NewsLetterId = mineId, AudienceType = NewsLetterAudienceType.AccountType, ClientCategoryId = theirGroupId,
                SendNow = sendNow, ScheduledAt = sendNow ? null : nextWeek
            });
            Assert.Null(toTheirGroup.TempData["Success"]);

            var toTheirClient = Newsletters(db, agentId, email);
            await toTheirClient.Send(new NewsLetterSendViewModel
            {
                NewsLetterId = mineId, AudienceType = NewsLetterAudienceType.IndividualClient, ClientId = strangerId,
                SendNow = sendNow, ScheduledAt = sendNow ? null : nextWeek
            });
            Assert.Null(toTheirClient.TempData["Success"]);
            db.ChangeTracker.Clear();
        }
        Assert.False(await db.NewsLetterSends.AnyAsync());
        await NewsletterJob(db, email).RunAsync();
        Assert.Empty(email.To);
    }

    [Fact]
    public async Task A_newsletter_scheduled_for_later_is_kept_for_that_time_on_the_advisers_clock_and_is_not_sent_before()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAdviserAsync(db, "nllater", Pacific);
        db.Clients.Add(Person(agentId, "nllater", onNewsletterList: true));
        var newsletter = new NewsLetter { AgentUserId = agentId, Subject = "January news", HtmlBody = "<p>Hello</p>" };
        db.NewsLetters.Add(newsletter);
        await db.SaveChangesAsync();
        var newsletterId = newsletter.Id;
        db.ChangeTracker.Clear();
        var email = new RecordingEmail();
        var nineNextWeek = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(7).AddHours(9), DateTimeKind.Unspecified);

        var later = Newsletters(db, agentId, email);
        Assert.IsType<RedirectToActionResult>(await later.Send(new NewsLetterSendViewModel
        {
            NewsLetterId = newsletterId, AudienceType = NewsLetterAudienceType.AllSubscribers, SendNow = false, ScheduledAt = nineNextWeek
        }));
        Assert.StartsWith("Newsletter send scheduled for ", Assert.IsType<string>(later.TempData["Success"]));
        db.ChangeTracker.Clear();
        var send = await db.NewsLetterSends.AsNoTracking().SingleAsync();
        AssertPacificNine(nineNextWeek, send.ScheduledAt);
        Assert.Equal(NewsLetterSendStatus.Scheduled, send.Status);

        await NewsletterJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        Assert.Empty(email.To);
        Assert.Equal(NewsLetterSendStatus.Scheduled, (await db.NewsLetterSends.AsNoTracking().SingleAsync()).Status);
    }

    // ---------------------------------------------------------------- harness: SuperAdmin's Details

    private const string InvoiceNumber = "IPRO-2098-250001";
    private const string SubscriptionId = "I-B25DET0001";
    private const string TransactionId = "8SA25001AA000001A";
    private const string EmailInvoiceButton = "<i class=\"fas fa-envelope me-1\"></i>Email";   // the button beside a paid invoice

    private sealed record MoneySeed(int AgentId, int BillingId, string PackageName);

    private static AgentUser NewAgent(int ruleId) => new()
    {
        UserName = $"b25-{Guid.NewGuid():N}"[..20],
        Email = $"b25-{Guid.NewGuid():N}"[..12] + "@example.com",
        FirstName = "Test",
        LastName = "Adviser",
        DomainName = $"b25-{Guid.NewGuid():N}"[..24],
        PackageId = ruleId,
        IsActive = true,
        CreatedAt = DateTime.UtcNow.AddDays(-40)
    };

    private static EBilling NewBilling(int agentId, int ruleId, BillingStatus status, string subscriptionId, DateTime createdAt) => new()
    {
        AgentUserId = agentId,
        BillingRuleId = ruleId,
        PayPalSubscriptionId = subscriptionId,
        Amount = 40m,
        Status = status,
        Period = BillingPeriod.Monthly,
        StartDate = createdAt,
        CreatedAt = createdAt
    };

    // An adviser with an active subscription, one paid invoice, one change, and two activity entries (one of billing).
    private static async Task<MoneySeed> SeedMoneyAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();
        var rule = new BillingRule { PackageName = $"Pk-{Guid.NewGuid():N}"[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = NewAgent(rule.Id);
        db.Add(agent);
        await db.SaveChangesAsync();
        var billing = NewBilling(agent.Id, rule.Id, BillingStatus.Active, SubscriptionId, DateTime.UtcNow.AddMonths(-1));
        db.Add(billing);
        await db.SaveChangesAsync();
        db.Add(new Invoice
        {
            AgentUserId = agent.Id, BillingId = billing.Id, InvoiceNumber = InvoiceNumber, SubTotal = 100.00m, TaxAmount = 13.00m,
            TaxRate = 0.13m, TaxRegion = "Ontario HST", Total = 113.00m, Currency = "CAD", PayPalTransactionId = TransactionId,
            IssuedAt = DateTime.UtcNow.AddDays(-3), IsPaid = true
        });
        db.Add(new SubscriptionChange
        {
            AgentUserId = agent.Id, RequestedBillingRuleId = rule.Id, BillingId = billing.Id, ChangeType = SubscriptionChangeType.Cancel,
            Status = SubscriptionChangeStatus.Pending, EffectiveDate = DateTime.UtcNow.AddDays(20), AmountDue = 77.77m
        });
        db.Add(new OperateLog { AgentUserId = agent.Id, Module = "Billing", Action = "InvoicePaid", Description = $"Invoice {InvoiceNumber} paid, 113.00 CAD, {TransactionId}" });
        db.Add(new OperateLog { AgentUserId = agent.Id, Module = "Profile", Action = "Edit", Description = "Profile changed by the adviser" });
        await db.SaveChangesAsync();
        return new MoneySeed(agent.Id, billing.Id, rule.PackageName);
    }

    // No amount, invoice, PayPal id or money panel anywhere on the page.
    private static void AssertNoMoney(string html)
    {
        Assert.DoesNotContain(InvoiceNumber, html);
        Assert.DoesNotContain(SubscriptionId, html);
        Assert.DoesNotContain(TransactionId, html);
        Assert.DoesNotContain("113.00", html);
        Assert.DoesNotContain("40.00", html);
        Assert.DoesNotContain("77.77", html);
        Assert.DoesNotContain("Next billing:", html);
        Assert.DoesNotContain("Subscription History", html);
        Assert.DoesNotContain("Retry / Change History", html);
        Assert.DoesNotContain("No invoices yet.", html);
        Assert.DoesNotContain("Open Invoices", html);
        Assert.DoesNotContain("Failed Payments", html);
        Assert.DoesNotContain("Billing Events", html);
        Assert.DoesNotContain(EmailInvoiceButton, html);
    }

    private static ClaimsPrincipal SuperAdmin() =>
        Lock583.User(new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", AdminRoles.SuperAdmin));

    private static ClaimsPrincipal Support() =>
        Lock583.User(new Claim(ClaimTypes.NameIdentifier, "2"), new Claim(ClaimTypes.Name, "helper"), new Claim("Role", AdminRoles.Support));

    // The Details action reads the platform's time zone from the request's services; nothing else is needed there.
    private static AdminAgentsController Details(IPRODbContext db, ClaimsPrincipal user)
    {
        var uow = new UnitOfWork(db);
        var requestServices = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .BuildServiceProvider();
        var http = new DefaultHttpContext { User = user, RequestServices = requestServices };
        return new AdminAgentsController(
            new AgentService(uow, new PasswordHasher<AgentUser>()), new WebsiteService(uow), uow, null!,
            new PasswordHasher<AgentUser>(), NullLogger<AdminAgentsController>.Instance, new AdminAuditLogService(uow), db,
            new ServiceCollection().BuildServiceProvider())
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };
    }

    // The admin app's own compiled view, rendered for the given admin with what the action handed it (no layout).
    private static async Task<string> RenderAdminAsync(string viewPath, ViewDataDictionary viewData, ClaimsPrincipal user)
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new Microsoft.AspNetCore.Builder.WebApplicationOptions
        {
            ApplicationName = typeof(AdminReportsController).Assembly.GetName().Name,
            ContentRootPath = Path.Combine(Lock583.RepoRoot(), "src", "IPRO.Admin"),
            EnvironmentName = "Production",
        });
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(AdminReportsController).Assembly);
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = user };
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "render"));
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var engine = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Mvc.Razor.IRazorViewEngine>();
        var found = engine.GetView(executingFilePath: null, viewPath: viewPath, isMainPage: false);
        Assert.True(found.Success, $"{viewPath} was not found among the admin app's compiled views");
        await using var writer = new StringWriter();
        await found.View!.RenderAsync(new Microsoft.AspNetCore.Mvc.Rendering.ViewContext(
            actionContext, found.View, viewData, new TempDataDictionary(http, new NoTempData()), writer, new HtmlHelperOptions()));
        return writer.ToString();
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    // ---------------------------------------------------------------- harness: the portal's sends

    // Records who was emailed; every email is accepted.
    private sealed class RecordingEmail : IEmailService
    {
        public List<string> To { get; } = new();

        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            To.Add(toEmail);
            return Task.FromResult(EmailSendResult.Sent($"b25-{To.Count}"));
        }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => throw new NotSupportedException();
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => throw new NotSupportedException();
    }

    // An adviser whose mail may go out (a trial that has not ended), on the given clock.
    private static async Task<int> SeedAdviserAsync(IPRODbContext db, string prefix, string? timeZone = null)
    {
        var tag = Guid.NewGuid().ToString("N");
        var adviser = new AgentUser
        {
            UserName = $"b25-{prefix}-{tag}"[..20], Email = $"b25-{prefix}-{tag}"[..18] + "@example.test",
            FirstName = "Morgan", LastName = "Reid", CompanyName = "Reid Advisory", DomainName = $"b25-{prefix}-{tag}"[..24],
            Country = "Canada", Province = "Ontario", IsActive = true, TrialEndsAt = DateTime.UtcNow.AddDays(30)
        };
        if (timeZone != null) adviser.TimeZone = timeZone;
        db.Add(adviser);
        await db.SaveChangesAsync();
        return adviser.Id;
    }

    // A client with a lower-case address (a recipient row keeps the address in lower case).
    private static Client Person(int agentId, string firstName, bool onNewsletterList = false) => new()
    {
        AgentUserId = agentId, FirstName = firstName, LastName = "Reid", Email = $"{firstName}-{Guid.NewGuid():N}"[..24] + "@example.test",
        IsNewsletterSubscribed = onNewsletterList
    };

    private static string[] Sorted(params string[] addresses) => addresses.OrderBy(a => a, StringComparer.Ordinal).ToArray();

    // 9 a.m. on the adviser's Pacific clock is 16:00 or 17:00 UTC, never 9:00 UTC.
    private static void AssertPacificNine(DateTime local, DateTime storedUtc)
    {
        Assert.Equal(AgentTimeZoneHelper.ToUtc(local, Pacific), storedUtc);
        var hoursAhead = (storedUtc - local).TotalHours;
        Assert.True(hoursAhead == 7 || hoursAhead == 8, $"9 a.m. Pacific was stored {hoursAhead} hours from the time picked");
    }

    private static EmailConsentService Consent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static ClaimsPrincipal Adviser(int agentId) => Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString()));

    // "Send now" only saves the send: the dispatcher is never reached from these controllers.
    private static ECardsController Cards(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new ECardsController(db, new Lock583.GrantAll(), null!), Adviser(agentId));

    private static ELettersController Letters(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new ELettersController(db, new Lock583.GrantAll(), null!), Adviser(agentId));

    private static SocialPostsController Posts(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new SocialPostsController(db, null!, new Lock583.GrantAll()), Adviser(agentId));

    private static NewsletterController Newsletters(IPRODbContext db, int agentId, IEmailService email)
    {
        var uow = new UnitOfWork(db);
        var configuration = new ConfigurationBuilder().Build();
        return Lock583.Prepare(new NewsletterController(new NewsLetterService(uow, Consent(db), db), new ClientService(uow, db), new Lock583.GrantAll(), uow, db,
            new NewsLetterDispatcher(uow, db, email, configuration, NullLogger<NewsLetterDispatcher>.Instance), email, null!, null!, Consent(db), configuration,
            NullLogger<NewsletterController>.Instance), Adviser(agentId));
    }

    // Presses Confirm Send (send now), lets the minutely job run, and says who was emailed, in order of address.
    private static async Task<string[]> SendNowAsync(IPRODbContext db, int agentId, NewsLetterSendViewModel model)
    {
        var email = new RecordingEmail();
        var press = Newsletters(db, agentId, email);
        Assert.IsType<RedirectToActionResult>(await press.Send(model));
        Assert.Null(press.TempData["Error"]);
        Assert.Empty(email.To);   // the request mails nobody
        db.ChangeTracker.Clear();
        await NewsletterJob(db, email).RunAsync();
        db.ChangeTracker.Clear();
        return Sorted(email.To.ToArray());
    }

    // The minutely jobs, as the portal's job server builds them.
    private static NewsLetterDispatchJob NewsletterJob(IPRODbContext db, IEmailService email) =>
        new(db, new NewsLetterDispatcher(new UnitOfWork(db), db, email, new ConfigurationBuilder().Build(), NullLogger<NewsLetterDispatcher>.Instance),
            NullLogger<NewsLetterDispatchJob>.Instance);

    private static ECardDispatchJob CardJob(IPRODbContext db, IEmailService email) =>
        new(db, new ECardDispatcher(db, email, Consent(db), new ConfigurationBuilder().Build(), NullLogger<ECardDispatcher>.Instance), NullLogger<ECardDispatchJob>.Instance);

    private static ELetterDispatchJob LetterJob(IPRODbContext db, IEmailService email) =>
        new(db, new ELetterDispatcher(db, email, Consent(db), new ConfigurationBuilder().Build(), NullLogger<ELetterDispatcher>.Instance), NullLogger<ELetterDispatchJob>.Instance);
}
