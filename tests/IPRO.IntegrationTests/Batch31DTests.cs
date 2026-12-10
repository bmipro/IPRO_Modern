using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Hangfire;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the sweeps of 2026-12-10, batch 31 group D:
//   X04-04  SuperAdmin's temporary password (and the one given after a two-step hold) left a waiting reset link working
//   X05-07  the password-reset email was sent from a task nobody waited for; it is a stored job now, its token sealed
//   X06-20  a poll scheduled for a time that has gone by was sent at once
//   X02-04  (the sign-up half) a hidden test package's id posted to the sign-up form was accepted where PayPal is live
public class Batch31DTests
{
    // ---------------------------------------------------------------- X04-04

    [Fact]
    public async Task Superadmins_temporary_password_ends_a_waiting_reset_link()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var adminId = await Lock583.SeedAdminAsync(testDb, "x0404-boss");
        var agentId = await Lock583.SeedAgentAsync(testDb, "x0404a", "x0404a@example.com");
        var token = await IssueResetLinkAsync(testDb, "x0404a@example.com");
        Assert.NotNull((await StoredAsync(testDb, agentId)).PasswordResetToken);

        await using (var db = testDb.CreateContext())
        {
            var admin = Lock583.Agents(db, new RecordingLogger(), adminId, "x0404-boss");
            Assert.IsType<RedirectToActionResult>(await admin.ResetPassword(agentId));
            Assert.Contains("Temporary password for x0404a reset to:", (string)admin.TempData["Success"]!);
        }

        var stored = await StoredAsync(testDb, agentId);
        Assert.True(stored.MustChangePassword);
        Assert.Null(stored.PasswordResetToken);
        Assert.Null(stored.PasswordResetTokenExpiresAt);
        await using var check = testDb.CreateContext();
        Assert.Null(await Agents(check).GetByValidPasswordResetTokenAsync(token));
        Assert.False(await Agents(check).ResetPasswordByTokenAsync(token, "set-by-the-old-link"));
    }

    [Fact]
    public async Task The_temporary_password_after_a_two_step_hold_ends_an_advisers_waiting_reset_link()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var adminId = await Lock583.SeedAdminAsync(testDb, "x0404-chief");
        var agentId = await Lock583.SeedAgentAsync(testDb, "x0404b", "x0404b@example.com");
        var account = TwoStepAccount.Adviser(agentId);
        await using (var db = testDb.CreateContext())
        {
            await TwoStepStore.EnableAsync(db, account, TwoStepMethods.Email, null, 0, DateTime.UtcNow);
            await db.Database.ExecuteSqlRawAsync("UPDATE `TwoStepSignIns` SET `WrongCodes` = {0} WHERE `AgentUserId` = {1} AND `TeamMemberId` = {2}",
                TwoStepStore.WrongCodesBeforeHold, account.AgentUserId, account.TeamMemberId);
        }
        var token = await IssueResetLinkAsync(testDb, "x0404b@example.com");
        var hashBefore = (await StoredAsync(testDb, agentId)).PasswordHash;

        await using (var db = testDb.CreateContext())
        {
            var admin = TwoStep593.Agents(db, adminId, new TwoStep593.RecordingEmail());
            Assert.IsType<RedirectToActionResult>(await admin.ResetTwoStep(agentId));
            Assert.Contains("temporary password is now", (string)admin.TempData["Success"]!);
        }

        var stored = await StoredAsync(testDb, agentId);
        Assert.NotEqual(hashBefore, stored.PasswordHash);
        Assert.Null(stored.PasswordResetToken);
        Assert.Null(stored.PasswordResetTokenExpiresAt);
        await using var check = testDb.CreateContext();
        Assert.Null(await Agents(check).GetByValidPasswordResetTokenAsync(token));
    }

    // ---------------------------------------------------------------- X05-07

    [Fact]
    public async Task The_reset_email_is_stored_as_a_job_that_holds_the_token_sealed_and_sends_only_a_link_still_waiting()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var adminId = await Lock583.SeedAdminAsync(testDb, "x0507-boss");
        var agentId = await Lock583.SeedAgentAsync(testDb, "x0507a", "x0507a@example.com");
        var jobs = new RecordingJobClient();

        await using (var db = testDb.CreateContext())
        {
            var page = Portal(db, Lock583.Config, Scopes(jobs, recurringDisabled: null));
            Assert.IsType<RedirectToActionResult>(await page.ForgotPassword("x0507a@example.com"));
            // An address with no account: the same answer, and nothing stored.
            Assert.IsType<RedirectToActionResult>(await page.ForgotPassword("x0507-nobody@example.com"));
        }

        var queued = Assert.Single(jobs.Created);
        Assert.Equal(typeof(PasswordResetEmailJob), queued.Type);
        Assert.Equal(nameof(PasswordResetEmailJob.RunAsync), queued.Method.Name);
        Assert.Equal(2, queued.Args.Count);
        Assert.Equal((object)agentId, queued.Args[0]);
        // What the job tables keep is the seal: it opens only with the app's keys, to the token whose hash the row holds.
        var sealedToken = Assert.IsType<string>(queued.Args[1]);
        var token = TwoStep593.Protection.CreateProtector(PasswordResetEmailJob.TokenPurpose).Unprotect(sealedToken);
        Assert.DoesNotContain(token, sealedToken);
        Assert.Equal(AccountLinkTokens.Hash(token), (await StoredAsync(testDb, agentId)).PasswordResetToken);

        // The job the email becomes: the letter, to the adviser, with the link that opens Reset Password.
        var email = new TestEmailRecorder();
        await using (var db = testDb.CreateContext())
            await Job(db, email).RunAsync(agentId, sealedToken);
        var sent = Assert.Single(email.Sent);
        Assert.Equal("x0507a@example.com", sent.To);
        Assert.Equal(PasswordResetEmailJob.Subject, sent.Subject);
        Assert.Contains("https://app.example.test/Account/ResetPassword?token=" + System.Net.WebUtility.UrlEncode(token), sent.Html);
        await using (var db = testDb.CreateContext())
            Assert.NotNull(await Agents(db).GetByValidPasswordResetTokenAsync(token));

        // The email service says "not right now" (busy, or its hourly limit): the job fails so that Hangfire tries it
        // again, where it used to end as done with nothing sent. A service that is not set up is not tried again.
        await using (var db = testDb.CreateContext())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Job(db, new SayingEmail(EmailSendResult.FailedTransient(EmailSendText.Busy, "429"))).RunAsync(agentId, sealedToken));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Job(db, new SayingEmail(EmailSendResult.Deferred(TimeSpan.FromMinutes(2)))).RunAsync(agentId, sealedToken));
            await Job(db, new SayingEmail(EmailSendResult.FailedTransient(EmailSendText.NotAvailable, "not configured"))).RunAsync(agentId, sealedToken);
            await Job(db, new SayingEmail(EmailSendResult.Failed(EmailSendText.Refused, "400"))).RunAsync(agentId, sealedToken);
        }

        // A seal that cannot be opened: no email, and the job does not fail over and over.
        await using (var db = testDb.CreateContext())
            await Job(db, email).RunAsync(agentId, "not-a-seal");
        Assert.Single(email.Sent);

        // The link has been ended (here by SuperAdmin's temporary password, X04-04): a late or repeated run mails nothing.
        await using (var db = testDb.CreateContext())
            Assert.IsType<RedirectToActionResult>(await Lock583.Agents(db, new RecordingLogger(), adminId, "x0507-boss").ResetPassword(agentId));
        await using (var db = testDb.CreateContext())
            await Job(db, email).RunAsync(agentId, sealedToken);
        Assert.Single(email.Sent);
    }

    [Fact]
    public async Task A_reset_link_whose_hour_has_run_out_is_not_mailed_by_a_late_job()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "x0507b", "x0507b@example.com");
        var token = await IssueResetLinkAsync(testDb, "x0507b@example.com");
        var email = new TestEmailRecorder();

        await using (var db = testDb.CreateContext())
        {
            Assert.False(await PasswordResetEmailJob.SendAsync(db, email, Lock583.Config, NullLogger.Instance, agentId, token, DateTime.UtcNow.AddMinutes(61)));
            Assert.False(await PasswordResetEmailJob.SendAsync(db, email, Lock583.Config, NullLogger.Instance, agentId, "another-token-that-is-not-the-accounts", DateTime.UtcNow));
        }
        Assert.Empty(email.Sent);

        await using (var db = testDb.CreateContext())
            Assert.True(await PasswordResetEmailJob.SendAsync(db, email, Lock583.Config, NullLogger.Instance, agentId, token, DateTime.UtcNow));
        Assert.Single(email.Sent);
    }

    [Fact]
    public async Task With_no_job_server_or_no_job_client_the_reset_email_is_not_stored_and_still_goes_in_the_background()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await Lock583.SeedAgentAsync(testDb, "x0507c", "x0507c@example.com");
        await Lock583.SeedAgentAsync(testDb, "x0507d", "x0507d@example.com");

        // An instance that runs no job server (Jobs:RecurringDisabled): nothing is stored there.
        var jobs = new RecordingJobClient();
        await using (var db = testDb.CreateContext())
            Assert.IsType<RedirectToActionResult>(await Portal(db, Lock583.Config, Scopes(jobs, recurringDisabled: "true")).ForgotPassword("x0507c@example.com"));
        Assert.Empty(jobs.Created);

        // No job client at all: the email is sent in the background, as before the change.
        var email = new RecordingEmail();
        var background = new ServiceCollection()
            .AddScoped<IPRODbContext>(_ => testDb.CreateContext())
            .AddSingleton<IEmailService>(email)
            .AddSingleton<IConfiguration>(Lock583.Config)
            .AddSingleton<ILogger<AccountController>>(new RecordingLogger().For<AccountController>())
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        await using (var db = testDb.CreateContext())
            Assert.IsType<RedirectToActionResult>(await Portal(db, Lock583.Config, background).ForgotPassword("x0507d@example.com"));
        for (var waited = 0; waited < 300 && email.Sent.IsEmpty; waited++) await Task.Delay(100);
        var sent = Assert.Single(email.Sent);
        Assert.Equal("x0507d@example.com", sent.To);
        Assert.Equal(PasswordResetEmailJob.Subject, sent.Subject);
        Assert.Contains("/Account/ResetPassword?token=", sent.Html);
    }

    // ---------------------------------------------------------------- X06-20

    [Fact]
    public async Task A_poll_scheduled_for_a_time_that_has_gone_by_is_refused_and_nothing_is_sent()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "x0620a", "x0620a@example.test");   // no zone saved: Eastern
        var surveyId = await SeedDraftPollAsync(testDb, agentId);
        await using var db = testDb.CreateContext();
        var email = new TestEmailRecorder();
        var controller = Polls(db, agentId, email);

        var yesterday = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, AgentTimeZoneHelper.DefaultTimeZone).AddDays(-1);
        var result = await controller.Send(new PollSendViewModel
        {
            PollSurveyId = surveyId, SendNow = false, ScheduledAt = yesterday, AudienceType = NewsLetterAudienceType.AllSubscribers
        });

        Assert.IsType<ViewResult>(result);
        Assert.Equal(AgentTimeZoneHelper.ChooseALaterTime, Assert.Single(controller.ModelState[nameof(PollSendViewModel.ScheduledAt)]!.Errors).ErrorMessage);
        Assert.False(await db.PollSends.AsNoTracking().AnyAsync(s => s.PollSurveyId == surveyId));
        Assert.Equal(PollSurveyStatus.Draft, (await db.PollSurveys.AsNoTracking().SingleAsync(p => p.Id == surveyId)).Status);
        Assert.Empty(email.Sent);
    }

    [Fact]
    public async Task A_polls_later_time_is_read_in_the_advisers_own_time_zone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        const string newfoundland = "(GMT-03:30) Newfoundland";
        const string pacific = "(GMT-08:00) Pacific Time (US & Canada)";
        Assert.Contains(newfoundland, AgentTimeZoneHelper.Options);
        Assert.Contains(pacific, AgentTimeZoneHelper.Options);

        // East of the default zone: half an hour ago on the adviser's clock would be an hour from now on an Eastern one.
        var eastId = await Lock583.SeedAgentAsync(testDb, "x0620b", "x0620b@example.test");
        await SetTimeZoneAsync(testDb, eastId, newfoundland);
        var eastPoll = await SeedDraftPollAsync(testDb, eastId);
        await using (var db = testDb.CreateContext())
        {
            var controller = Polls(db, eastId, new TestEmailRecorder());
            var result = await controller.Send(new PollSendViewModel
            {
                PollSurveyId = eastPoll, SendNow = false, AudienceType = NewsLetterAudienceType.AllSubscribers,
                ScheduledAt = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, newfoundland).AddMinutes(-30)
            });
            Assert.IsType<ViewResult>(result);
            Assert.Equal(AgentTimeZoneHelper.ChooseALaterTime, Assert.Single(controller.ModelState[nameof(PollSendViewModel.ScheduledAt)]!.Errors).ErrorMessage);
            Assert.False(await db.PollSends.AsNoTracking().AnyAsync(s => s.PollSurveyId == eastPoll));
        }

        // West of it: half an hour from now on the adviser's clock is hours ago on an Eastern one, and is still accepted.
        var westId = await Lock583.SeedAgentAsync(testDb, "x0620c", "x0620c@example.test");
        await SetTimeZoneAsync(testDb, westId, pacific);
        var westPoll = await SeedDraftPollAsync(testDb, westId);
        await using (var db = testDb.CreateContext())
        {
            var controller = Polls(db, westId, new TestEmailRecorder());
            var result = await controller.Send(new PollSendViewModel
            {
                PollSurveyId = westPoll, SendNow = false, AudienceType = NewsLetterAudienceType.AllSubscribers,
                ScheduledAt = AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, pacific).AddMinutes(30)
            });
            Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(result).ActionName);
            var send = await db.PollSends.AsNoTracking().SingleAsync(s => s.PollSurveyId == westPoll);
            Assert.Equal(PollSendStatus.Scheduled, send.Status);
            Assert.True(send.ScheduledAt > DateTime.UtcNow, $"stored for {send.ScheduledAt:u}");
        }
    }

    // ---------------------------------------------------------------- X02-04 (sign-up)

    [Fact]
    public async Task Sign_up_refuses_a_hidden_test_package_where_PayPal_is_live_and_only_there()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int hiddenId, offeredId;
        await using (var db = testDb.CreateContext())
        {
            var hidden = new BillingRule { PackageName = "QA X0204 (Daily)", MonthlyPrice = 5m, AnnualPrice = 50m, IsActive = true, IsHiddenTestPackage = true };
            var offered = new BillingRule { PackageName = "Offered X0204", MonthlyPrice = 40m, AnnualPrice = 400m, IsActive = true };
            db.AddRange(hidden, offered);
            await db.SaveChangesAsync();
            hiddenId = hidden.Id;
            offeredId = offered.Id;
        }
        const string refusal = "Please choose an active package.";

        // PayPal live: the hidden package's id is refused like a package that is not on sale; one on sale is not.
        Assert.Contains(refusal, await SignUpErrorsAsync(testDb, hiddenId, payPalSandbox: "false"));
        Assert.DoesNotContain(refusal, await SignUpErrorsAsync(testDb, offeredId, payPalSandbox: "false"));
        // The sandbox (and no setting at all, which PayPalSettings reads as the sandbox): the QA sign-up still works.
        Assert.DoesNotContain(refusal, await SignUpErrorsAsync(testDb, hiddenId, payPalSandbox: "true"));
        Assert.DoesNotContain(refusal, await SignUpErrorsAsync(testDb, hiddenId, payPalSandbox: null));

        await using var check = testDb.CreateContext();
        Assert.False(await check.AgentUsers.AnyAsync(a => a.Email == "x0204@example.com"));
    }

    // ---------------------------------------------------------------- helpers

    private static AgentService Agents(IPRODbContext db) => new(new UnitOfWork(db), new PasswordHasher<AgentUser>());

    private static async Task<AgentUser> StoredAsync(TestDatabase testDb, int agentId)
    {
        await using var db = testDb.CreateContext();
        return await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId);
    }

    // A reset link asked for on the Forgot Password page; the token is what the email would carry.
    private static async Task<string> IssueResetLinkAsync(TestDatabase testDb, string email)
    {
        await using var db = testDb.CreateContext();
        var issued = await Agents(db).InitiatePasswordResetAsync(email);
        Assert.NotNull(issued);
        return issued!.Token;
    }

    private sealed class SayingEmail : IEmailService
    {
        private readonly EmailSendResult _answer;
        public SayingEmail(EmailSendResult answer) => _answer = answer;
        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            Task.FromResult(_answer);
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(false);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(false);
    }

    private static PasswordResetEmailJob Job(IPRODbContext db, IEmailService email) =>
        new(db, email, Lock583.Config, NullLogger<PasswordResetEmailJob>.Instance, TwoStep593.Protection);

    // The portal's account pages with the scope factory the app gives them (Lock583.Portal passes none).
    private static AccountController Portal(IPRODbContext db, IConfiguration configuration, IServiceScopeFactory? scopes)
    {
        var notices = new RecordingLockNotices();
        var log = new RecordingLogger();
        var uow = new UnitOfWork(db);
        return Lock583.Prepare(new AccountController(
            new AgentService(uow, new PasswordHasher<AgentUser>()), new TestEmailRecorder(), uow, null!, db,
            null!, null!, log.For<AccountController>(), configuration, scopes!, new PasswordHasher<TeamMember>(), notices,
            new TwoStepGate(db, new EphemeralDataProtectionProvider(), new RecordingTwoStepNotices(), notices, log.For<TwoStepGate>())));
    }

    // A scope with the job client, the configuration (Jobs:RecurringDisabled) and Data Protection the app has.
    private static IServiceScopeFactory Scopes(RecordingJobClient jobs, string? recurringDisabled) =>
        new ServiceCollection()
            .AddSingleton<IBackgroundJobClient>(jobs)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:RecurringDisabled"] = recurringDisabled })
                .Build())
            .AddSingleton(TwoStep593.Protection)
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

    private static async Task<int> SeedDraftPollAsync(TestDatabase testDb, int agentId)
    {
        await using var db = testDb.CreateContext();
        var survey = new PollSurvey { AgentUserId = agentId, Title = "Spring check-in", Subject = "One question" };
        db.Add(survey);
        await db.SaveChangesAsync();
        db.Add(new PollQuestion { PollSurveyId = survey.Id, Text = "Shall we meet in April?", SortOrder = 1 });
        await db.SaveChangesAsync();
        return survey.Id;
    }

    private static async Task SetTimeZoneAsync(TestDatabase testDb, int agentId, string timeZone)
    {
        await using var db = testDb.CreateContext();
        var agent = await db.AgentUsers.SingleAsync(a => a.Id == agentId);
        agent.TimeZone = timeZone;
        await db.SaveChangesAsync();
    }

    // The real dispatcher behind the controller, with an email service that records (as Batch17PollTests).
    private static PollsController Polls(IPRODbContext db, int agentId, TestEmailRecorder email)
    {
        var consent = new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var dispatcher = new PollDispatcher(db, email, consent, Lock583.Config, NullLogger<PollDispatcher>.Instance);
        return Lock583.Prepare(new PollsController(db, new ClientService(new UnitOfWork(db), db), new Lock583.GrantAll(), dispatcher, consent),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
    }

    // The real Register action posted with `packageId` and a verify code that is wrong, so no account is ever made:
    // the sentences the page would show. `payPalSandbox`: the PayPal:IsSandbox setting, or null for none.
    private static async Task<List<string>> SignUpErrorsAsync(TestDatabase testDb, int packageId, string? payPalSandbox)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["App:BaseUrl"] = "https://app.example.test", ["App:TemporarySiteRootDomain"] = "free.example.test",
                ["PayPal:IsSandbox"] = payPalSandbox
            })
            .Build();
        await using var db = testDb.CreateContext();
        var controller = Portal(db, configuration, scopes: null);
        controller.HttpContext.Session.SetString("RegistrationVerifyCode", "246810");
        var result = await controller.Register(new AgentRegistrationViewModel
        {
            FirstName = "Sam", LastName = "Okafor", Email = "x0204@example.com", CompanyName = "Okafor Advisory", City = "Toronto",
            Province = "Ontario", PostalCode = "M5V 2T6", Country = "Canada", Phone = "416-555-0100", BusinessType = "Accountant",
            PackageId = packageId, Password = "a-long-password", ConfirmPassword = "a-long-password"
        }, "135790", acceptTerms: true);
        Assert.IsType<ViewResult>(result);
        var errors = controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();
        Assert.Contains("Verify code is incorrect.", errors);
        return errors;
    }
}
