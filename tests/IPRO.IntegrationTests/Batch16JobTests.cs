using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Scheduler;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 16, group Q (scheduled jobs). Five findings:
//   S01-12  after one send's save failed, the dispatch jobs kept the same context, and every later send in the pass failed
//   S01-13  a failed save in the invoice-reminder loop stayed in the context, and the rest of the batch was not reminded
//   S01-14  drip: a save that failed after the email went was handled as a failed send (and could send the step again)
//   S01-16  the certificate watchdog called a certificate for another name healthy
//   S01-23  recurring invoices were drafted for deactivated advisers and advisers without Client Invoicing (the owner's
//           decision of 2026-12-03, entry 31: none are made, and the schedule moves on past the missed periods)
// A save is made to fail with a save interceptor on the context the job runs on: it refuses any save that holds the
// named row in the named state, as a row the database keeps refusing would.
public class Batch16JobTests
{
    // ================================================================ S01-12

    [Fact]
    public async Task S0112_a_card_whose_recipient_save_failed_does_not_stop_the_next_card_in_the_pass()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int firstRecipientId;
        string firstAddress, secondAddress;
        await using (var seed = testDb.CreateContext())
        {
            var agentId = await SeedTrialAdviserAsync(seed, "card");
            seed.Add(new ECardDesign { Key = "b16-birthday", Name = "Birthday", Occasion = "Birthday", ImageUrl = "/images/ecard-art/simple-birthday.jpg", Width = 540, Height = 396, IsActive = true, SortOrder = 1 });
            var first = new Client { AgentUserId = agentId, FirstName = "Avery", LastName = "Stone", Email = "avery.b16@example.com" };
            var second = new Client { AgentUserId = agentId, FirstName = "Blake", LastName = "Stone", Email = "blake.b16@example.com" };
            seed.AddRange(first, second);
            await seed.SaveChangesAsync();
            firstAddress = first.Email;
            secondAddress = second.Email;

            ECard Card(int minutesAgo) => new()
            {
                AgentUserId = agentId, Occasion = "b16-birthday", Subject = "Happy birthday", Message = "Many happy returns.",
                Status = ECardStatuses.Scheduled, ScheduledAt = DateTime.UtcNow.AddMinutes(-minutesAgo), TotalRecipients = 1
            };
            var cardOne = Card(10);
            var cardTwo = Card(5);
            seed.AddRange(cardOne, cardTwo);
            await seed.SaveChangesAsync();
            var recipientOne = new ECardRecipient { ECardId = cardOne.Id, ClientId = first.Id, Email = first.Email, RecipientName = "Avery Stone", Status = ECardRecipientStatuses.Queued };
            seed.AddRange(recipientOne,
                new ECardRecipient { ECardId = cardTwo.Id, ClientId = second.Id, Email = second.Email, RecipientName = "Blake Stone", Status = ECardRecipientStatuses.Queued });
            await seed.SaveChangesAsync();
            firstRecipientId = recipientOne.Id;
        }

        // The first card's recipient cannot be saved as sent, ever.
        var refuse = new RefusingSave(context => context.ChangeTracker.Entries<ECardRecipient>()
            .Any(e => e.Entity.Id == firstRecipientId && e.State == EntityState.Modified && e.Entity.Status == ECardRecipientStatuses.Sent));
        var email = new RecordingEmail();
        await using (var db = await ContextWithAsync(testDb, refuse))
        {
            var dispatcher = new ECardDispatcher(db, email, Consent(db), new ConfigurationBuilder().Build(), NullLogger<ECardDispatcher>.Instance);
            await new ECardDispatchJob(db, dispatcher, NullLogger<ECardDispatchJob>.Instance).RunAsync();
        }

        Assert.True(refuse.Refused > 0, "the first card's save was never refused: the test did not set up the failure");
        Assert.Contains(firstAddress, email.To);
        // Before the fix the second card failed at its own first save, with the first card's row still in the context.
        Assert.Contains(secondAddress, email.To);
    }

    // The e-card job is driven end to end above; the other three share its shape and its one-line fix.
    [Theory]
    [InlineData(@"src\IPRO.Scheduler\ECardDispatchJob.cs")]
    [InlineData(@"src\IPRO.Scheduler\ELetterDispatchJob.cs")]
    [InlineData(@"src\IPRO.Scheduler\NewsLetterDispatchJob.cs")]
    [InlineData(@"src\IPRO.Scheduler\PollDispatchJob.cs")]
    public void S0112_every_dispatch_job_starts_the_next_send_with_a_clean_context_after_one_fails(string file)
    {
        var src = Lock583.Read(file);
        var handler = src.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        Assert.True(handler > 0, $"{file}: no per-send catch");
        Assert.Contains("_db.ChangeTracker.Clear();", src[handler..]);
    }

    // ================================================================ S01-13

    [Fact]
    public async Task S0113_an_invoice_whose_reminder_marker_failed_to_save_does_not_stop_the_next_invoices_reminder()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int firstInvoice, secondInvoice;
        await using (var seed = testDb.CreateContext())
        {
            var agentId = await SeedPayingAdviserAsync(seed, "remind", BillingStatus.Active, active: true);
            firstInvoice = await SeedOverdueInvoiceAsync(seed, agentId, "B16-R-1", "first.b16@example.com");
            secondInvoice = await SeedOverdueInvoiceAsync(seed, agentId, "B16-R-2", "second.b16@example.com");
        }

        // The first invoice's marker can never be saved.
        var refuse = new RefusingSave(context => context.ChangeTracker.Entries<ClientInvoice>()
            .Any(e => e.Entity.Id == firstInvoice && e.State == EntityState.Modified));
        var email = new RecordingEmail();
        await using (var db = await ContextWithAsync(testDb, refuse))
        {
            await new OverdueInvoiceReminderJob(db, new PackageEntitlementService(new UnitOfWork(db), db), email,
                new ConfigurationBuilder().Build(), NullLogger<OverdueInvoiceReminderJob>.Instance).RunAsync();
        }

        Assert.True(refuse.Refused > 0, "the first invoice's save was never refused: the test did not set up the failure");
        Assert.Contains("first.b16@example.com", email.To);
        // Before the fix the second invoice's claim save carried the first invoice's unsaved marker and failed: no email.
        Assert.Contains("second.b16@example.com", email.To);
        await using var check = testDb.CreateContext();
        Assert.NotNull((await check.ClientInvoices.AsNoTracking().SingleAsync(i => i.Id == secondInvoice)).LastReminderSentAt);
    }

    // ================================================================ S01-14

    [Fact]
    public async Task S0114_a_step_whose_advance_failed_to_save_once_keeps_its_delay_and_counts_no_failed_attempt()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int enrollmentId;
        await using (var seed = testDb.CreateContext())
            enrollmentId = await SeedTwoStepCampaignAsync(seed, "advance");

        // The step's advance (NextStepIndex 0 -> 1) is refused once; the retry goes through.
        var refuse = new RefusingSave(context => context.ChangeTracker.Entries<DripCampaignEnrollment>()
            .Any(e => e.Entity.Id == enrollmentId && e.State == EntityState.Modified && e.Entity.NextStepIndex == 1), times: 1);
        var email = new RecordingEmail();
        await using (var db = await ContextWithAsync(testDb, refuse))
            await DripJob(db, email).RunEnrollmentAsync(enrollmentId);

        Assert.Equal(1, refuse.Refused);
        Assert.Single(email.To);
        await using var check = testDb.CreateContext();
        var enrollment = await check.DripCampaignEnrollments.AsNoTracking().SingleAsync(e => e.Id == enrollmentId);
        Assert.Equal(1, enrollment.NextStepIndex);
        // Before the fix the save failure was counted as a failed send: one attempt, and the next step an hour away
        // instead of the seven days the campaign gives it.
        Assert.Equal(0, enrollment.SendAttempts);
        Assert.True(enrollment.NextSendAt > DateTime.UtcNow.AddDays(6), $"the next step is due {enrollment.NextSendAt:u}, not seven days on");
        Assert.Null(enrollment.ClaimedAt);
    }

    [Fact]
    public async Task S0114_a_step_whose_sent_row_failed_to_save_still_moves_the_client_on_and_is_not_sent_again()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int enrollmentId;
        await using (var seed = testDb.CreateContext())
            enrollmentId = await SeedTwoStepCampaignAsync(seed, "row");

        // The step-send row can never be saved as Sent.
        var refuse = new RefusingSave(context => context.ChangeTracker.Entries<DripCampaignStepSend>()
            .Any(e => e.State == EntityState.Modified && e.Entity.Status == NewsLetterRecipientStatus.Sent));
        var email = new RecordingEmail();
        await using (var db = await ContextWithAsync(testDb, refuse))
            await DripJob(db, email).RunEnrollmentAsync(enrollmentId);

        Assert.True(refuse.Refused > 0, "the step-send row's save was never refused: the test did not set up the failure");
        Assert.Single(email.To);
        await using var check = testDb.CreateContext();
        var enrollment = await check.DripCampaignEnrollments.AsNoTracking().SingleAsync(e => e.Id == enrollmentId);
        // Before the fix the enrollment stayed on step 0 and the same step was emailed again on a later run.
        Assert.Equal(1, enrollment.NextStepIndex);
        Assert.Equal(0, enrollment.SendAttempts);
        Assert.True(enrollment.NextSendAt > DateTime.UtcNow.AddDays(6));
    }

    // ================================================================ S01-16

    [Fact]
    public async Task S0116_a_certificate_for_another_name_is_reported_as_a_problem()
    {
        var email = new RecordingEmail();
        var job = new CertificateExpiryJob(email, WatchOnly("app.example.com"), NullLogger<CertificateExpiryJob>.Instance)
        {
            // A host that lost its binding: the platform's own certificate, valid for months, for another name.
            Probe = host => Task.FromResult<CertificateExpiryJob.CertificateProbe?>(host == "app.example.com"
                ? new CertificateExpiryJob.CertificateProbe(DateTime.UtcNow.AddDays(200), SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors)
                : new CertificateExpiryJob.CertificateProbe(DateTime.UtcNow.AddDays(300), SslPolicyErrors.None))
        };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(job.RunAsync);
        Assert.Contains("app.example.com: the certificate served is not for this name", failure.Message);
        Assert.Equal(new[] { "ops.b16@example.com" }, email.To);
    }

    [Fact]
    public async Task S0116_a_certificate_for_the_right_name_far_from_expiry_is_not_a_problem()
    {
        var email = new RecordingEmail();
        var job = new CertificateExpiryJob(email, WatchOnly("app.example.com"), NullLogger<CertificateExpiryJob>.Instance)
        {
            // A chain the test machine does not trust is not, on its own, a reason to alarm (an expired one raises it too).
            Probe = _ => Task.FromResult<CertificateExpiryJob.CertificateProbe?>(
                new CertificateExpiryJob.CertificateProbe(DateTime.UtcNow.AddDays(300), SslPolicyErrors.RemoteCertificateChainErrors))
        };

        await job.RunAsync();
        Assert.Empty(email.To);
    }

    // ================================================================ S01-23

    [Fact]
    public async Task S0123_a_lockout_of_a_few_days_holds_the_period_so_it_is_drafted_when_access_returns()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int deactivated, scheduleId;
        var adviserToday = AgentLocalTime.FromUtc(DateTime.UtcNow, null).Date;
        var due = adviserToday.AddDays(-2);
        await using (var seed = testDb.CreateContext())
        {
            deactivated = await SeedPayingAdviserAsync(seed, "brief", BillingStatus.Active, active: false);
            scheduleId = await SeedScheduleAsync(seed, deactivated, due);
        }

        await using (var db = testDb.CreateContext())
        {
            await new RecurringClientInvoiceJob(db, new ClientInvoiceService(new UnitOfWork(db)),
                new PackageEntitlementService(new UnitOfWork(db), db), NullLogger<RecurringClientInvoiceJob>.Instance).RunAsync();
        }

        await using var check = testDb.CreateContext();
        // No draft while locked out, and the date is NOT moved: a lockout of hours or days (a plan change, a quick
        // suspend and reinstate) must not lose the period. Only after RecurringClientInvoiceJob.LockedOutHoldDays is it skipped.
        Assert.Equal(0, await check.ClientInvoices.CountAsync(i => i.AgentUserId == deactivated));
        Assert.Equal(due, (await check.RecurringInvoiceSchedules.AsNoTracking().SingleAsync(s => s.Id == scheduleId)).NextRunDate.Date);
        Assert.Equal(7, RecurringClientInvoiceJob.LockedOutHoldDays);
    }

    [Fact]
    public async Task S0123_a_deactivated_adviser_and_a_lapsed_one_get_no_draft_and_their_schedule_moves_past_today()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int paying, deactivated, lapsed;
        int payingSchedule, deactivatedSchedule, lapsedSchedule;
        // Advisers with no time zone of their own are on Eastern time (AgentLocalTime.DefaultTimeZone).
        var adviserToday = AgentLocalTime.FromUtc(DateTime.UtcNow, null).Date;
        var missed = adviserToday.AddDays(-40);   // two periods ago
        await using (var seed = testDb.CreateContext())
        {
            paying = await SeedPayingAdviserAsync(seed, "pay", BillingStatus.Active, active: true);
            deactivated = await SeedPayingAdviserAsync(seed, "off", BillingStatus.Active, active: false);
            lapsed = await SeedPayingAdviserAsync(seed, "lapse", BillingStatus.Failed, active: true);
            payingSchedule = await SeedScheduleAsync(seed, paying, missed);
            deactivatedSchedule = await SeedScheduleAsync(seed, deactivated, missed);
            lapsedSchedule = await SeedScheduleAsync(seed, lapsed, missed);
        }

        await using (var db = testDb.CreateContext())
        {
            await new RecurringClientInvoiceJob(db, new ClientInvoiceService(new UnitOfWork(db)),
                new PackageEntitlementService(new UnitOfWork(db), db), NullLogger<RecurringClientInvoiceJob>.Instance).RunAsync();
        }

        await using var check = testDb.CreateContext();
        // A paying adviser (Client Invoicing, billing Active) still gets the period's draft.
        Assert.Equal(1, await check.ClientInvoices.CountAsync(i => i.AgentUserId == paying));
        // Before the fix both of these got a draft too, each with an invoice number.
        Assert.Equal(0, await check.ClientInvoices.CountAsync(i => i.AgentUserId == deactivated));
        Assert.Equal(0, await check.ClientInvoices.CountAsync(i => i.AgentUserId == lapsed));
        foreach (var scheduleId in new[] { deactivatedSchedule, lapsedSchedule })
        {
            var schedule = await check.RecurringInvoiceSchedules.AsNoTracking().SingleAsync(s => s.Id == scheduleId);
            // The missed periods are skipped: the schedule's next date is its first one after today, not one far ahead.
            Assert.True(schedule.NextRunDate.Date > adviserToday, $"schedule {scheduleId} is still due on {schedule.NextRunDate:yyyy-MM-dd}");
            Assert.True(schedule.NextRunDate.Date <= adviserToday.AddDays(31), $"schedule {scheduleId} moved too far, to {schedule.NextRunDate:yyyy-MM-dd}");
            Assert.Equal((int?)missed.Day, schedule.AnchorDay);   // the schedule keeps its own day of the month
            Assert.True(schedule.IsActive);
        }
        var payingRow = await check.RecurringInvoiceSchedules.AsNoTracking().SingleAsync(s => s.Id == payingSchedule);
        Assert.True(payingRow.NextRunDate.Date > missed);
    }

    // ================================================================ harness

    // Refuses any save that `refuse` says holds the failing row, up to `times` saves.
    private sealed class RefusingSave : SaveChangesInterceptor
    {
        private readonly Func<DbContext, bool> _refuse;
        private int _left;

        public RefusingSave(Func<DbContext, bool> refuse, int times = int.MaxValue)
        {
            _refuse = refuse;
            _left = times;
        }

        public int Refused { get; private set; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Check(eventData.Context);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(eventData.Context);
            return ValueTask.FromResult(result);
        }

        private void Check(DbContext? context)
        {
            if (context == null || _left <= 0 || !_refuse(context)) return;
            _left--;
            Refused++;
            throw new InvalidOperationException("Save refused for the test.");
        }
    }

    // A context on the test's database with the interceptor in it (TestDatabase.CreateContext takes none).
    private static async Task<IPRODbContext> ContextWithAsync(TestDatabase testDb, IInterceptor interceptor)
    {
        string connectionString;
        await using (var plain = testDb.CreateContext())
            connectionString = plain.Database.GetConnectionString()!;
        return new IPRODbContext(new DbContextOptionsBuilder<IPRODbContext>()
            .UseMySql(connectionString, new MySqlServerVersion(new Version(8, 0, 36)))
            .AddInterceptors(interceptor)
            .Options);
    }

    private sealed class RecordingEmail : IEmailService
    {
        public List<string> To { get; } = new();

        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            To.Add(toEmail);
            return Task.FromResult(EmailSendResult.Sent($"b16-{To.Count}"));
        }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => throw new NotSupportedException();
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => throw new NotSupportedException();
    }

    private static IConfiguration WatchOnly(string host) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Certificates:Watch:0"] = host,
            ["Certificates:AlertEmail"] = "ops.b16@example.com"
        })
        .Build();

    private static EmailConsentService Consent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static DripCampaignJob DripJob(IPRODbContext db, IEmailService email) =>
        new(new UnitOfWork(db), db,
            new NewsLetterDispatcher(new UnitOfWork(db), db, email, new ConfigurationBuilder().Build(), NullLogger<NewsLetterDispatcher>.Instance),
            Consent(db), NullLogger<DripCampaignJob>.Instance);

    // An adviser whose mail may go out (SendingAdvisers: a trial that has not ended).
    private static async Task<int> SeedTrialAdviserAsync(IPRODbContext db, string prefix)
    {
        var tag = Guid.NewGuid().ToString("N");
        var adviser = new AgentUser
        {
            UserName = $"b16-{prefix}-{tag}"[..20], Email = $"b16-{prefix}-{tag}"[..18] + "@example.com",
            FirstName = "Jordan", LastName = "Hale", CompanyName = "Hale Advisory", DomainName = $"b16-{prefix}-{tag}"[..24],
            Country = "Canada", Province = "Ontario", IsActive = true, TrialEndsAt = DateTime.UtcNow.AddDays(30)
        };
        db.Add(adviser);
        await db.SaveChangesAsync();
        return adviser.Id;
    }

    // An adviser on a package that includes Client Invoicing, with one subscription in the given state and no trial.
    private static async Task<int> SeedPayingAdviserAsync(IPRODbContext db, string prefix, BillingStatus billing, bool active)
    {
        var tag = Guid.NewGuid().ToString("N");
        var rule = new BillingRule { PackageName = $"B16-{prefix}-{tag}"[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        db.Add(new PackageFeature { BillingRuleId = rule.Id, FeatureCode = PackageFeatureCodes.ClientInvoicing, FeatureName = "Client invoicing", IsIncluded = true });
        var adviser = new AgentUser
        {
            UserName = $"b16-{prefix}-{tag}"[..20], Email = $"b16-{prefix}-{tag}"[..18] + "@example.com",
            FirstName = "Jordan", LastName = "Hale", CompanyName = "Hale Advisory", DomainName = $"b16-{prefix}-{tag}"[..24],
            Country = "Canada", Province = "Ontario", PackageId = rule.Id, IsActive = active, TimeZone = string.Empty
        };
        db.Add(adviser);
        await db.SaveChangesAsync();
        db.Add(new IPRO.Entities.Billing
        {
            AgentUserId = adviser.Id, BillingRuleId = rule.Id, PayPalSubscriptionId = "B16-TEST", PayPalPlanId = "B16-TEST",
            Amount = 40m, Currency = "CAD", Status = billing, Period = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow.AddMonths(-2), CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return adviser.Id;
    }

    // An invoice sent to its own client and three days overdue (the default schedule reminds it today).
    private static async Task<int> SeedOverdueInvoiceAsync(IPRODbContext db, int agentId, string number, string address)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Casey", LastName = number, Email = address };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var invoice = new ClientInvoice
        {
            AgentUserId = agentId, ClientId = client.Id,
            DocumentType = ClientInvoiceDocumentType.Invoice, Status = ClientInvoiceStatus.Sent,
            DocumentNumber = number, DueDate = DateTime.UtcNow.Date.AddDays(-3),
            Total = 100m, Currency = "CAD", ViewToken = Guid.NewGuid().ToString("N")
        };
        db.ClientInvoices.Add(invoice);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return invoice.Id;
    }

    // One adviser, one running campaign of two steps (the second seven days after the first), one client due now.
    private static async Task<int> SeedTwoStepCampaignAsync(IPRODbContext db, string prefix)
    {
        var adviserId = await SeedTrialAdviserAsync(db, prefix);
        var campaign = new DripCampaign { AgentUserId = adviserId, Name = $"Campaign {prefix}", IsActive = true };
        db.Add(campaign);
        await db.SaveChangesAsync();
        db.AddRange(
            new DripCampaignStep { DripCampaignId = campaign.Id, Subject = "Step one", HtmlBody = "<p>one</p>", DelayDays = 0, SortOrder = 0 },
            new DripCampaignStep { DripCampaignId = campaign.Id, Subject = "Step two", HtmlBody = "<p>two</p>", DelayDays = 7, SortOrder = 1 });
        var client = new Client { AgentUserId = adviserId, FirstName = "Riley", LastName = "Client", Email = $"{prefix}.b16@example.com" };
        db.Add(client);
        await db.SaveChangesAsync();
        var enrollment = new DripCampaignEnrollment
        {
            AgentUserId = adviserId, DripCampaignId = campaign.Id, ClientId = client.Id, NextStepIndex = 0,
            NextSendAt = DateTime.UtcNow.AddMinutes(-1), UnsubscribeToken = Guid.NewGuid().ToString("N")
        };
        db.Add(enrollment);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return enrollment.Id;
    }

    // A monthly schedule of one line for a client of the adviser, next due on `nextRunDate`.
    private static async Task<int> SeedScheduleAsync(IPRODbContext db, int agentId, DateTime nextRunDate)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Quinn", LastName = "Client", Email = $"q-{Guid.NewGuid():N}"[..12] + "@example.com", Province = "Ontario" };
        db.Add(client);
        await db.SaveChangesAsync();
        var schedule = new RecurringInvoiceSchedule
        {
            AgentUserId = agentId, ClientId = client.Id, Frequency = RecurringInvoiceFrequency.Monthly, NextRunDate = nextRunDate,
            DueInDays = 15, IsActive = true, Notes = "Monthly retainer",
            LineItems = { new RecurringInvoiceLineItem { Description = "Monthly retainer", Quantity = 1, UnitPrice = 100m, IsTaxable = false, SortOrder = 1 } }
        };
        db.Add(schedule);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return schedule.Id;
    }
}
