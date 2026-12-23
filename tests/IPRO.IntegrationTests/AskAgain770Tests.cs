using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 770 (the owner, 2026-12-22: "Yes, build it"): "Ask again" owes the client one email, which goes by itself a
// quarter of an hour after the last "ask again", whatever was emailed earlier that day. Before, it waited for the next
// morning's run, and the owner waited a day for nothing (2026-12-16, on production).
public partial class DocumentRequests660Tests
{
    [Fact]
    public async Task Asking_again_sends_one_email_by_itself_a_quarter_of_an_hour_after_the_last_one()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (_, clientId) = await SeedAsync(testDb, "a770", activated: true);
        var now = new DateTime(2027, 2, 10, 16, 0, 0, DateTimeKind.Utc);
        // Emailed this same morning: the morning's rule alone would send nothing more today.
        var request = await RequestAsync(db, clientId, now.AddHours(-2),
            DocumentRequestItemStatus.Received, DocumentRequestItemStatus.Received, DocumentRequestItemStatus.Accepted);
        var items = request.Items.OrderBy(i => i.SortOrder).ToList();

        DocumentRequests.AskAgain(request, items[0], "Page 2 is missing", now);
        DocumentRequests.AskAgain(request, items[1], "Too dark to read", now.AddMinutes(5));
        await db.SaveChangesAsync();
        Assert.Equal(now.AddMinutes(20), DocumentRequestSchedule.AskedAgainEmailAt(request));
        db.ChangeTracker.Clear();

        var email = new TestEmailRecorder();
        await Job(db, email).RunAsync(now.AddMinutes(16), askedAgain: true);   // a quarter of an hour after the FIRST: not yet
        Assert.Empty(email.Sent);

        await Job(db, email).RunAsync(now.AddMinutes(21), askedAgain: true);
        var sent = Assert.Single(email.Sent);
        Assert.Contains("please send it again: Page 2 is missing", sent.Html);
        Assert.Contains("please send it again: Too dark to read", sent.Html);

        var row = await db.ClientDocumentRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id);
        Assert.Equal((false, 1, now.AddMinutes(21)), (row.EmailOwed, row.RemindersSent, row.LastEmailedAt));
        Assert.Null(DocumentRequestSchedule.AskedAgainEmailAt(row));

        // Nothing twice: not by the next run, and not by the morning's run the same day.
        await Job(db, email).RunAsync(now.AddMinutes(26), askedAgain: true);
        await Job(db, email).RunAsync(now.AddMinutes(30));
        Assert.Single(email.Sent);
    }

    [Fact]
    public async Task The_asked_again_email_waits_out_what_holds_it_and_is_never_sent_for_what_is_not_owed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var now = new DateTime(2027, 2, 10, 16, 0, 0, DateTimeKind.Utc);
        var email = new TestEmailRecorder();

        // Never asked again: the five-minute run sends nothing, however long ago the last email was.
        var (_, plainId) = await SeedAsync(testDb, "b770", activated: true);
        await RequestAsync(db, plainId, now.AddDays(-30));

        // Paused: the adviser is told to press Send reminder now, and nothing goes by itself.
        var (_, pausedId) = await SeedAsync(testDb, "c770", activated: true);
        var paused = await RequestAsync(db, pausedId, now.AddDays(-1), DocumentRequestItemStatus.Received);
        paused.RemindersPaused = true;
        DocumentRequests.AskAgain(paused, paused.Items.Single(), "Wrong year", now);

        // The client sent it again before the email went: nothing is missing, so nothing is sent.
        var (_, answeredId) = await SeedAsync(testDb, "d770", activated: true);
        var answered = await RequestAsync(db, answeredId, now.AddDays(-1), DocumentRequestItemStatus.Received);
        DocumentRequests.AskAgain(answered, answered.Items.Single(), "Wrong year", now);
        answered.Items.Single().Status = DocumentRequestItemStatus.Received;

        // Another email went to this client a minute ago: the two minutes between emails to one person hold it.
        var (_, recentId) = await SeedAsync(testDb, "e770", activated: true);
        var recent = await RequestAsync(db, recentId, now.AddDays(-1), DocumentRequestItemStatus.Received);
        DocumentRequests.AskAgain(recent, recent.Items.Single(), "Wrong year", now);
        await RequestAsync(db, recentId, now.AddMinutes(15));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Job(db, email).RunAsync(now.AddMinutes(16), askedAgain: true);
        Assert.Empty(email.Sent);

        await Job(db, email).RunAsync(now.AddMinutes(21), askedAgain: true);
        var sent = Assert.Single(email.Sent);
        Assert.Equal("e770.client@example.test", sent.To);

        // Asked more than a day ago and still owed (no address then, say): the morning's run has it, not this one.
        var (_, oldId) = await SeedAsync(testDb, "f770", activated: true);
        var old = await RequestAsync(db, oldId, now.AddDays(-3), DocumentRequestItemStatus.Received);
        DocumentRequests.AskAgain(old, old.Items.Single(), "Wrong year", now.AddHours(-25));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await Job(db, email).RunAsync(now.AddMinutes(26), askedAgain: true);
        Assert.Single(email.Sent);
    }

    [Fact]
    public async Task The_requests_page_says_when_the_asked_again_email_goes_and_nothing_when_none_is_owed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (_, clientId) = await SeedAsync(testDb, "g770", activated: true);
        var request = await RequestAsync(db, clientId, DateTime.UtcNow.AddHours(-2), DocumentRequestItemStatus.Received, DocumentRequestItemStatus.Accepted);
        request.Client = await db.Clients.SingleAsync(c => c.Id == clientId);

        async Task<string> PageAsync() => System.Net.WebUtility.HtmlDecode(Regex.Replace(
            await Accessibility.PortalScreens637Tests.RenderAsync("~/Views/DocumentRequests/Details.cshtml", $"/portal/DocumentRequests/Details/{request.Id}",
                new IPRO.Web.Controllers.DocumentRequestsController.DetailsPage(request, new System.Collections.Generic.List<PortalDocument>(), "America/Toronto"), new()),
            "<[^>]+>|\\s+", " "));

        Assert.DoesNotContain("You asked again", await PageAsync());

        DocumentRequests.AskAgain(request, request.Items.OrderBy(i => i.SortOrder).First(), "Page 2 is missing", DateTime.UtcNow);
        var asked = Regex.Replace(await PageAsync(), " +", " ");
        Assert.Matches("You asked again, so iPro emails Ann at about \\d{1,2}:\\d\\d [AP]M ?, with everything still missing in one email\\. Send reminder now sends it right away\\.", asked);

        // A quarter of an hour gone and the run not there yet: no hour that has already passed is promised.
        request.AskedAgainAt = DateTime.UtcNow.AddMinutes(-16);
        Assert.Contains("You asked again, so iPro emails Ann within a few minutes", Regex.Replace(await PageAsync(), " +", " "));

        request.RemindersPaused = true;
        Assert.DoesNotContain("You asked again", await PageAsync());
    }

    [Fact]
    public void The_asked_again_run_is_registered_and_the_screens_say_when_the_email_goes()
    {
        var root = Path.Combine(Accessibility.PublicSitePages.RepoRoot(), "src");
        var program = File.ReadAllText(Path.Combine(root, "IPRO.Web", "Program.cs"));
        Assert.Contains("(\"document-request-asked-again\", job => job.RunAskedAgainAsync(), \"3-58/5 * * * *\")", program);

        var repair = File.ReadAllText(Path.Combine(root, "IPRO.DataAccess", "StartupSchemaRepair.cs"));
        Assert.Contains("EnsureTableColumnAsync(db, \"ClientDocumentRequests\", \"AskedAgainAt\"", repair);

        var controller = File.ReadAllText(Path.Combine(root, "IPRO.Web", "Controllers", "DocumentRequestsController.cs"));
        Assert.DoesNotContain("the next morning", controller);
        Assert.Contains("iPro emails the client in about {DocumentRequestSchedule.AskedAgainEmailAfterMinutes} minutes", controller);

        var page = File.ReadAllText(Path.Combine(root, "IPRO.Web", "Views", "DocumentRequests", "Details.cshtml"));
        Assert.Contains("DocumentRequestSchedule.AskedAgainEmailAt(request) is { } askedAgainEmailAt", page);

        // 796: the way in to the AI's pages is on My Website itself, beside Manage Pages.
        var website = File.ReadAllText(Path.Combine(root, "IPRO.Web", "Views", "Website", "Index.cshtml"));
        Assert.Contains("<a href=\"/portal/FirstPages\" class=\"btn btn-outline-primary\">", website);
    }
}
