using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 19, group E: shared messages and notices.
// W10-10  only a success message closes by itself; errors and warnings stay until their close button is pressed.
// W12-11  the PayPal.me amount goes after the PayPal.me name, never inside a query or after an old amount.
// W11-10  an address suppressed for a hard bounce gets no appointment email (moved, or scheduled).
// W12-09  the "held until support unlocks" letter has its own subject and footer, and is retried when it could not go.
public class Batch19NoticesTests
{
    // ============================================================================================ W10-10 ==

    [Fact]
    public void Only_success_messages_close_by_themselves_and_every_kept_message_has_a_close_button()
    {
        var script = Read("src/IPRO.Web/wwwroot/js/site.js");
        Assert.Contains("document.querySelectorAll('.alert-dismissible.alert-success').forEach", script);
        Assert.DoesNotContain("querySelectorAll('.alert-dismissible')", script);

        // The messages that now stay must be closable by hand.
        var layout = Read("src/IPRO.Web/Views/Shared/_Layout.cshtml");
        foreach (var kind in new[] { "Error", "Warning" })
        {
            var line = layout.Split('\n').Single(l => l.Contains($"@TempData[\"{kind}\"]<"));
            Assert.Contains("alert-dismissible", line);
            Assert.Matches(new Regex("<button aria-label=\"Close\" type=\"button\" class=\"btn-close\" data-bs-dismiss=\"alert\">"), line);
        }
    }

    // ============================================================================================ W12-11 ==

    [Fact]
    public void The_paypal_me_amount_goes_after_the_name_even_on_a_share_link_with_a_query()
    {
        Assert.Equal("https://paypal.me/acme/120.00CAD",
            PayPalMeLinkHelper.WithAmount("https://paypal.me/acme?country.x=CA&locale.x=en_CA", 120m, "CAD"));
        Assert.Equal("https://www.paypal.me/acme/120.00USD",
            PayPalMeLinkHelper.WithAmount("https://www.paypal.me/acme/#pay", 120m, "usd"));
    }

    [Fact]
    public void An_old_amount_on_the_paypal_me_link_is_replaced_and_other_links_are_left_alone()
    {
        Assert.Equal("https://www.paypal.me/acme/75.50CAD", PayPalMeLinkHelper.WithAmount("https://www.paypal.me/acme/50/", 75.5m, "CAD"));
        Assert.Equal("https://paypal.me/legacy/113.00CAD", PayPalMeLinkHelper.WithAmount("https://paypal.me/legacy", 113m, ""));
        // No name to pay: nothing to add an amount to.
        Assert.Equal("https://paypal.me/", PayPalMeLinkHelper.WithAmount("https://paypal.me/", 10m, "CAD"));
        Assert.Equal("https://pay.example.com/acme?x=1", PayPalMeLinkHelper.WithAmount("https://pay.example.com/acme?x=1", 10m, "CAD"));
        Assert.Null(PayPalMeLinkHelper.WithAmount(null, 10m, "CAD"));
    }

    // ============================================================================================ W11-10 ==

    [Fact]
    public async Task A_moved_appointment_is_not_emailed_to_an_address_that_bounced_but_is_to_one_that_unsubscribed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var bounced = await SeedMoveClientAsync(db, "bounced@example.test", "ses:bounced:invoice");
        var unsubscribed = await SeedMoveClientAsync(db, "left@example.test", "link");
        var from = DateTime.Today.AddDays(6).AddHours(10);
        var to = DateTime.Today.AddDays(6).AddHours(14);
        var bouncedAppointment = await SeedAppointmentAsync(db, bounced, to);
        var unsubscribedAppointment = await SeedAppointmentAsync(db, unsubscribed, to);

        var email = new TestEmailRecorder();
        var notifier = new AppointmentMoveNotifier(db, email, PortalBatch598Tests.Config(), NullLogger<AppointmentMoveNotifier>.Instance);
        await notifier.NotifyAsync(bouncedAppointment, from, to);
        Assert.Empty(email.Sent);

        // An unsubscribe stops newsletters, not news of the client's own appointment (unchanged).
        await notifier.NotifyAsync(unsubscribedAppointment, from, to);
        Assert.Equal("left@example.test", Assert.Single(email.Sent).To);
    }

    [Fact]
    public async Task Scheduling_for_a_client_whose_address_bounced_sends_nothing_and_tells_the_adviser()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t1910", "t1910@example.test");
        int requestId;
        int clientId;
        await using (var seed = testDb.CreateContext())
        {
            var client = new Client
            {
                AgentUserId = agentId, FirstName = "Bo", LastName = "Bounce", Email = "bo-gone@example.test",
                EmailOptOutAt = DateTime.UtcNow.AddDays(-2), EmailOptOutSource = "acs:bounced:invoice"
            };
            seed.Clients.Add(client);
            await seed.SaveChangesAsync();
            var request = new PortalAppointmentRequest { ClientId = client.Id, Notes = "About my TFSA", PreferredDate = new DateTime(2027, 1, 12) };
            seed.PortalAppointmentRequests.Add(request);
            await seed.SaveChangesAsync();
            requestId = request.Id;
            clientId = client.Id;
        }

        var email = new TestEmailRecorder();
        await using var db = testDb.CreateContext();
        var controller = Lock583.Prepare(new PortalRequestsController(db, email, new Lock583.GrantAll(), Lock583.Config),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
        Assert.IsType<RedirectToActionResult>(await controller.Schedule(requestId, new DateTime(2027, 1, 12, 10, 0, 0)));

        Assert.Empty(email.Sent);
        var said = Assert.IsType<string>(controller.TempData["Warning"]);
        Assert.Contains("Appointment scheduled.", said);
        Assert.Contains("bounced", said);
        Assert.Null(controller.TempData["Success"]);
        await using var check = testDb.CreateContext();
        var saved = await check.PortalAppointmentRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        Assert.Equal(PortalAppointmentRequestStatus.Scheduled, saved.Status);
        Assert.Equal(saved.ClientFollowUpId, (await check.ClientFollowUps.AsNoTracking().SingleAsync(f => f.ClientId == clientId)).Id);
    }

    [Fact]
    public async Task Declining_a_request_from_a_client_whose_address_bounced_sends_nothing_and_tells_the_adviser()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t1911", "t1911@example.test");
        int requestId;
        await using (var seed = testDb.CreateContext())
        {
            var client = new Client
            {
                AgentUserId = agentId, FirstName = "Di", LastName = "Gone", Email = "di-gone@example.test",
                EmailOptOutAt = DateTime.UtcNow.AddDays(-2), EmailOptOutSource = "acs:bounced:invoice"
            };
            seed.Clients.Add(client);
            await seed.SaveChangesAsync();
            var request = new PortalAppointmentRequest { ClientId = client.Id, Notes = "About my RRSP", PreferredDate = new DateTime(2027, 1, 12) };
            seed.PortalAppointmentRequests.Add(request);
            await seed.SaveChangesAsync();
            requestId = request.Id;
        }

        var email = new TestEmailRecorder();
        await using var db = testDb.CreateContext();
        var controller = Lock583.Prepare(new PortalRequestsController(db, email, new Lock583.GrantAll(), Lock583.Config),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
        Assert.IsType<RedirectToActionResult>(await controller.Decline(requestId));

        Assert.Empty(email.Sent);
        var said = Assert.IsType<string>(controller.TempData["Warning"]);
        Assert.Contains("Request declined.", said);
        Assert.Contains("bounced", said);
        await using var check = testDb.CreateContext();
        Assert.Equal(PortalAppointmentRequestStatus.Declined, (await check.PortalAppointmentRequests.AsNoTracking().SingleAsync(r => r.Id == requestId)).Status);
    }

    // ============================================================================================ W12-09 ==

    [Fact]
    public async Task The_held_letter_has_its_own_subject_and_footer_and_the_15_minute_one_keeps_its_own()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "held1", "held1@example.test");
        var memberId = await Lock583.SeedTeamMemberAsync(testDb, agentId, "helper1@example.test");
        await using var db = testDb.CreateContext();
        var agent = await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId);
        var member = await db.TeamMembers.AsNoTracking().SingleAsync(t => t.Id == memberId);

        foreach (var held in new[]
                 {
                     SignInLockNotices.ForAdviserCodes(agent, "https://app.example.test", held: true),
                     SignInLockNotices.ForTeamMemberCodes(member, agent, held: true)
                 })
        {
            Assert.Equal(SignInLockNotices.HeldSubject, held.Subject);
            Assert.DoesNotContain("15 minutes", held.Subject);
            Assert.NotEqual(SignInLockNotices.Subject, held.Subject);
            Assert.Contains(SignInLockNotices.HeldFooter, held.Html);
            Assert.DoesNotContain("at most once a day", held.Html);
        }

        foreach (var routine in new[]
                 {
                     SignInLockNotices.ForAdviserCodes(agent, "https://app.example.test"),
                     SignInLockNotices.ForTeamMemberCodes(member, agent)
                 })
        {
            Assert.Equal(SignInLockNotices.Subject, routine.Subject);
            Assert.Contains("at most once a day", routine.Html);
            Assert.DoesNotContain(SignInLockNotices.HeldFooter, routine.Html);
        }
    }

    [Fact]
    public async Task A_held_letter_the_provider_refused_is_queued_again_and_the_retry_sends_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "held2", "held2@example.test");
        var account = TwoStepAccount.Adviser(agentId);
        await using var db = testDb.CreateContext();
        await HoldAsync(db, account);

        var jobs = new RecordingJobClient();
        var failed = await SignInLockNotices.SendCodeLockAsync(db, new RecordingEmail { Fail = true }, Lock583.Config, new RecordingLogger(), account,
            DateTime.UtcNow, null, jobs);
        Assert.False(failed!.Success);
        var queued = Assert.Single(jobs.Created);
        Assert.Equal(typeof(HeldCodeLockRetryJob), queued.Type);
        Assert.Equal(nameof(HeldCodeLockRetryJob.RunAsync), queued.Method.Name);
        Assert.Equal(new object[] { agentId, 0, 1 }, queued.Args.ToArray());

        // The retry, with the provider answering: the held letter goes, and nothing more is queued.
        var email = new RecordingEmail();
        await new HeldCodeLockRetryJob(db, email, Lock583.Config, NullLogger<HeldCodeLockRetryJob>.Instance, null, jobs).RunAsync(agentId, 0, 1);
        var sent = Assert.Single(email.Sent);
        Assert.Equal("held2@example.test", sent.To);
        Assert.Equal(SignInLockNotices.HeldSubject, sent.Subject);
        Assert.Single(jobs.Created);

        // Once support has unlocked the sign-in, a retry has nothing true left to say.
        await db.TwoStepSignIns.Where(r => r.AgentUserId == agentId && r.TeamMemberId == 0)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.WrongCodes, 0).SetProperty(r => r.CodeLockedUntil, (DateTime?)null));
        var none = new RecordingEmail();
        await new HeldCodeLockRetryJob(db, none, Lock583.Config, NullLogger<HeldCodeLockRetryJob>.Instance, null, jobs).RunAsync(agentId, 0, 2);
        Assert.Empty(none.Sent);
    }

    [Fact]
    public async Task A_held_letter_without_an_hourly_slot_is_queued_again_but_a_15_minute_one_and_the_last_try_are_not()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "held3", "held3@example.test");
        var memberId = await Lock583.SeedTeamMemberAsync(testDb, agentId, "helper3@example.test");
        var member = TwoStepAccount.Member(agentId, memberId);
        await using var db = testDb.CreateContext();
        await HoldAsync(db, member);

        var jobs = new RecordingJobClient();
        var email = new RecordingEmail();
        Assert.Null(await SignInLockNotices.SendCodeLockAsync(db, email, Lock583.Config, new RecordingLogger(), member, DateTime.UtcNow, () => false, jobs));
        Assert.Empty(email.Sent);
        var queued = Assert.Single(jobs.Created);
        Assert.Equal(new object[] { agentId, memberId, 1 }, queued.Args.ToArray());

        // The last allowed try gives up (logged), and queues nothing.
        Assert.Null(await SignInLockNotices.SendCodeLockAsync(db, email, Lock583.Config, new RecordingLogger(), member, DateTime.UtcNow, () => false, jobs,
            SignInLockNotices.HeldRetryMostPasses));
        Assert.Single(jobs.Created);

        // A 15-minute lock's failed letter is not retried: the next lock tries again, as before.
        var otherAgent = await Lock583.SeedAgentAsync(testDb, "held4", "held4@example.test");
        var adviser = TwoStepAccount.Adviser(otherAgent);
        var now = DateTime.UtcNow;
        await TwoStepStore.EnableAsync(db, adviser, TwoStepMethods.App, "x", 0, now);
        for (var i = 0; i < 5; i++) { await TwoStepStore.BeginCodeAsync(db, adviser, now); await TwoStepStore.CodeFailedAsync(db, adviser, now); }
        await SignInLockNotices.SendCodeLockAsync(db, new RecordingEmail { Fail = true }, Lock583.Config, new RecordingLogger(), adviser, now, null, jobs);
        Assert.Single(jobs.Created);
    }

    [Fact]
    public async Task A_held_letter_the_provider_refused_for_good_is_not_queued_again()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "held5", "held5@example.test");
        var account = TwoStepAccount.Adviser(agentId);
        await using var db = testDb.CreateContext();
        await HoldAsync(db, account);

        var jobs = new RecordingJobClient();
        var failed = await SignInLockNotices.SendCodeLockAsync(db, new RefusingEmail(), Lock583.Config, new RecordingLogger(), account,
            DateTime.UtcNow, null, jobs);
        Assert.False(failed!.Success);
        Assert.Empty(jobs.Created);
    }

    private sealed class RefusingEmail : IPRO.Email.IEmailService
    {
        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            System.Collections.Generic.IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            Task.FromResult(false);
        public Task<IPRO.Email.EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            System.Collections.Generic.IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            Task.FromResult(IPRO.Email.EmailSendResult.Failed("550 no such mailbox"));
        public Task<bool> SendBulkAsync(System.Collections.Generic.IEnumerable<IPRO.Email.EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(false);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(false);
    }

    // ---------------------------------------------------------------- harness

    // 20 wrong codes since the last right one: held until support unlocks it.
    private static async Task HoldAsync(IPRODbContext db, TwoStepAccount account)
    {
        await TwoStepStore.EnableAsync(db, account, TwoStepMethods.App, "x", 0, DateTime.UtcNow);
        await db.TwoStepSignIns.Where(r => r.AgentUserId == account.AgentUserId && r.TeamMemberId == account.TeamMemberId)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.WrongCodes, TwoStepStore.WrongCodesBeforeHold));
        Assert.True(TwoStepStore.IsCodeHeld(await TwoStepStore.FindAsync(db, account)));
    }

    // As AppointmentMoved608Tests.SeedAsync, with the client's suppression.
    private static async Task<int> SeedMoveClientAsync(IPRODbContext db, string clientEmail, string optOutSource)
    {
        var agent = new AgentUser
        {
            UserName = ($"t1910-{Guid.NewGuid():N}")[..20],
            Email = $"{Guid.NewGuid():N}@example.test",
            FirstName = "Mo", LastName = "Adviser", CompanyName = "Moves Co",
            DomainName = ($"t1910-{Guid.NewGuid():N}")[..24],
            TimeZone = "(GMT-05:00) Eastern Time (US & Canada)"
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var client = new Client
        {
            AgentUserId = agent.Id, FirstName = "Pat", LastName = "Client", Email = clientEmail,
            EmailOptOutAt = DateTime.UtcNow.AddDays(-1), EmailOptOutSource = optOutSource
        };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
    }

    // What PortalRequestsController.Schedule makes: the follow-up, and the request pointing at it.
    private static async Task<int> SeedAppointmentAsync(IPRODbContext db, int clientId, DateTime dueAt)
    {
        var followUp = new ClientFollowUp { ClientId = clientId, Title = "Appointment: Pat Client", DueAt = dueAt };
        db.ClientFollowUps.Add(followUp);
        await db.SaveChangesAsync();
        db.PortalAppointmentRequests.Add(new PortalAppointmentRequest
        {
            ClientId = clientId, Status = PortalAppointmentRequestStatus.Scheduled,
            ScheduledAt = dueAt, RespondedAt = DateTime.UtcNow, ClientFollowUpId = followUp.Id
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return followUp.Id;
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative.Replace('/', Path.DirectorySeparatorChar)));
    }
}
