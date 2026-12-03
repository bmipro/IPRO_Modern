using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using IPRO.Scheduler;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using CdnFile = IPRO.Utility.CdnFile;
using CdnFiles = IPRO.Utility.CdnFiles;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 13, group H.
//
// S01-10: Hangfire's MySQL storage hands a job that has run for 30 minutes to a second worker, and "Trigger now"
// or the next hourly tick can start a second copy too. Each thing that must happen once is now claimed in the
// database before it happens: a reminder stage (the stage's row, unique per invoice), a trial notice (the count,
// moved by one conditional UPDATE), a recurring invoice period (the date, claimed in the same transaction as the
// invoice). The nightly AI digest and the database dump run one at a time, and the storage keeps a fetched job
// hidden for three hours. The "two runs" here are two contexts on one database: the second run is started from
// inside the first run's email send (or its number request), which is the moment the old code was open.
//
// W10-06: the Content-Security-Policy named two whole public file hosts. It now names the four files the pages
// load (IPRO.Utility.CdnFiles), each tag carries the file's hash, and base-uri and object-src are set.
public class ThirteenthBatch683HTests
{
    // ================================================================== S01-10: the invoice reminder ==

    [Fact]
    public async Task S0110_two_reminder_runs_at_once_send_each_stage_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int first, second;
        await using (var seed = testDb.CreateContext())
        {
            var today = AgentLocalTime.FromUtc(DateTime.UtcNow, AgentLocalTime.DefaultTimeZone).Date;
            var agentId = await ReminderAgentAsync(seed);
            first = await OverdueInvoiceAsync(seed, agentId, today.AddDays(-9));
            second = await OverdueInvoiceAsync(seed, agentId, today.AddDays(-9));
        }

        var sent = new List<string>();
        var errorsOfFirstRun = new RecordingErrors<OverdueInvoiceReminderJob>();
        var errorsOfSecondRun = new RecordingErrors<OverdueInvoiceReminderJob>();
        var secondRunRan = false;
        var firstRunsEmail = new ScriptedEmail(sent)
        {
            // While the first run's first email is on its way, a second copy of the job runs to its end. The first
            // run has already read which stages were sent (none), so only the database can stop its next send.
            AfterRecording = async () =>
            {
                if (secondRunRan) return;
                secondRunRan = true;
                await using var other = testDb.CreateContext();
                await ReminderJob(other, new ScriptedEmail(sent), errorsOfSecondRun).RunAsync();
            }
        };
        await using (var db = testDb.CreateContext())
            await ReminderJob(db, firstRunsEmail, errorsOfFirstRun).RunAsync();

        Assert.True(secondRunRan);
        Assert.True(errorsOfFirstRun.Errors.Count == 0, "the first run logged errors:\n" + string.Join("\n", errorsOfFirstRun.Errors));
        Assert.True(errorsOfSecondRun.Errors.Count == 0, "the second run logged errors:\n" + string.Join("\n", errorsOfSecondRun.Errors));

        await using var check = testDb.CreateContext();
        var clients = await check.ClientInvoices.AsNoTracking().OrderBy(i => i.Id).Select(i => i.Client.Email).ToListAsync();
        Assert.Equal(clients.OrderBy(a => a).ToList(), sent.OrderBy(a => a).ToList());   // one email each, not three or four
        var rows = await check.ClientInvoiceReminderSends.AsNoTracking().OrderBy(r => r.ClientInvoiceId).ToListAsync();
        Assert.Equal(new[] { first, second }, rows.Select(r => r.ClientInvoiceId).ToArray());
        Assert.All(rows, r => Assert.Equal(ClientInvoiceReminderStages.Overdue7, r.Stage));
        Assert.Equal(2, await check.ClientInvoiceEmails.CountAsync(e => e.Kind == ClientInvoiceEmailKind.Reminder));
        Assert.All(await check.ClientInvoices.AsNoTracking().ToListAsync(), i => Assert.NotNull(i.LastReminderSentAt));
    }

    [Fact]
    public async Task S0110_a_reminder_that_failed_for_now_gives_its_stage_back_and_the_next_run_sends_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var invoiceId = await OneOverdueInvoiceAsync(testDb);

        var sent = new List<string>();
        await using (var db = testDb.CreateContext())
            await ReminderJob(db, new ScriptedEmail(sent) { Answer = () => EmailSendResult.FailedTransient("the provider timed out") }).RunAsync();

        await using (var check = testDb.CreateContext())
        {
            Assert.Equal(0, await check.ClientInvoiceReminderSends.CountAsync());
            Assert.Null(await check.ClientInvoices.Where(i => i.Id == invoiceId).Select(i => i.LastReminderSentAt).SingleAsync());
        }

        sent.Clear();
        await using (var db = testDb.CreateContext())
            await ReminderJob(db, new ScriptedEmail(sent)).RunAsync();

        await using var after = testDb.CreateContext();
        Assert.Single(sent);
        var row = Assert.Single(await after.ClientInvoiceReminderSends.AsNoTracking().ToListAsync());
        Assert.Equal(invoiceId, row.ClientInvoiceId);
        Assert.NotNull(await after.ClientInvoices.Where(i => i.Id == invoiceId).Select(i => i.LastReminderSentAt).SingleAsync());
    }

    [Fact]
    public async Task S0110_a_reminder_whose_send_threw_gives_its_stage_back_and_the_next_run_sends_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var invoiceId = await OneOverdueInvoiceAsync(testDb);

        var sent = new List<string>();
        var errors = new RecordingErrors<OverdueInvoiceReminderJob>();
        await using (var db = testDb.CreateContext())
            await ReminderJob(db, new ScriptedEmail(sent) { Answer = () => throw new InvalidOperationException("the connection dropped") }, errors).RunAsync();

        Assert.Contains(errors.Errors, e => e.Contains("the connection dropped", StringComparison.Ordinal));
        Assert.DoesNotContain(errors.Errors, e => e.Contains("could not be given back", StringComparison.Ordinal));
        await using (var check = testDb.CreateContext())
        {
            Assert.Equal(0, await check.ClientInvoiceReminderSends.CountAsync());
            Assert.Null(await check.ClientInvoices.Where(i => i.Id == invoiceId).Select(i => i.LastReminderSentAt).SingleAsync());
        }

        sent.Clear();
        await using (var db = testDb.CreateContext())
            await ReminderJob(db, new ScriptedEmail(sent)).RunAsync();

        await using var after = testDb.CreateContext();
        Assert.Single(sent);
        Assert.Equal(1, await after.ClientInvoiceReminderSends.CountAsync(r => r.ClientInvoiceId == invoiceId));
    }

    [Fact]
    public async Task S0110_an_address_refused_for_good_keeps_its_stage_and_is_not_tried_again()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var invoiceId = await OneOverdueInvoiceAsync(testDb);

        var sent = new List<string>();
        await using (var db = testDb.CreateContext())
            await ReminderJob(db, new ScriptedEmail(sent) { Answer = () => EmailSendResult.Failed("no such mailbox") }).RunAsync();
        await using (var check = testDb.CreateContext())
        {
            Assert.Equal(1, await check.ClientInvoiceReminderSends.CountAsync(r => r.ClientInvoiceId == invoiceId));
            Assert.NotNull(await check.ClientInvoices.Where(i => i.Id == invoiceId).Select(i => i.LastReminderSentAt).SingleAsync());
        }

        sent.Clear();
        await using (var db = testDb.CreateContext())
            await ReminderJob(db, new ScriptedEmail(sent)).RunAsync();
        Assert.Empty(sent);
    }

    // ===================================================================== S01-10: the trial notice ==

    [Fact]
    public async Task S0110_two_trial_runs_at_once_send_each_notice_once_and_move_the_count_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int one, two;
        await using (var seed = testDb.CreateContext())
        {
            // Five days of trial left, reminder days 7, 3 and 1: the first reminder is due, none sent yet.
            one = await TrialAdviserAsync(seed, DateTime.UtcNow.Date.AddDays(5));
            two = await TrialAdviserAsync(seed, DateTime.UtcNow.Date.AddDays(5));
        }

        var sent = new List<string>();
        var secondRunRan = false;
        var firstRunsEmail = new ScriptedEmail(sent)
        {
            AfterRecording = async () =>
            {
                if (secondRunRan) return;
                secondRunRan = true;
                await using var other = testDb.CreateContext();
                await TrialJob(other, new ScriptedEmail(sent)).RunAsync();
            }
        };
        await using (var db = testDb.CreateContext())
            await TrialJob(db, firstRunsEmail).RunAsync();

        Assert.True(secondRunRan);
        await using var check = testDb.CreateContext();
        var addresses = await check.AgentUsers.AsNoTracking().Where(a => a.Id == one || a.Id == two).Select(a => a.Email).ToListAsync();
        Assert.Equal(addresses.OrderBy(a => a).ToList(), sent.OrderBy(a => a).ToList());   // one notice each
        var counts = await check.AgentUsers.AsNoTracking().Where(a => a.Id == one || a.Id == two).Select(a => a.TrialRemindersSentCount).ToListAsync();
        Assert.Equal(new[] { 1, 1 }, counts.ToArray());

        // And a run after both: nothing more is owed.
        await using (var db = testDb.CreateContext())
            await TrialJob(db, new ScriptedEmail(sent)).RunAsync();
        Assert.Equal(2, sent.Count);
    }

    // The job writes the count with a conditional statement, which a copy of the adviser already loaded into a
    // context does not see: whoever holds one must read the count from the database again. The job itself reads
    // without tracking, so a second run on the same context sees what the first one wrote.
    [Fact]
    public async Task S0110_the_trial_count_is_read_from_the_database_not_from_a_copy_loaded_before_the_run()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int adviser;
        await using (var seed = testDb.CreateContext())
            adviser = await TrialAdviserAsync(seed, DateTime.UtcNow.Date.AddDays(5));

        await using var db = testDb.CreateContext();
        var held = await db.AgentUsers.SingleAsync(a => a.Id == adviser);   // tracked, loaded before the run
        Assert.Equal(0, held.TrialRemindersSentCount);

        var sent = new List<string>();
        await TrialJob(db, new ScriptedEmail(sent)).RunAsync();
        await TrialJob(db, new ScriptedEmail(sent)).RunAsync();              // the same context, the copy still held

        Assert.Single(sent);                                                 // the second run saw the count the first wrote
        Assert.Equal(1, await db.AgentUsers.Where(a => a.Id == adviser).Select(a => a.TrialRemindersSentCount).SingleAsync());
        Assert.Equal(0, held.TrialRemindersSentCount);                       // the copy is stale: this is why it must be read again
        await db.Entry(held).ReloadAsync();
        Assert.Equal(1, held.TrialRemindersSentCount);

        // And saving the held copy for another reason does not put the old count back.
        held.FirstName = "Renamed";
        await db.SaveChangesAsync();
        await using var check = testDb.CreateContext();
        Assert.Equal(1, await check.AgentUsers.Where(a => a.Id == adviser).Select(a => a.TrialRemindersSentCount).SingleAsync());
    }

    [Theory]
    [InlineData(false)]   // the send answered "not sent"
    [InlineData(true)]    // the send threw
    public async Task S0110_a_trial_notice_that_did_not_go_puts_the_count_back_and_the_next_run_sends_it(bool sendThrows)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int adviser;
        await using (var seed = testDb.CreateContext())
            adviser = await TrialAdviserAsync(seed, DateTime.UtcNow.Date.AddDays(5));

        var sent = new List<string>();
        Func<EmailSendResult> answer = sendThrows
            ? () => throw new InvalidOperationException("the connection dropped")
            : () => EmailSendResult.FailedTransient("the provider timed out");
        await using (var db = testDb.CreateContext())
            await TrialJob(db, new ScriptedEmail(sent) { Answer = answer }).RunAsync();
        await using (var check = testDb.CreateContext())
            Assert.Equal(0, await check.AgentUsers.Where(a => a.Id == adviser).Select(a => a.TrialRemindersSentCount).SingleAsync());

        sent.Clear();
        await using (var db = testDb.CreateContext())
            await TrialJob(db, new ScriptedEmail(sent)).RunAsync();
        Assert.Single(sent);
        await using var after = testDb.CreateContext();
        Assert.Equal(1, await after.AgentUsers.Where(a => a.Id == adviser).Select(a => a.TrialRemindersSentCount).SingleAsync());
    }

    // ================================================================ S01-10: the recurring invoice ==

    [Fact]
    public async Task S0110_two_recurring_runs_at_once_make_one_invoice_for_the_period()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var (agentId, scheduleId, runDate) = await DueScheduleAsync(testDb);

        var secondRunRan = false;
        await using (var db = testDb.CreateContext())
        {
            // The first run has read the schedule and is asking for the invoice's number when a second copy of the
            // job runs to its end and makes the period's invoice.
            var service = new HookedInvoiceService(new ClientInvoiceService(new IPRO.DataAccess.Repositories.UnitOfWork(db)), async () =>
            {
                if (secondRunRan) return;
                secondRunRan = true;
                await using var other = testDb.CreateContext();
                await new RecurringClientInvoiceJob(other, new ClientInvoiceService(new IPRO.DataAccess.Repositories.UnitOfWork(other)),
                    new Lock583.GrantAll(), NullLogger<RecurringClientInvoiceJob>.Instance).RunAsync();
            });
            await new RecurringClientInvoiceJob(db, service, new Lock583.GrantAll(), NullLogger<RecurringClientInvoiceJob>.Instance).RunAsync();
        }

        Assert.True(secondRunRan);
        await using var check = testDb.CreateContext();
        Assert.Equal(1, await check.ClientInvoices.CountAsync(i => i.AgentUserId == agentId));   // one for the period, not two
        var schedule = await check.RecurringInvoiceSchedules.AsNoTracking().SingleAsync(s => s.Id == scheduleId);
        // Moved on once: by one period, not by two.
        Assert.Equal(RecurringClientInvoiceJob.NextRunAfter(runDate, RecurringInvoiceFrequency.Monthly, runDate.Day), schedule.NextRunDate);
        Assert.True(schedule.IsActive);
    }

    [Fact]
    public async Task S0110_a_recurring_invoice_that_could_not_be_saved_leaves_its_period_for_the_next_run()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var (agentId, scheduleId, runDate) = await DueScheduleAsync(testDb);

        // The claim has moved the date when the invoice's save is refused: both are undone together.
        await using (var setUp = testDb.CreateContext())
            await setUp.Database.ExecuteSqlRawAsync("CREATE TRIGGER trg_683h_invoice BEFORE INSERT ON ClientInvoices " +
                "FOR EACH ROW BEGIN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'refused for the test'; END");
        await using (var db = testDb.CreateContext())
            await new RecurringClientInvoiceJob(db, new ClientInvoiceService(new IPRO.DataAccess.Repositories.UnitOfWork(db)),
                new Lock583.GrantAll(), NullLogger<RecurringClientInvoiceJob>.Instance).RunAsync();   // does not throw

        await using (var check = testDb.CreateContext())
        {
            Assert.Equal(0, await check.ClientInvoices.CountAsync(i => i.AgentUserId == agentId));
            var held = await check.RecurringInvoiceSchedules.AsNoTracking().SingleAsync(s => s.Id == scheduleId);
            Assert.Equal(runDate, held.NextRunDate);   // not moved on with no invoice behind it
            Assert.True(held.IsActive);
            await check.Database.ExecuteSqlRawAsync("DROP TRIGGER trg_683h_invoice");
        }

        await using (var db = testDb.CreateContext())
            await new RecurringClientInvoiceJob(db, new ClientInvoiceService(new IPRO.DataAccess.Repositories.UnitOfWork(db)),
                new Lock583.GrantAll(), NullLogger<RecurringClientInvoiceJob>.Instance).RunAsync();

        await using var after = testDb.CreateContext();
        Assert.Equal(1, await after.ClientInvoices.CountAsync(i => i.AgentUserId == agentId));
        var moved = await after.RecurringInvoiceSchedules.AsNoTracking().SingleAsync(s => s.Id == scheduleId);
        Assert.Equal(RecurringClientInvoiceJob.NextRunAfter(runDate, RecurringInvoiceFrequency.Monthly, runDate.Day), moved.NextRunDate);
    }

    // ============================================== S01-10: the digest, the dump and the storage ==

    [Fact]
    public void S0110_the_ai_digest_and_the_database_dump_run_one_at_a_time()
    {
        var digest = typeof(AiDailyDigestJob).GetMethod(nameof(AiDailyDigestJob.RunAsync))!;
        Assert.NotNull(digest.GetCustomAttribute<Hangfire.DisableConcurrentExecutionAttribute>());
        var dump = typeof(DatabaseDumpJob).GetMethod(nameof(DatabaseDumpJob.RunAsync))!;
        Assert.NotNull(dump.GetCustomAttribute<Hangfire.DisableConcurrentExecutionAttribute>());

        // A failed night is tried again: neither job switches retries off.
        Assert.Null(digest.GetCustomAttribute<Hangfire.AutomaticRetryAttribute>());
        Assert.Null(dump.GetCustomAttribute<Hangfire.AutomaticRetryAttribute>());
        Assert.Null(typeof(AiDailyDigestJob).GetCustomAttribute<Hangfire.AutomaticRetryAttribute>());
        Assert.Null(typeof(DatabaseDumpJob).GetCustomAttribute<Hangfire.AutomaticRetryAttribute>());

        Assert.Equal(2 * 60 * 60, AiDailyDigestJob.LockSeconds);
        Assert.Equal(2 * 60 * 60, DatabaseDumpJob.LockSeconds);
        Assert.Contains("[Hangfire.DisableConcurrentExecution(timeoutInSeconds: LockSeconds)]", Read(@"src\IPRO.Scheduler\AiDailyDigestJob.cs"));
        Assert.Contains("[Hangfire.DisableConcurrentExecution(timeoutInSeconds: LockSeconds)]", Read(@"src\IPRO.Scheduler\DatabaseDumpJob.cs"));
    }

    [Fact]
    public void S0110_a_fetched_job_stays_hidden_from_other_workers_longer_than_the_longest_run()
    {
        var program = Read(@"src\IPRO.Web\Program.cs");
        var start = program.IndexOf("new MySqlStorageOptions", StringComparison.Ordinal);
        Assert.True(start >= 0, "IPRO.Web's Program.cs must set the Hangfire storage's options");
        var block = program[start..program.IndexOf("})));", start, StringComparison.Ordinal)];
        Assert.Contains("TablesPrefix = \"Hangfire_\"", block);

        var hours = Regex.Match(block, @"InvisibilityTimeout\s*=\s*TimeSpan\.FromHours\((\d+)\)");
        Assert.True(hours.Success, "the storage's InvisibilityTimeout must be set (its default is 30 minutes)");
        var seconds = int.Parse(hours.Groups[1].Value) * 60 * 60;
        // Longer than the two locks, so a second copy can only start once the lock would let it wait its turn.
        Assert.True(seconds > AiDailyDigestJob.LockSeconds);
        Assert.True(seconds > DatabaseDumpJob.LockSeconds);
        Assert.InRange(seconds, 2 * 60 * 60 + 1, 6 * 60 * 60);
    }

    // ============================================================== W10-06: the two policies, exactly ==

    // What production sends, word for word (the nonce changes with every request).
    private const string PortalPolicy =
        "default-src 'self'; " +
        "script-src 'self' 'nonce-N' https://cdn.jsdelivr.net/npm/bootstrap@5.3.0/dist/js/bootstrap.bundle.min.js; " +
        "style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net/npm/bootstrap@5.3.0/dist/css/bootstrap.min.css https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.6.0/css/all.min.css; " +
        "img-src 'self' data: blob: https://*.blob.core.windows.net; " +
        "font-src 'self' https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.6.0/webfonts/; " +
        "connect-src 'self'; " +
        "frame-src 'self' https://www.google.com https://www.youtube-nocookie.com; " +
        "base-uri 'self'; " +
        "object-src 'none'; " +
        "frame-ancestors 'self';";

    private const string AdminPolicy =
        "default-src 'self'; " +
        "script-src 'self' 'nonce-N' https://cdn.jsdelivr.net/npm/bootstrap@5.3.0/dist/js/bootstrap.bundle.min.js https://cdn.jsdelivr.net/npm/chart.js@4.4.0/dist/chart.umd.js; " +
        "style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net/npm/bootstrap@5.3.0/dist/css/bootstrap.min.css https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.6.0/css/all.min.css; " +
        "img-src 'self' data: blob: https://portal.example.test https://*.blob.core.windows.net; " +
        "font-src 'self' https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.6.0/webfonts/; " +
        "connect-src 'self'; " +
        "frame-src 'none'; " +
        "base-uri 'self'; " +
        "object-src 'none'; " +
        "frame-ancestors 'self';";

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task W1006_both_policies_name_the_exact_files_and_nothing_else_on_those_hosts(string environment)
    {
        Assert.Equal(PortalPolicy, await PortalPolicyAsync(environment));
        Assert.Equal(AdminPolicy, await AdminPolicyAsync(environment));
    }

    [Fact]
    public async Task W1006_no_whole_file_host_no_tiny_cloud_and_the_two_new_directives()
    {
        var portal = await PortalPolicyAsync("Production");
        var admin = await AdminPolicyAsync("Production");
        foreach (var policy in new[] { portal, admin })
        {
            // A host with no path after it allows every file on it.
            Assert.DoesNotMatch(new Regex(@"https://cdn\.jsdelivr\.net(?!/)"), policy);
            Assert.DoesNotMatch(new Regex(@"https://cdnjs\.cloudflare\.com(?!/)"), policy);
            Assert.DoesNotContain("tiny.cloud", policy);
            Assert.Contains("; base-uri 'self';", policy);
            Assert.Contains("; object-src 'none';", policy);
            // Left out on purpose: a posted form is redirected off iPro at checkout and at sign-in.
            Assert.DoesNotContain("form-action", policy);
            // PublicWebsiteController rewrites this literal for the embedded lead form: it stays last, word for word.
            Assert.EndsWith(" frame-ancestors 'self';", policy);
            Assert.Single(Regex.Matches(policy, "frame-ancestors"));
            Assert.Contains("style-src 'self' 'unsafe-inline' " + CdnFiles.BootstrapCss.Url + " " + CdnFiles.FontAwesomeCss.Url + ";", policy);
            Assert.Contains("font-src 'self' " + CdnFiles.FontAwesomeFontsFolder + ";", policy);
        }
        // Every source on the two hosts is a file of CdnFiles, or Font Awesome's fonts folder.
        var allowed = Files.Select(f => f.File.Url).Append(CdnFiles.FontAwesomeFontsFolder).ToHashSet(StringComparer.Ordinal);
        foreach (var policy in new[] { portal, admin })
            foreach (Match source in Regex.Matches(policy, @"https://(?:cdn\.jsdelivr\.net|cdnjs\.cloudflare\.com)[^ ;]*"))
                if (!allowed.Contains(source.Value)) Assert.Fail($"the policy allows {source.Value}, which is not a file of IPRO.Utility.CdnFiles");

        Assert.Contains("script-src 'self' 'nonce-N' " + CdnFiles.BootstrapJs.Url + ";", portal);
        Assert.DoesNotContain("chart.js", portal);   // only SuperAdmin draws charts
        Assert.Contains("script-src 'self' 'nonce-N' " + CdnFiles.BootstrapJs.Url + " " + CdnFiles.ChartJs.Url + ";", admin);
        Assert.EndsWith("/", CdnFiles.FontAwesomeFontsFolder);           // a folder: what is under it
        Assert.All(Files, f => Assert.False(f.File.Url.EndsWith('/')));   // a file: that one file
    }

    // ===================================================== W10-06: every tag in every view, by source ==

    [Fact]
    public async Task W1006_every_tag_that_loads_a_file_from_another_site_is_a_listed_file_with_its_hash()
    {
        var portal = await PortalPolicyAsync("Production");
        var admin = await AdminPolicyAsync("Production");
        var byUrl = Files.ToDictionary(f => f.File.Url, f => f.Name, StringComparer.Ordinal);
        var problems = new List<string>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var tags = 0;

        foreach (var (rel, source) in Views())
        {
            var isAdmin = rel.Replace('\\', '/').StartsWith("src/IPRO.Admin/", StringComparison.Ordinal);
            foreach (Match tag in Regex.Matches(source, @"<(script|link)\b[^>]*>", RegexOptions.IgnoreCase))
            {
                var address = Regex.Match(tag.Value, "\\b(?:src|href)=\"((?:https?:)?//[^\"]+)\"", RegexOptions.IgnoreCase);
                if (!address.Success) continue;
                // A page's own address for search engines is not a file the page loads.
                if (Regex.IsMatch(tag.Value, "\\brel=\"(?:canonical|alternate)\"", RegexOptions.IgnoreCase)) continue;
                tags++;
                var url = address.Groups[1].Value;
                if (!byUrl.TryGetValue(url, out var name))
                {
                    problems.Add($"{rel}: loads {url}, which IPRO.Utility.CdnFiles does not list (the policy will refuse it)");
                    continue;
                }
                seen[name] = seen.GetValueOrDefault(name) + 1;
                if (!tag.Value.Contains($" integrity=\"@IPRO.Utility.CdnFiles.{name}.Integrity\"", StringComparison.Ordinal))
                    problems.Add($"{rel}: the tag for {url} has no integrity=\"@IPRO.Utility.CdnFiles.{name}.Integrity\"");
                if (!tag.Value.Contains($" crossorigin=\"@IPRO.Utility.CdnFiles.{name}.CrossOrigin\"", StringComparison.Ordinal))
                    problems.Add($"{rel}: the tag for {url} has no crossorigin=\"@IPRO.Utility.CdnFiles.{name}.CrossOrigin\"");
                if (!(isAdmin ? admin : portal).Contains(" " + url, StringComparison.Ordinal))
                    problems.Add($"{rel}: {url} is not in the policy this page is sent with");
            }

            // No other mention of a public file host either (a tag written another way, a script that adds one).
            foreach (Match host in Regex.Matches(source, @"(?:https?:)?//(?:cdn\.jsdelivr\.net|cdnjs\.cloudflare\.com|unpkg\.com|cdn\.tiny\.cloud|fonts\.googleapis\.com|fonts\.gstatic\.com|ajax\.googleapis\.com|code\.jquery\.com)[^""'\s)<>]*"))
                if (!byUrl.ContainsKey(host.Value))
                    problems.Add($"{rel}: mentions {host.Value}, which is not a file of IPRO.Utility.CdnFiles");
            if (source.Contains("tiny.cloud", StringComparison.OrdinalIgnoreCase) || source.Contains("tinymce", StringComparison.OrdinalIgnoreCase))
                problems.Add($"{rel}: mentions TinyMCE, which nothing loads");
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
        // The scan really met the tags (48 when this was written), and each of the four files.
        Assert.True(tags >= 40, $"only {tags} tags found: the scan is not reading the views");
        Assert.All(Files, f => Assert.True(seen.GetValueOrDefault(f.Name) > 0, $"no view loads {f.File.Url}"));
    }

    [Fact]
    public void W1006_the_scripts_and_stylesheets_iPro_serves_itself_load_nothing_from_a_file_host()
    {
        var problems = new List<string>();
        foreach (var app in new[] { "IPRO.Web", "IPRO.Admin" })
        {
            var root = Path.Combine(RepoRoot(), "src", app, "wwwroot");
            if (!Directory.Exists(root)) continue;
            foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                         .Where(f => f.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".css", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".html", StringComparison.OrdinalIgnoreCase)))
            {
                var text = File.ReadAllText(file);
                foreach (var host in new[] { "cdn.jsdelivr.net", "cdnjs.cloudflare.com", "tiny.cloud", "unpkg.com", "fonts.googleapis.com" })
                    if (text.Contains(host, StringComparison.OrdinalIgnoreCase))
                        problems.Add($"{Path.GetRelativePath(RepoRoot(), file)}: mentions {host}");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    // ============================================================ W10-06: the hashes and the two attributes ==

    [Fact]
    public void W1006_a_hash_not_yet_taken_from_its_file_renders_neither_attribute()
    {
        var waiting = new CdnFile("https://files.example.test/a.css", "sha384-TODO_a_css");
        Assert.False(waiting.HasHash);
        Assert.Null(waiting.Integrity);     // Razor leaves an attribute whose value is null out of the tag
        Assert.Null(waiting.CrossOrigin);
        Assert.StartsWith(CdnFile.NotFilledPrefix, waiting.Hash);

        var filled = new CdnFile("https://files.example.test/a.css", "sha384-" + new string('A', 64));
        Assert.True(filled.HasHash);
        Assert.Equal("sha384-" + new string('A', 64), filled.Integrity);
        Assert.Equal("anonymous", filled.CrossOrigin);
    }

    // The four addresses, pinned. Each is a file its package SHIPS. jsDelivr also answers for names a package does
    // not ship (it minifies on request: chart.js has no dist/chart.umd.min.js), says in such a file's first lines
    // not to use integrity with it, and may build it differently one day: its hash would stop matching and the
    // browser would refuse the file. That cannot be told from a name, so a new address is checked by a person
    // (open the file: a generated one says so at its top) and then written here.
    [Fact]
    public void W1006_the_four_outside_files_are_these_exact_addresses()
    {
        Assert.Equal("https://cdn.jsdelivr.net/npm/bootstrap@5.3.0/dist/css/bootstrap.min.css", CdnFiles.BootstrapCss.Url);
        Assert.Equal("https://cdn.jsdelivr.net/npm/bootstrap@5.3.0/dist/js/bootstrap.bundle.min.js", CdnFiles.BootstrapJs.Url);
        Assert.Equal("https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.6.0/css/all.min.css", CdnFiles.FontAwesomeCss.Url);
        Assert.Equal("https://cdn.jsdelivr.net/npm/chart.js@4.4.0/dist/chart.umd.js", CdnFiles.ChartJs.Url);
        Assert.Equal("https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.6.0/webfonts/", CdnFiles.FontAwesomeFontsFolder);

        foreach (var (name, file) in Files)
        {
            // Where the name does tell: a version with no number ("@latest", a bare package) can change under its
            // hash, and jsDelivr's combined and GitHub addresses are built on request.
            Assert.DoesNotContain("@latest", file.Url);
            Assert.DoesNotContain("/combine/", file.Url);
            Assert.DoesNotContain("/gh/", file.Url);
            Assert.True(Regex.IsMatch(file.Url, @"(@\d+\.\d+\.\d+/|/\d+\.\d+\.\d+/)"), $"{name}: the address names no exact version");
        }
        // The one that was generated: the package ships dist/chart.umd.js, already minified.
        Assert.DoesNotContain("chart.umd.min.js", CdnFiles.ChartJs.Url);
    }

    [Fact]
    public void W1006_every_listed_file_has_a_real_hash()
    {
        foreach (var (name, file) in Files)
        {
            Assert.False(file.Hash.StartsWith(CdnFile.NotFilledPrefix, StringComparison.Ordinal), $"{name}: the hash was never taken from the file");
            Assert.DoesNotContain("TODO", file.Hash);
            // SHA-384 is 48 bytes: 64 base64 characters, no padding.
            Assert.Matches("^sha384-[A-Za-z0-9+/]{64}$", file.Hash);
            Assert.Equal(48, Convert.FromBase64String(file.Hash["sha384-".Length..]).Length);
            Assert.Equal(file.Hash, file.Integrity);
            Assert.Equal("anonymous", file.CrossOrigin);
            Assert.StartsWith("https://", file.Url);
        }
        Assert.Equal(4, Files.Select(f => f.File.Hash).Distinct().Count());
        Assert.Equal(4, Files.Select(f => f.File.Url).Distinct().Count());
    }

    public static IEnumerable<object[]> Designs() => PublicSitePages.Designs.Select(d => new object[] { d });

    [Theory]
    [MemberData(nameof(Designs))]
    public async Task W1006_a_public_site_page_is_sent_with_the_hash_on_each_outside_file(string design)
    {
        var site = PublicSitePages.Build(design);
        var html = WebUtility.HtmlDecode(await PublicSitePages.RenderAsync(site.Model("home")));

        var outside = Regex.Matches(html, @"<(?:script|link)\b[^>]*>", RegexOptions.IgnoreCase)
            .Select(m => m.Value)
            .Where(t => Regex.IsMatch(t, "\\b(?:src|href)=\"https?://(?:cdn\\.jsdelivr\\.net|cdnjs\\.cloudflare\\.com)/"))
            .ToList();
        Assert.Equal(2, outside.Count);   // Bootstrap's stylesheet and Font Awesome's; a public site loads no outside script
        foreach (var file in new[] { CdnFiles.BootstrapCss, CdnFiles.FontAwesomeCss })
        {
            var tag = Assert.Single(outside, t => t.Contains("href=\"" + file.Url + "\"", StringComparison.Ordinal));
            Assert.Contains(" integrity=\"" + file.Hash + "\"", tag);
            Assert.Contains(" crossorigin=\"anonymous\"", tag);
            Assert.Contains("rel=\"stylesheet\"", tag);
        }
        Assert.DoesNotContain("TODO", string.Join(" ", outside));

        // The page the browser tests open from disk carries neither attribute (PublicSitePages.WriteToDisk): its
        // Bootstrap is a local copy of another version, which no hash matches.
        var onDisk = PublicSitePages.StripIntegrity(await PublicSitePages.RenderAsync(site.Model("home")));
        Assert.DoesNotContain(" integrity=", onDisk);
        Assert.DoesNotContain(" crossorigin=", onDisk);
        Assert.Contains("href=\"" + CdnFiles.BootstrapCss.Url + "\" rel=\"stylesheet\"", onDisk);
    }

    // ================================================================================== harness ==

    private static readonly (string Name, CdnFile File)[] Files =
    {
        ("BootstrapCss", CdnFiles.BootstrapCss),
        ("BootstrapJs", CdnFiles.BootstrapJs),
        ("FontAwesomeCss", CdnFiles.FontAwesomeCss),
        ("ChartJs", CdnFiles.ChartJs),
    };

    // Every Razor view of both apps, as (path from the repository's root, text).
    private static IEnumerable<(string Rel, string Source)> Views()
    {
        var root = RepoRoot();
        foreach (var app in new[] { "IPRO.Web", "IPRO.Admin" })
        {
            var folder = Path.Combine(root, "src", app);
            foreach (var file in Directory.EnumerateFiles(folder, "*.cshtml", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, file);
                var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                // Build output and an old publish folder are not the source.
                if (parts.Any(p => p is "bin" or "obj" or "publish")) continue;
                yield return (rel, File.ReadAllText(file));
            }
        }
    }

    private static async Task<string> PortalPolicyAsync(string environment)
    {
        var middleware = new IPRO.Web.Middleware.SecurityHeadersMiddleware(_ => Task.CompletedTask, new HostEnvironment(environment), PolicyConfiguration());
        var context = new DefaultHttpContext();
        await middleware.InvokeAsync(context);
        return WithFixedNonce(context.Response.Headers["Content-Security-Policy"].ToString());
    }

    private static async Task<string> AdminPolicyAsync(string environment)
    {
        var middleware = new IPRO.Admin.Middleware.SecurityHeadersMiddleware(_ => Task.CompletedTask, PolicyConfiguration(), new HostEnvironment(environment));
        var context = new DefaultHttpContext();
        await middleware.InvokeAsync(context);
        return WithFixedNonce(context.Response.Headers["Content-Security-Policy"].ToString());
    }

    private static string WithFixedNonce(string policy) => Regex.Replace(policy, "'nonce-[^']+'", "'nonce-N'");

    private static IConfiguration PolicyConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["App:BaseUrl"] = "https://portal.example.test/"
    }).Build();

    private sealed class HostEnvironment(string name) : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "IPRO.Web";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = name;
    }

    // ---- the reminder job ----

    private static OverdueInvoiceReminderJob ReminderJob(IPRODbContext db, IEmailService email, ILogger<OverdueInvoiceReminderJob>? logger = null) =>
        new(db, new GrantAll(), email, new ConfigurationBuilder().Build(), logger ?? NullLogger<OverdueInvoiceReminderJob>.Instance);

    // One adviser with one invoice nine days past due (the "7 days overdue" stage, whatever the time zone).
    private static async Task<int> OneOverdueInvoiceAsync(TestDatabase testDb)
    {
        await using var seed = testDb.CreateContext();
        var today = AgentLocalTime.FromUtc(DateTime.UtcNow, AgentLocalTime.DefaultTimeZone).Date;
        var agentId = await ReminderAgentAsync(seed);
        return await OverdueInvoiceAsync(seed, agentId, today.AddDays(-9));
    }

    // As InvoiceReminders523Tests seeds them.
    private static async Task<int> ReminderAgentAsync(IPRODbContext db)
    {
        var rule = new BillingRule { PackageName = ($"T13H-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t13h-{Guid.NewGuid():N}")[..20],
            Email = $"{Guid.NewGuid():N}@example.test",
            FirstName = "Remind",
            LastName = "Agent",
            CompanyName = "Remind Co",
            DomainName = ($"t13h-{Guid.NewGuid():N}")[..24],
            PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<int> OverdueInvoiceAsync(IPRODbContext db, int agentId, DateTime dueDate)
    {
        var client = new Client
        {
            AgentUserId = agentId, FirstName = "Cli", LastName = "Ent",
            Email = $"{Guid.NewGuid():N}@example.test"
        };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var invoice = new ClientInvoice
        {
            AgentUserId = agentId, ClientId = client.Id,
            DocumentType = ClientInvoiceDocumentType.Invoice, Status = ClientInvoiceStatus.Sent,
            DocumentNumber = ($"H-{Guid.NewGuid():N}")[..20], Total = 250m, Currency = "CAD",
            ViewToken = Guid.NewGuid().ToString("N"),
            IssueDate = dueDate.AddDays(-14),
            DueDate = dueDate,
            SentAt = DateTime.UtcNow.AddDays(-25)
        };
        db.ClientInvoices.Add(invoice);
        await db.SaveChangesAsync();
        return invoice.Id;
    }

    // ---- the trial job ----

    private static TrialReminderJob TrialJob(IPRODbContext db, IEmailService email) =>
        new(db, email, new ConfigurationBuilder().Build(), NullLogger<TrialReminderJob>.Instance);

    // An adviser on a trial that ends on the given day, never subscribed, no notice sent yet; the package reminds
    // 7, 3 and 1 days before the end.
    private static async Task<int> TrialAdviserAsync(IPRODbContext db, DateTime trialEnds)
    {
        var rule = new BillingRule { PackageName = $"T13H-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m, AnnualPrice = 600m, TrialReminderDayOffsets = "7,3,1" };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"t13h-{Guid.NewGuid():N}"[..20], Email = $"t13h-{Guid.NewGuid():N}"[..14] + "@example.test",
            FirstName = "Trial", LastName = "Check", DomainName = $"t13h-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario", PackageId = rule.Id, TrialEndsAt = trialEnds, IsActive = true,
            TimeZone = string.Empty, TrialRemindersSentCount = 0
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return agent.Id;
    }

    // ---- the recurring job ----

    // A paying adviser with one monthly schedule whose date was three days ago: due on any adviser's calendar,
    // and its next date is in the future, so one run makes one invoice.
    private static async Task<(int AgentId, int ScheduleId, DateTime RunDate)> DueScheduleAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();
        var rule = new BillingRule { PackageName = $"R13H-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m, AnnualPrice = 600m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = $"r13h-{Guid.NewGuid():N}"[..20], Email = $"r13h-{Guid.NewGuid():N}"[..14] + "@example.test",
            FirstName = "Month", LastName = "End", DomainName = $"r13h-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario", PackageId = rule.Id, IsActive = true, TimeZone = string.Empty
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        db.Add(new IPRO.Entities.Billing
        {
            AgentUserId = agent.Id, BillingRuleId = rule.Id, Amount = 60m, Status = BillingStatus.Active, Period = BillingPeriod.Monthly,
            StartDate = DateTime.UtcNow.AddDays(-40), NextBillingDate = DateTime.UtcNow.AddDays(20)
        });
        var client = new Client { AgentUserId = agent.Id, FirstName = "Ava", LastName = "Chen", Email = $"a-{Guid.NewGuid():N}"[..12] + "@example.test", Province = "Ontario" };
        db.Add(client);
        await db.SaveChangesAsync();

        var runDate = DateTime.UtcNow.Date.AddDays(-3);
        var schedule = new RecurringInvoiceSchedule
        {
            AgentUserId = agent.Id, ClientId = client.Id, Frequency = RecurringInvoiceFrequency.Monthly, NextRunDate = runDate, AnchorDay = runDate.Day,
            DueInDays = 15, IsActive = true, Notes = "monthly retainer",
            LineItems = { new RecurringInvoiceLineItem { Description = "Retainer", Quantity = 1, UnitPrice = 100m, IsTaxable = false, SortOrder = 1 } }
        };
        db.Add(schedule);
        await db.SaveChangesAsync();
        return (agent.Id, schedule.Id, runDate);
    }

    // The real invoice service, with something run just before it hands out an invoice number.
    private sealed class HookedInvoiceService(IClientInvoiceService inner, Func<Task> beforeNumber) : IClientInvoiceService
    {
        public Task<ClientInvoiceTaxResult> CalculateTaxAsync(Client client, decimal taxableAmount) => inner.CalculateTaxAsync(client, taxableAmount);
        public Task<ClientInvoiceTaxResult> CalculateTaxAsync(Client client, AgentUser? business, decimal taxableAmount) => inner.CalculateTaxAsync(client, business, taxableAmount);
        public Task<IReadOnlyList<ProvinceTaxRate>> ActiveTaxRatesAsync() => inner.ActiveTaxRatesAsync();
        public async Task<string> GenerateDocumentNumberAsync(int agentUserId, ClientInvoiceDocumentType documentType)
        {
            await beforeNumber();
            return await inner.GenerateDocumentNumberAsync(agentUserId, documentType);
        }
    }

    // ---- fakes ----

    // Records who was written to, then does what the test scripted: run something, answer, or throw.
    private sealed class ScriptedEmail(List<string> sent) : IEmailService
    {
        public Func<Task>? AfterRecording { get; init; }
        public Func<EmailSendResult>? Answer { get; init; }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

        public async Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            if (Answer != null) return Answer();     // a failure or a throw: nothing went, nothing is recorded
            sent.Add(toEmail);
            if (AfterRecording != null) await AfterRecording();
            return EmailSendResult.Sent($"acs-{sent.Count}");
        }

        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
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

    // Error-level log lines with their exception, so a failure the job swallowed is named.
    private sealed class RecordingErrors<T> : ILogger<T>
    {
        public List<string> Errors { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
                Errors.Add(formatter(state, exception) + (exception == null ? string.Empty : " :: " + exception.GetType().Name + ": " + exception.Message));
        }
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    private static string Read(string relative) => File.ReadAllText(Path.Combine(RepoRoot(), relative));
}
