using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 748: what was left of three findings of the whole-code audit (683, 2026-11-26).
//   X05-01  a visitor's double click on a public form made two contacts; Restore from Recently Deleted added a
//           contact outside the account's contact lock
//   X03-01  names typed into the public forms were saved with their control characters
//   X04-03  the log line for a sign-up confirmation that did not go printed the adviser's sentence, not the provider's words
public class Remainders748ContactTests
{
    private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";

    // ---------------------------------------------------------------- X05-01: the visitor lock itself

    [Fact]
    public void The_lock_name_fits_MySQL_and_holds_no_address()
    {
        var name = PublicContactLock.NameOf(7481, "  Reader@Example.COM ");
        Assert.StartsWith("ipro:pc:7481:", name);
        Assert.Equal("ipro:pc:7481:".Length + 16, name.Length);
        Assert.DoesNotContain("@", name);
        Assert.DoesNotContain("reader", name, StringComparison.OrdinalIgnoreCase);
        // The same mailbox however it was typed; another mailbox, or another adviser, is another lock.
        Assert.Equal(name, PublicContactLock.NameOf(7481, "reader@example.com"));
        Assert.NotEqual(name, PublicContactLock.NameOf(7481, "writer@example.com"));
        Assert.NotEqual(name, PublicContactLock.NameOf(7482, "reader@example.com"));
        // MySQL takes 64 characters at most.
        Assert.True(PublicContactLock.NameOf(int.MaxValue, new string('a', 300) + "@example.com").Length <= 64);
        Assert.True(PublicContactLock.NameOf(1, null).Length <= 64);
    }

    [Fact]
    public async Task A_second_session_waits_for_the_lock_is_refused_in_time_and_gets_it_once_it_is_given_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var one = testDb.CreateContext();
        await using var two = testDb.CreateContext();
        // A named lock is the whole server's, so the adviser's number is new for each run.
        var adviser = Random.Shared.Next(1_000_000, 2_000_000_000);
        var address = $"held-{Guid.NewGuid():N}@example.com";
        var log = new RecordingLogger();

        var first = await PublicContactLock.AcquireAsync(one, adviser, address, log);
        Assert.True(first.Held);
        // The session that holds it stays open for as long as it is held.
        Assert.Equal(System.Data.ConnectionState.Open, one.Database.GetDbConnection().State);

        // Another session: it waits the second it was given, is not given the lock, and goes on.
        var watch = Stopwatch.StartNew();
        var refused = await PublicContactLock.AcquireAsync(two, adviser, address.ToUpperInvariant() + " ", log, waitSeconds: 1);
        watch.Stop();
        Assert.False(refused.Held);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(800), $"waited only {watch.Elapsed}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"waited {watch.Elapsed}");
        // Nothing is held, so the connection opened for the wait is closed again.
        Assert.Equal(System.Data.ConnectionState.Closed, two.Database.GetDbConnection().State);
        await refused.DisposeAsync();
        // One warning, with the adviser's number and without the address.
        var warning = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning);
        Assert.Contains(adviser.ToString(CultureInfo.InvariantCulture), warning.Text);
        Assert.DoesNotContain("example.com", warning.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("held-", warning.Text, StringComparison.OrdinalIgnoreCase);

        // Another address of the same adviser is not kept waiting.
        var other = await PublicContactLock.AcquireAsync(two, adviser, "other-" + address, log, waitSeconds: 1);
        Assert.True(other.Held);
        await other.DisposeAsync();

        // Given back (twice does no harm), the connection it opened is closed, and the second session gets it.
        await first.DisposeAsync();
        await first.DisposeAsync();
        Assert.Equal(System.Data.ConnectionState.Closed, one.Database.GetDbConnection().State);
        var after = await PublicContactLock.AcquireAsync(two, adviser, address, log, waitSeconds: 1);
        Assert.True(after.Held);
        await after.DisposeAsync();
        Assert.Single(log.Lines, l => l.Level == LogLevel.Warning);
    }

    // A connection the caller opened itself is left open: only one the lock opened is closed by it.
    [Fact]
    public async Task The_lock_leaves_a_connection_it_did_not_open_as_it_found_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await db.Database.OpenConnectionAsync();
        var lease = await PublicContactLock.AcquireAsync(db, Random.Shared.Next(1_000_000, 2_000_000_000), "open-748@example.com", null, waitSeconds: 1);
        Assert.True(lease.Held);
        await lease.DisposeAsync();
        Assert.Equal(System.Data.ConnectionState.Open, db.Database.GetDbConnection().State);
        Assert.Equal(0, await db.Clients.CountAsync());
    }

    // ---------------------------------------------------------------- X05-01: the public forms

    // Both posts of a double click arrive while the test holds the lock for that adviser and address, so both are
    // at the look-up at the same moment. Before: neither waited, both found no contact and both added one.
    [Fact]
    public async Task Two_posts_of_one_newsletter_sign_up_at_the_same_moment_make_one_contact()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        SeededSite site;
        await using (var seed = testDb.CreateContext()) site = await SeedSiteAsync(seed);
        var server = new Server();
        var visitor = FreshAddress();
        var email = $"twice-{Guid.NewGuid():N}"[..18] + "@example.com";

        await using var holder = testDb.CreateContext();
        var held = await PublicContactLock.AcquireAsync(holder, site.AgentId, CanonicalEmail.Canonical(email), null);
        Assert.True(held.Held);

        await using var firstDb = testDb.CreateContext();
        await using var secondDb = testDb.CreateContext();
        var first = Task.Run(() => SubmitLeadAsync(firstDb, server, site.Host, visitor, WebsiteLeadTypes.Newsletter, email));
        var second = Task.Run(() => SubmitLeadAsync(secondDb, server, site.Host, visitor, WebsiteLeadTypes.Newsletter, email));

        // Both wait for the lock (up to PublicContactLock.WaitSeconds); neither has answered yet.
        await Task.Delay(TimeSpan.FromMilliseconds(1500));
        Assert.False(first.IsCompleted, "the first post did not wait for the contact lock");
        Assert.False(second.IsCompleted, "the second post did not wait for the contact lock");
        await held.DisposeAsync();
        await Task.WhenAll(first, second);

        await using var check = testDb.CreateContext();
        var contact = Assert.Single(await check.Clients.AsNoTracking().Where(c => c.AgentUserId == site.AgentId).ToListAsync());
        Assert.Equal(email, contact.Email);
        // Each post's lead belongs to that one contact (how many leads there are is not this change's business).
        var leads = await check.WebsiteLeads.AsNoTracking().Where(l => l.AgentUserId == site.AgentId).ToListAsync();
        Assert.NotEmpty(leads);
        Assert.All(leads, l => Assert.Equal(contact.Id, l.ClientId));
        // Neither request left its connection holding anything: the lock is free at once.
        var free = await PublicContactLock.AcquireAsync(holder, site.AgentId, CanonicalEmail.Canonical(email), null, waitSeconds: 1);
        Assert.True(free.Held);
        await free.DisposeAsync();
    }

    // The lock never refuses a visitor: held elsewhere for longer than the wait, the form is still taken.
    [Fact]
    public async Task A_form_that_cannot_get_the_lock_is_taken_all_the_same()
    {
        Assert.Equal(5, PublicContactLock.WaitSeconds);
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        SeededSite site;
        await using (var seed = testDb.CreateContext()) site = await SeedSiteAsync(seed);
        var email = $"busy-{Guid.NewGuid():N}"[..18] + "@example.com";

        await using var holder = testDb.CreateContext();
        var held = await PublicContactLock.AcquireAsync(holder, site.AgentId, email, null);
        Assert.True(held.Held);

        await using var db = testDb.CreateContext();
        var log = new RecordingLogger();
        var result = await SubmitLeadAsync(db, new Server(), site.Host, FreshAddress(), WebsiteLeadTypes.Contact, email, message: "Please call me.", log: log);
        await held.DisposeAsync();

        Assert.IsType<LocalRedirectResult>(result.Result);
        Assert.Null(result.Note);
        await using var check = testDb.CreateContext();
        Assert.Equal(1, await check.Clients.CountAsync(c => c.AgentUserId == site.AgentId && c.Email == email));
        Assert.Equal(1, await check.WebsiteLeads.CountAsync(l => l.AgentUserId == site.AgentId && l.Email == email));
        var warning = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("public contact lock", StringComparison.Ordinal));
        Assert.DoesNotContain(email, warning.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Each_public_form_looks_the_contact_up_behind_the_visitor_lock_and_gives_it_back_once_saved()
    {
        var controller = Lock583.Read(@"src\IPRO.Web\Controllers\PublicWebsiteController.cs");
        const string take = "await using var contactLock = await PublicContactLock.AcquireAsync(_db, website.AgentUserId, CanonicalEmail.Canonical(";
        const string giveBack = "await contactLock.DisposeAsync();";
        var at = 0;
        for (var form = 0; form < 3; form++)
        {
            var taken = controller.IndexOf(take, at, StringComparison.Ordinal);
            Assert.True(taken > 0, $"form {form + 1} does not take the lock");
            var lookedUp = controller.IndexOf("var client = await _db.Clients.FirstOrDefaultAsync(c => c.AgentUserId == website.AgentUserId && c.Email == ", taken, StringComparison.Ordinal);
            var added = controller.IndexOf("_db.Clients.Add(client);", taken, StringComparison.Ordinal);
            var saved = controller.IndexOf("await _db.SaveChangesAsync();", added, StringComparison.Ordinal);
            var givenBack = controller.IndexOf(giveBack, taken, StringComparison.Ordinal);
            var leadMade = controller.IndexOf("var lead = new WebsiteLead", taken, StringComparison.Ordinal);
            Assert.True(taken < lookedUp && lookedUp < added && added < saved && saved < givenBack && givenBack < leadMade,
                $"form {form + 1}: take {taken}, look up {lookedUp}, add {added}, save {saved}, give back {givenBack}, lead {leadMade}");
            at = givenBack + giveBack.Length;
        }
        // And no fourth place adds a contact from a public form without it.
        Assert.Equal(3, Count(controller, "_db.Clients.Add(client);"));
        Assert.Equal(3, Count(controller, take));
        // The account's row lock (the adviser's own screens) is not taken by a public form.
        Assert.DoesNotContain("FOR UPDATE", controller);
    }

    // ---------------------------------------------------------------- X03-01

    [Fact]
    public async Task A_name_typed_with_control_characters_is_saved_without_them_and_the_message_keeps_its_lines()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        SeededSite site;
        await using (var seed = testDb.CreateContext()) site = await SeedSiteAsync(seed);
        await using var db = testDb.CreateContext();
        var server = new Server();
        var bell = ((char)7).ToString();
        var nul = ((char)0).ToString();
        var typedFirst = "  Da\r\nna\t";
        var typedLast = "Riv" + bell + "ers" + nul;
        const string message = "Line one.\nLine two.";

        var taken = await SubmitLeadAsync(db, server, site.Host, FreshAddress(), WebsiteLeadTypes.Contact, "ctl-748@example.com",
            firstName: typedFirst, lastName: typedLast, message: message);
        Assert.IsType<LocalRedirectResult>(taken.Result);
        Assert.Null(taken.Note);

        await using var check = testDb.CreateContext();
        var contact = await check.Clients.AsNoTracking().SingleAsync(c => c.AgentUserId == site.AgentId);
        var lead = await check.WebsiteLeads.AsNoTracking().SingleAsync(l => l.AgentUserId == site.AgentId);
        // Each control character became a space, and the ends are trimmed (EmailSendText.CleanSubject's rule).
        Assert.Equal("Da  na", contact.FirstName);
        Assert.Equal("Riv ers", contact.LastName);
        Assert.Equal("Da  na", lead.FirstName);
        Assert.Equal("Riv ers", lead.LastName);
        foreach (var name in new[] { contact.FirstName, contact.LastName, lead.FirstName, lead.LastName })
            Assert.False((name ?? string.Empty).Any(char.IsControl), "a control character was saved in a name");
        // A message is not a name: its line break is the visitor's.
        Assert.Equal(message, lead.Message);

        // A first name that is nothing but such characters is a missing first name: nothing is saved.
        await using var again = testDb.CreateContext();
        var refused = await SubmitLeadAsync(again, server, site.Host, FreshAddress(), WebsiteLeadTypes.Contact, "ctl2-748@example.com",
            firstName: bell + "\t" + nul, lastName: "Rivers", message: "Hello.");
        Assert.NotNull(refused.Note);
        Assert.Contains("Enter your first name.", refused.Note);
        await using var checkAgain = testDb.CreateContext();
        Assert.Equal(1, await checkAgain.Clients.CountAsync(c => c.AgentUserId == site.AgentId));
        Assert.Equal(1, await checkAgain.WebsiteLeads.CountAsync(l => l.AgentUserId == site.AgentId));
    }

    [Fact]
    public void Every_public_form_cleans_the_names_it_reads()
    {
        var controller = Lock583.Read(@"src\IPRO.Web\Controllers\PublicWebsiteController.cs");
        // The lead form, the custom form and the testimonial form; then the form on a professional's own website.
        Assert.Equal(3, Count(controller, "model.FirstName = CleanFirstName(model.FirstName);"));
        Assert.Equal(3, Count(controller, "model.LastName = CleanName(model.LastName);"));
        Assert.Contains("var firstName = Truncate(CleanName(model.FirstName), 80);", controller);
        Assert.Contains("var lastName = Truncate(CleanName(model.LastName), 80);", controller);
        Assert.Contains("private static string CleanName(string? typed) => EmailSendText.CleanSubject(typed);", controller);
        // No name is read the old way any more.
        Assert.DoesNotContain("model.FirstName?.Trim()", controller);
        Assert.DoesNotContain("model.LastName?.Trim()", controller);
    }

    // ---------------------------------------------------------------- X04-03

    [Fact]
    public async Task A_confirmation_that_did_not_go_is_logged_with_the_providers_words_which_the_visitor_never_sees()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        SeededSite site;
        await using (var seed = testDb.CreateContext()) site = await SeedSiteAsync(seed);
        await using var db = testDb.CreateContext();
        const string providersWords = "550 5.7.1 sender not linked (test detail 748)";
        var server = new Server(EmailSendResult.Failed(EmailSendText.NotAvailable, providersWords));
        var log = new RecordingLogger();

        var answer = await SubmitLeadAsync(db, server, site.Host, FreshAddress(), WebsiteLeadTypes.Newsletter, "x0403-748@example.com", log: log);

        var line = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning && l.Text.StartsWith("Sign-up confirmation (", StringComparison.Ordinal));
        Assert.Contains(providersWords, line.Text);
        Assert.DoesNotContain(providersWords, answer.Note ?? string.Empty);
        Assert.DoesNotContain("test detail 748", Assert.IsType<LocalRedirectResult>(answer.Result).Url);
    }

    // ---------------------------------------------------------------- X05-01: Restore

    [Fact]
    public async Task A_restore_inside_the_callers_transaction_leaves_the_commit_to_the_caller()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "r748-own", "r748-own@example.test");
        await using var db = testDb.CreateContext();
        var itemId = await BinnedAsync(db, agentId, "binned-own-748@example.com");

        // The caller's transaction: the restore joins it, commits nothing, and is undone with it.
        await using (var callers = await db.Database.BeginTransactionAsync())
        {
            var restoredId = await ClientRecycleBin.RestoreAsync(db, itemId, agentId);
            Assert.NotNull(restoredId);
            Assert.Same(callers, db.Database.CurrentTransaction);
            Assert.True(await db.Clients.AsNoTracking().AnyAsync(c => c.Id == restoredId!.Value));
            await using (var outside = testDb.CreateContext())
                Assert.False(await outside.Clients.AnyAsync(c => c.AgentUserId == agentId));
            await callers.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        await using (var check = testDb.CreateContext())
        {
            Assert.False(await check.Clients.AnyAsync(c => c.AgentUserId == agentId));
            Assert.True(await check.ClientRecycleBinItems.AnyAsync(i => i.Id == itemId));
        }

        // With no transaction open it still opens and commits its own, as before.
        var again = await ClientRecycleBin.RestoreAsync(db, itemId, agentId);
        Assert.NotNull(again);
        Assert.Null(db.Database.CurrentTransaction);
        await using (var check = testDb.CreateContext())
        {
            var back = await check.Clients.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId);
            Assert.Equal(again!.Value, back.Id);
            Assert.Equal("binned-own-748@example.com", back.Email);
            Assert.Equal("First call", (await check.ClientComments.AsNoTracking().SingleAsync(c => c.ClientId == back.Id)).Comment);
            Assert.False(await check.ClientRecycleBinItems.AnyAsync(i => i.Id == itemId));
        }
    }

    [Fact]
    public async Task Restore_on_the_Clients_screen_still_brings_the_person_back_and_keeps_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "r748-scr", "r748-scr@example.test");
        await using var db = testDb.CreateContext();
        var itemId = await BinnedAsync(db, agentId, "binned-scr-748@example.com");

        var controller = Clients(db, agentId);
        var answer = Assert.IsType<RedirectToActionResult>(await controller.Restore(itemId));
        Assert.Equal(nameof(ClientsController.Details), answer.ActionName);
        Assert.StartsWith("Client restored", Assert.IsType<string>(controller.TempData["Success"]));
        Assert.Null(db.Database.CurrentTransaction);

        await using var check = testDb.CreateContext();
        var back = await check.Clients.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId);
        Assert.Equal(back.Id, answer.RouteValues!["id"]);
        Assert.False(await check.ClientRecycleBinItems.AnyAsync(i => i.Id == itemId));

        // Pressed again (the item is gone), and by another adviser: not found, nothing added.
        Assert.IsType<NotFoundResult>(await Clients(db, agentId).Restore(itemId));
        Assert.Equal(1, await check.Clients.CountAsync(c => c.AgentUserId == agentId));
    }

    // While an import (or another contact change) holds the account's contact lock, Restore says so and changes nothing.
    [Fact]
    public async Task A_restore_that_cannot_get_the_contact_lock_in_time_says_so_and_changes_nothing()
    {
        Assert.Equal("Another import or contact change on your account is still being saved. Nothing was changed; please try again in a minute.",
            ClientsController.ContactsBusyOnRestore);
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "r748-busy", "r748-busy@example.test");
        int itemId;
        await using (var seed = testDb.CreateContext()) itemId = await BinnedAsync(seed, agentId, "binned-busy-748@example.com");

        await using var holder = testDb.CreateContext();
        var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {agentId} FOR UPDATE");

        await using var db = testDb.CreateContext();
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("SET SESSION innodb_lock_wait_timeout = 1");
        var busy = Clients(db, agentId);
        var answer = Assert.IsType<RedirectToActionResult>(await busy.Restore(itemId));
        Assert.Equal(nameof(ClientsController.RecycleBin), answer.ActionName);
        Assert.Equal("Binned Reader was not restored. " + ClientsController.ContactsBusyOnRestore, busy.TempData["Error"]);
        Assert.Null(busy.TempData["Success"]);
        await held.RollbackAsync();
        await held.DisposeAsync();
        await using (var check = testDb.CreateContext())
        {
            Assert.False(await check.Clients.AnyAsync(c => c.AgentUserId == agentId));
            Assert.True(await check.ClientRecycleBinItems.AnyAsync(i => i.Id == itemId));
        }

        // Tried again once the other save is over, on the same connection: the person comes back.
        var free = Clients(db, agentId);
        Assert.Equal(nameof(ClientsController.Details), Assert.IsType<RedirectToActionResult>(await free.Restore(itemId)).ActionName);
        await using (var check = testDb.CreateContext())
            Assert.Equal(1, await check.Clients.CountAsync(c => c.AgentUserId == agentId));
    }

    [Fact]
    public void Restore_takes_the_contact_lock_before_its_checks_and_commits_after_the_restore()
    {
        var controller = Lock583.Read(@"src\IPRO.Web\Controllers\ClientsController.cs");
        var restore = controller[controller.IndexOf("public async Task<IActionResult> Restore(int id)", StringComparison.Ordinal)..];
        restore = restore[..restore.IndexOf("public async Task<IActionResult> AddComment(", StringComparison.Ordinal)];
        var begun = restore.IndexOf("await using var restoring = await _db.Database.BeginTransactionAsync();", StringComparison.Ordinal);
        var locked = restore.IndexOf("if (!await TryLockContactsAsync(restoring))", StringComparison.Ordinal);
        var counted = restore.IndexOf("var limit = await GetContactLimitStatusAsync();", StringComparison.Ordinal);
        var lookedUp = restore.IndexOf("await ValidateUniqueEmailAsync(binned.Email);", StringComparison.Ordinal);
        var restored = restore.IndexOf("restoredId = await ClientRecycleBin.RestoreAsync(_db, id, AgentId);", StringComparison.Ordinal);
        var committed = restore.IndexOf("await restoring.CommitAsync();", StringComparison.Ordinal);
        Assert.True(begun > 0 && begun < locked && locked < counted && counted < lookedUp && lookedUp < restored && restored < committed,
            $"begin {begun}, lock {locked}, limit {counted}, address {lookedUp}, restore {restored}, commit {committed}");

        var bin = Lock583.Read(@"src\IPRO.DataAccess\ClientRecycleBin.cs");
        var restoreAsync = bin[bin.IndexOf("public static async Task<int?> RestoreAsync(", StringComparison.Ordinal)..];
        restoreAsync = restoreAsync[..restoreAsync.IndexOf("// ---- capture", StringComparison.Ordinal)];
        Assert.Contains("await using var ownTransaction = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync() : null;", restoreAsync);
        Assert.Contains("if (ownTransaction != null) await ownTransaction.CommitAsync();", restoreAsync);
        // It no longer commits or rolls back a transaction that may be the caller's.
        Assert.DoesNotContain("await transaction.CommitAsync();", restoreAsync);
        Assert.DoesNotContain("await transaction.RollbackAsync();", restoreAsync);
    }

    // ---------------------------------------------------------------- harness

    // One web server: its memory and its keys are shared by the requests; each request has its own database context.
    private sealed class Server
    {
        public Server(EmailSendResult? emailAnswer = null) => Email = new QuietEmail(emailAnswer);
        public IMemoryCache Cache { get; } = new MemoryCache(new MemoryCacheOptions());
        public IDataProtectionProvider Keys { get; } = new EphemeralDataProtectionProvider();
        public QuietEmail Email { get; }
    }

    private sealed record SeededSite(int AgentId, int WebsiteId, string Host);

    private sealed record Posted(IActionResult Result, string? Note);

    // An address of the range kept for tests of networks (198.18.0.0/15), new for each use: the public forms count
    // by visitor address, in memory shared by every test of the run.
    private static IPAddress FreshAddress() =>
        new(new byte[] { 198, 18, (byte)Random.Shared.Next(1, 255), (byte)Random.Shared.Next(1, 255) });

    // A published website on its own proven domain, as Batch24PublicTests seeds one.
    private static async Task<SeededSite> SeedSiteAsync(IPRODbContext db)
    {
        var tag = Guid.NewGuid().ToString("N");
        var host = $"r748-{tag}"[..15] + ".example.com";
        var agent = new AgentUser
        {
            UserName = $"r748-{tag}"[..20], Email = $"r748-{tag}"[..15] + "@example.com",
            FirstName = "Morgan", LastName = "Hale", CompanyName = "Hale Planning",
            DomainName = $"r748-{tag}"[..24], Country = "Canada", Province = "Ontario"
        };
        var template = new WebsiteTemplate { TemplateKey = $"tk-{tag}"[..16], Name = "Test", BusinessType = "All" };
        db.AddRange(agent, template);
        await db.SaveChangesAsync();
        var website = new AgentWebsite { AgentUserId = agent.Id, TemplateId = template.Id, IsPublished = true, CustomDomain = host };
        db.Add(website);
        await db.SaveChangesAsync();
        db.Add(new AgentDomain { AgentUserId = agent.Id, AgentWebsiteId = website.Id, DomainName = host, WwwDomain = host, RootDomain = host, IsPrimary = true, OwnershipVerifiedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new SeededSite(agent.Id, website.Id, host);
    }

    // One post of a website's lead form from `visitor`, the security question answered right.
    private static async Task<Posted> SubmitLeadAsync(IPRODbContext db, Server server, string host, IPAddress visitor, string type, string email,
        string firstName = "Dana", string lastName = "Rivers", string? message = null, RecordingLogger? log = null)
    {
        var configuration = new ConfigurationBuilder().Build();
        var consent = new EmailConsentService(db, configuration, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        ILogger<PublicWebsiteController> logger = log == null ? NullLogger<PublicWebsiteController>.Instance : log.For<PublicWebsiteController>();
        var controller = new PublicWebsiteController(db, new Lock583.GrantAll(), server.Email, logger, configuration, server.Keys, null!, server.Cache, consent);
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        http.Request.Headers.UserAgent = Browser;
        http.Connection.RemoteIpAddress = visitor;
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());

        var drawn = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
        var result = await controller.SubmitLead(new WebsiteLeadFormViewModel
        {
            SubmissionType = type, ReturnPath = "/",
            FirstName = firstName, LastName = lastName, Email = email, ConsentGiven = true,
            Message = message ?? string.Empty,
            FormStartedAt = drawn,
            CaptchaToken = server.Keys.CreateProtector("IPRO.Web.PublicWebsite.Captcha.v1").Protect($"7|{drawn}|{Guid.NewGuid():N}"),
            CaptchaAnswer = "7"
        });
        return new Posted(result, controller.TempData[PublicFormRetry.NoteKey] as string);
    }

    // One contact with a note, deleted to Recently Deleted. Answers the bin item's id.
    private static async Task<int> BinnedAsync(IPRODbContext db, int agentId, string email)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Binned", LastName = "Reader", Email = email };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        db.ClientComments.Add(new ClientComment { ClientId = client.Id, Comment = "First call", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var item = await ClientRecycleBin.DeleteToBinAsync(db, client.Id);
        db.ChangeTracker.Clear();
        return item!.Id;
    }

    // The adviser's Clients pages, signed in as `agentId`, on a plan with no contact limit.
    private static ClientsController Clients(IPRODbContext db, int agentId)
    {
        db.ChangeTracker.Clear();   // another request
        return Lock583.Prepare(new ClientsController(new ClientService(new UnitOfWork(db), db), new ContactImporter(NullLogger<ContactImporter>.Instance),
                new UnitOfWork(db), db, new Lock583.GrantAll(), new QuietEmail(null), null!, null!, new EphemeralDataProtectionProvider(), Lock583.Config,
                new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>())),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString(CultureInfo.InvariantCulture))));
    }

    private static int Count(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    // An email service that keeps nothing, so two requests can use it at the same moment. It answers `answer`, or "sent".
    private sealed class QuietEmail(EmailSendResult? answer) : IEmailService
    {
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            Task.FromResult(answer ?? EmailSendResult.Sent("test"));
        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
