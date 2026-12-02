using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Utility;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using EBilling = IPRO.Entities.Billing;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26, O02-07; the owner's decision 25): the privacy policy says an account is kept 30 days after
// it is cancelled and then deleted, and nothing listed or reminded. CancelledAccountsDueJob.ListAsync works out the
// accounts more than 30 days past the date they were paid up to; SuperAdmin -> Agents shows them under "Cancelled
// more than 30 days ago" with Delete (the erasure preview) beside each; once a night iPro's mailbox gets one email
// naming the accounts new on the list. Nothing is deleted.
public class CancelledAccountsDue683Tests
{
    // A fixed night, so day counts do not depend on when the tests run.
    private static readonly DateTime Night = new(2027, 3, 10, 9, 50, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Only_accounts_that_ended_after_paying_and_are_more_than_30_days_past_their_paid_up_date_are_due()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        var (cancelled, cancelledRule) = await AgentAsync(db, "Cancelled Co");
        await EndedAsync(db, cancelled, cancelledRule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-40), cancelledAt: Night.AddDays(-60));
        var (expired, expiredRule) = await AgentAsync(db, "Expired Co");
        await EndedAsync(db, expired, expiredRule, BillingStatus.Expired, paidThrough: Night.AddDays(-35), cancelledAt: Night.AddDays(-35));
        var (paymentFailed, failedRule) = await AgentAsync(db, "Payment Failed Co");
        await EndedAsync(db, paymentFailed, failedRule, BillingStatus.Failed, paidThrough: null, cancelledAt: Night.AddDays(-44), nextBilling: Night.AddDays(-45));
        var (oldStyle, oldRule) = await AgentAsync(db, "Old Style Co");
        await EndedAsync(db, oldStyle, oldRule, BillingStatus.Cancelled, paidThrough: null, cancelledAt: Night.AddDays(-70));

        // Not due: a sign-up that never paid (decision 24's job), one who came back, one with a checkout under way,
        // one suspended in SuperAdmin, one only 10 days past, one on a trial that never had a subscription.
        var (neverPaid, neverPaidRule) = await AgentAsync(db, "Never Paid Co");
        await EndedAsync(db, neverPaid, neverPaidRule, BillingStatus.Cancelled, paidThrough: null, cancelledAt: Night.AddDays(-60), paidInvoice: false);
        await EndedAsync(db, neverPaid, neverPaidRule, BillingStatus.Expired, paidThrough: null, cancelledAt: Night.AddDays(-50), paidInvoice: false);
        var (cameBack, cameBackRule) = await AgentAsync(db, "Came Back Co");
        await EndedAsync(db, cameBack, cameBackRule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-90), cancelledAt: Night.AddDays(-100));
        await EndedAsync(db, cameBack, cameBackRule, BillingStatus.Active, paidThrough: null, cancelledAt: null, nextBilling: Night.AddDays(20));
        var (checkout, checkoutRule) = await AgentAsync(db, "Checkout Co");
        await EndedAsync(db, checkout, checkoutRule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-90), cancelledAt: Night.AddDays(-100));
        await EndedAsync(db, checkout, checkoutRule, BillingStatus.Pending, paidThrough: null, cancelledAt: null, paidInvoice: false, createdAt: Night.AddDays(-5));
        // Due: a checkout begun 60 days ago and never approved stays Pending for good; it does not keep the account off.
        var (staleCheckout, staleCheckoutRule) = await AgentAsync(db, "Stale Checkout Co");
        await EndedAsync(db, staleCheckout, staleCheckoutRule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-50), cancelledAt: Night.AddDays(-60));
        await EndedAsync(db, staleCheckout, staleCheckoutRule, BillingStatus.Pending, paidThrough: null, cancelledAt: null, paidInvoice: false, createdAt: Night.AddDays(-60));
        var (suspended, suspendedRule) = await AgentAsync(db, "Suspended Co", a => { a.IsActive = false; a.SuspendedAt = Night.AddDays(-100); a.DataReviewDueAt = Night.AddDays(265); });
        await EndedAsync(db, suspended, suspendedRule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-90), cancelledAt: Night.AddDays(-100));
        var (recent, recentRule) = await AgentAsync(db, "Recent Co");
        await EndedAsync(db, recent, recentRule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-10), cancelledAt: Night.AddDays(-25));
        await AgentAsync(db, "Trial Only Co", a => a.TrialEndsAt = Night.AddDays(-60));

        // A team member goes with its adviser's account: it is never a row of its own.
        db.Add(new TeamMember { AgentUserId = cancelled, FullName = "Tess Member", Email = $"{Guid.NewGuid():N}@example.com", PasswordHash = "x" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var due = await CancelledAccountsDueJob.ListAsync(db, Night);

        Assert.Equal(new[] { cancelled, expired, oldStyle, paymentFailed, staleCheckout }.OrderBy(i => i), due.Select(d => d.AgentUserId).OrderBy(i => i));
        var row = due.Single(d => d.AgentUserId == cancelled);
        Assert.Equal("Cancelled Co", row.Company);
        Assert.Equal(Night.AddDays(-40).Date, row.PaidUpTo.Date);
        Assert.Equal(10, row.DaysPast30);
        Assert.Equal(await db.BillingRules.Where(r => r.Id == cancelledRule).Select(r => r.PackageName).SingleAsync(), row.Plan);
        Assert.Equal(Night.AddDays(-45).Date, due.Single(d => d.AgentUserId == paymentFailed).PaidUpTo.Date);   // the payment that failed
        Assert.Equal(Night.AddDays(-70).Date, due.Single(d => d.AgentUserId == oldStyle).PaidUpTo.Date);        // no paid-through date: the day it ended
        Assert.Equal(oldStyle, due[0].AgentUserId);   // the longest past first
    }

    [Fact]
    public async Task Day_30_after_the_paid_up_date_is_not_due_and_day_31_is()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var paidUpTo = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var (agent, rule) = await AgentAsync(db, "Thirty Co");
        await EndedAsync(db, agent, rule, BillingStatus.Cancelled, paidThrough: paidUpTo, cancelledAt: paidUpTo.AddDays(-5));

        Assert.Empty(await CancelledAccountsDueJob.ListAsync(db, new DateTime(2027, 1, 31, 23, 30, 0, DateTimeKind.Utc)));   // day 30
        var due = Assert.Single(await CancelledAccountsDueJob.ListAsync(db, new DateTime(2027, 2, 1, 0, 30, 0, DateTimeKind.Utc)));   // day 31
        Assert.Equal(agent, due.AgentUserId);
        Assert.Equal(1, due.DaysPast30);
    }

    [Fact]
    public async Task A_newly_due_account_is_emailed_to_iPro_once_and_not_again_the_next_night_and_nothing_is_deleted()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (first, firstRule) = await AgentAsync(db, "First Due Co");
        await EndedAsync(db, first, firstRule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-40), cancelledAt: Night.AddDays(-50));
        // Paid up to 29 days before the first night: day 31 two nights later.
        var (later, laterRule) = await AgentAsync(db, "Later Due Co");
        await EndedAsync(db, later, laterRule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-29), cancelledAt: Night.AddDays(-35));
        var email = new RecordingEmail();
        var job = Job(db, email);

        Assert.Equal(1, await job.RunAsync(Night));
        var sent = Assert.Single(email.Sent);
        Assert.Equal("owner@example.com", sent.To);
        Assert.Null(sent.CustomArgs);   // iPro's own mail: nothing that counts against an adviser's sending
        Assert.Equal("Cancelled more than 30 days ago: 1 account ready to delete", sent.Subject);
        Assert.Contains("First Due Co", sent.Html);
        Assert.DoesNotContain("Later Due Co", sent.Html);
        Assert.Contains("Cancelled more than 30 days ago: ready to delete. Deleting keeps iPro", sent.Html);
        Assert.Contains("https://admin.example.com/Agents?status=cancelled-due", sent.Html);
        Assert.Contains("https://admin.example.com/Agents?status=cancelled-due", sent.Text);

        Assert.Equal(0, await job.RunAsync(Night.AddDays(1)));   // still on the list, not new: no second email
        Assert.Single(email.Sent);

        Assert.Equal(1, await job.RunAsync(Night.AddDays(2)));   // the second account's day 31
        Assert.Equal(2, email.Sent.Count);
        Assert.Contains("Later Due Co", email.Sent[1].Html);
        Assert.DoesNotContain("First Due Co", email.Sent[1].Html);

        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.AgentUsers.CountAsync(a => a.Id == first || a.Id == later));   // nothing deleted
        var lines = await db.AdminAuditLogEntries.Where(e => e.AdminUsername == CancelledAccountsDueJob.AuditUser).ToListAsync();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.Equal(CancelledAccountsDueJob.SentAction, l.Action));
    }

    [Fact]
    public async Task Nothing_is_sent_or_written_when_no_account_is_due()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (recent, rule) = await AgentAsync(db, "Recent Co");
        await EndedAsync(db, recent, rule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-10), cancelledAt: Night.AddDays(-20));
        var email = new RecordingEmail();

        Assert.Equal(0, await Job(db, email).RunAsync(Night));

        Assert.Empty(email.Sent);
        Assert.False(await db.AdminAuditLogEntries.AnyAsync(e => e.AdminUsername == CancelledAccountsDueJob.AuditUser));
    }

    [Fact]
    public async Task A_second_run_the_same_night_sends_nothing_and_an_account_that_became_due_meanwhile_goes_the_next_night()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (first, firstRule) = await AgentAsync(db, "First Due Co");
        await EndedAsync(db, first, firstRule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-40), cancelledAt: Night.AddDays(-50));
        var email = new RecordingEmail();
        var job = Job(db, email);
        Assert.Equal(1, await job.RunAsync(Night));

        // Ended half an hour after the email (PayPal's notice came late), long past its paid-up date: new on the list.
        var (late, lateRule) = await AgentAsync(db, "Late Notice Co");
        await EndedAsync(db, late, lateRule, BillingStatus.Expired, paidThrough: Night.AddDays(-40), cancelledAt: Night.AddMinutes(30));

        Assert.Equal(0, await job.RunAsync(Night.AddHours(1)));   // the same night (a retry, a second instance)
        Assert.Single(email.Sent);

        Assert.Equal(1, await job.RunAsync(Night.AddDays(1)));
        Assert.Contains("Late Notice Co", email.Sent[1].Html);
        Assert.DoesNotContain("First Due Co", email.Sent[1].Html);
    }

    [Fact]
    public async Task A_night_another_copy_of_the_job_has_claimed_sends_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (first, firstRule) = await AgentAsync(db, "First Due Co");
        await EndedAsync(db, first, firstRule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-40), cancelledAt: Night.AddDays(-50));
        db.Add(new AdminAuditLogEntry
        {
            AdminUserId = 0, AdminUsername = CancelledAccountsDueJob.AuditUser, Action = CancelledAccountsDueJob.ClaimAction,
            Details = "claimed by another copy", CreatedAt = Night.AddMinutes(-1)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var email = new RecordingEmail();

        Assert.Equal(0, await Job(db, email).RunAsync(Night));
        Assert.Empty(email.Sent);
    }

    [Fact]
    public async Task A_failed_send_takes_its_claim_back_so_the_next_run_sends()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (first, firstRule) = await AgentAsync(db, "First Due Co");
        await EndedAsync(db, first, firstRule, BillingStatus.Cancelled, paidThrough: Night.AddDays(-40), cancelledAt: Night.AddDays(-50));

        Assert.Equal(0, await Job(db, new RecordingEmail { Fail = true }).RunAsync(Night));
        db.ChangeTracker.Clear();
        Assert.False(await db.AdminAuditLogEntries.AnyAsync(e => e.AdminUsername == CancelledAccountsDueJob.AuditUser));

        var email = new RecordingEmail();
        Assert.Equal(1, await Job(db, email).RunAsync(Night.AddHours(1)));
        Assert.Contains("First Due Co", Assert.Single(email.Sent).Html);
    }

    [Fact]
    public async Task SuperAdmins_agent_list_filter_shows_each_due_account_with_Delete_opening_its_erasure_preview()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var now = DateTime.UtcNow;
        var (due, dueRule) = await AgentAsync(db, "Due Listed Co");
        await EndedAsync(db, due, dueRule, BillingStatus.Cancelled, paidThrough: now.AddDays(-40), cancelledAt: now.AddDays(-50));
        var (recent, recentRule) = await AgentAsync(db, "Recent Unlisted Co");
        await EndedAsync(db, recent, recentRule, BillingStatus.Cancelled, paidThrough: now.AddDays(-5), cancelledAt: now.AddDays(-20));

        var result = Assert.IsType<ViewResult>(await Controller(db).Index(null, CancelledAccountsDueJob.StatusFilter));
        var model = Assert.IsType<PagedResult<AgentUser>>(result.Model);
        Assert.Equal(due, Assert.Single(model.Items).Id);

        var html = await RenderAsync<PagedResult<AgentUser>>("~/Views/Agents/Index.cshtml", result.ViewData);
        Assert.Contains("Cancelled more than 30 days ago: ready to delete.", html);
        Assert.Contains("Deleting keeps iPro's invoices to them.", html);
        Assert.Contains("Due Listed Co", html);
        Assert.Contains($"href=\"/Agents/ErasurePreview/{due}\"", html);
        Assert.Contains(">10<", html.Replace(" ", string.Empty));   // days past 30
        Assert.DoesNotContain("Recent Unlisted Co", html);
        Assert.Contains("<option value=\"cancelled-due\" selected=\"selected\">Cancelled more than 30 days ago</option>", html);
    }

    [Fact]
    public void The_job_runs_once_a_night_in_a_slot_of_its_own()
    {
        var program = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Program.cs"));
        Assert.Contains("RecurringJob.AddOrUpdate<CancelledAccountsDueJob>(\"cancelled-accounts-due\", job => job.RunAsync(), \"50 9 * * *\");", program);
    }

    // ---------------------------------------------------------------- harness

    private static CancelledAccountsDueJob Job(IPRODbContext db, IEmailService email)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Signups:NotificationEmail"] = "owner@example.com",
            ["Signups:AdminBaseUrl"] = "https://admin.example.com"
        }).Build();
        return new CancelledAccountsDueJob(db, email, config, NullLogger<CancelledAccountsDueJob>.Instance);
    }

    private static async Task<(int AgentId, int RuleId)> AgentAsync(IPRODbContext db, string company, Action<AgentUser>? tweak = null)
    {
        var rule = new BillingRule { PackageName = ($"Pkg-{Guid.NewGuid():N}")[..20], MonthlyPrice = 60m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t683-{Guid.NewGuid():N}")[..20],
            Email = $"{Guid.NewGuid():N}@example.com",
            FirstName = "Casey", LastName = "Closed", CompanyName = company,
            DomainName = ($"t683-{Guid.NewGuid():N}")[..24],
            PackageId = rule.Id
        };
        tweak?.Invoke(agent);
        db.Add(agent);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (agent.Id, rule.Id);
    }

    // A billing row as the billing code leaves it, with one invoice (paid unless paidInvoice is false).
    private static async Task EndedAsync(IPRODbContext db, int agentId, int ruleId, BillingStatus status, DateTime? paidThrough, DateTime? cancelledAt,
        DateTime? nextBilling = null, bool paidInvoice = true, DateTime? createdAt = null)
    {
        var start = createdAt ?? (cancelledAt ?? Night).AddMonths(-3);
        var billing = new EBilling
        {
            AgentUserId = agentId, BillingRuleId = ruleId, PayPalSubscriptionId = ($"I-{Guid.NewGuid():N}")[..20], Amount = 60m,
            Status = status, Period = BillingPeriod.Monthly, StartDate = start, CreatedAt = start,
            NextBillingDate = nextBilling, CancelledAt = cancelledAt, PaidThroughAt = paidThrough
        };
        db.Add(billing);
        await db.SaveChangesAsync();
        db.Add(new Invoice
        {
            BillingId = billing.Id, AgentUserId = agentId, InvoiceNumber = ($"C-{Guid.NewGuid():N}")[..20], SubTotal = 60m, TaxRate = 0.13m,
            TaxAmount = 7.80m, TaxRegion = "ON HST", Total = 67.80m, IssuedAt = start, IsPaid = paidInvoice,
            PayPalTransactionId = paidInvoice ? "9SALE683" : billing.PayPalSubscriptionId
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static IPRO.Admin.Controllers.AgentsController Controller(IPRODbContext db)
    {
        var uow = new UnitOfWork(db);
        var controller = new IPRO.Admin.Controllers.AgentsController(
            new IPRO.Business.Services.AgentService(uow, new PasswordHasher<AgentUser>()),
            new IPRO.Business.Services.WebsiteService(uow),
            uow,
            DispatchProxy.Create<IPRO.Billing.IBillingService, Suspension599Tests.BillingStub>(),
            new PasswordHasher<AgentUser>(),
            NullLogger<IPRO.Admin.Controllers.AgentsController>.Instance,
            new NullAudit(),
            db,
            new ServiceCollection().BuildServiceProvider());
        var ctx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "1"), new Claim("Role", "SuperAdmin") }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(ctx, new NullTempData());
        return controller;
    }

    // The view's own markup (no layout), rendered by the real Razor engine from the admin app's compiled views with the
    // ViewData the action filled, model and ViewBag (as BuilderImportScreens571Tests.RenderAsync, which takes a model only).
    private static async Task<string> RenderAsync<TModel>(string viewPath, Microsoft.AspNetCore.Mvc.ViewFeatures.ViewDataDictionary source)
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new Microsoft.AspNetCore.Builder.WebApplicationOptions
        {
            ApplicationName = typeof(IPRO.Admin.Controllers.AgentsController).Assembly.GetName().Name,
            ContentRootPath = Path.Combine(RepoRoot(), "src", "IPRO.Admin"),
            EnvironmentName = "Production"
        });
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(IPRO.Admin.Controllers.AgentsController).Assembly);
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var http = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "owner"), new Claim("Role", "SuperAdmin") }, "test"))
        };
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "render"));
        var actionContext = new ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
        var engine = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Mvc.Razor.IRazorViewEngine>();
        var found = engine.GetView(executingFilePath: null, viewPath: viewPath, isMainPage: false);
        Assert.True(found.Success, $"{viewPath} was not found among the admin app's compiled views");
        var viewData = new Microsoft.AspNetCore.Mvc.ViewFeatures.ViewDataDictionary<TModel>(source);
        var tempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(http, new NullTempData());
        await using var writer = new StringWriter();
        await found.View!.RenderAsync(new Microsoft.AspNetCore.Mvc.Rendering.ViewContext(
            actionContext, found.View, viewData, tempData, writer, new Microsoft.AspNetCore.Mvc.ViewFeatures.HtmlHelperOptions()));
        return writer.ToString();
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    private sealed class RecordingEmail : IEmailService
    {
        public bool Fail { get; init; }
        public List<(string To, string Subject, string Html, string? Text, IDictionary<string, string>? CustomArgs)> Sent { get; } = new();
        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
            => throw new NotSupportedException("the job sends through SendDetailedAsync");
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            if (Fail) return Task.FromResult(EmailSendResult.Failed("the provider said no"));
            Sent.Add((toEmail, subject, htmlBody, textBody, customArgs));
            return Task.FromResult(EmailSendResult.Sent());
        }
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => throw new NotSupportedException();
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => throw new NotSupportedException();
    }

    private sealed class NullAudit : IPRO.Business.Interfaces.IAdminAuditLogService
    {
        public Task LogAsync(int adminUserId, string adminUsername, string action, string details) => Task.CompletedTask;
    }

    private sealed class NullTempData : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
