using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Plan = IPRO.IntegrationTests.PortalBatch598Tests.Plan;

namespace IPRO.IntegrationTests;

// TODO 660 (decision 69): an adviser asks a client for documents as a checklist; the client signs in to the portal and
// uploads each one, or says they don't have it; iPro reminds them until everything is in.
public partial class DocumentRequests660Tests
{
    private static readonly DateTime Today = new(2027, 2, 10);

    [Theory]
    // days since the last email, reminders sent, due date (days from today), due reminder already sent -> expected
    [InlineData(2, 0, null, false, null)]
    [InlineData(3, 0, null, false, DocumentReminder.Regular)]
    [InlineData(6, 1, null, false, null)]
    [InlineData(7, 1, null, false, DocumentReminder.Regular)]
    [InlineData(40, 4, null, false, null)]                      // four at most
    [InlineData(0, 0, 1, false, null)]                          // one email a day at most
    [InlineData(1, 0, 1, false, DocumentReminder.BeforeDue)]
    [InlineData(1, 4, 1, false, DocumentReminder.BeforeDue)]    // beside the four
    [InlineData(1, 0, 1, true, null)]                           // once
    [InlineData(1, 0, 2, false, null)]
    [InlineData(null, 0, null, false, DocumentReminder.Regular)]  // asked again, or the first email did not go
    public void When_a_reminder_is_due(int? lastDaysAgo, int sent, int? dueInDays, bool dueSent, DocumentReminder? expected)
    {
        var request = new ClientDocumentRequest
        {
            RemindersSent = sent, DueDate = dueInDays is { } d ? Today.AddDays(d) : null, DueReminderSentAt = dueSent ? Today : null
        };
        DateTime? last = lastDaysAgo is { } ago ? Today.AddDays(-ago) : null;
        Assert.Equal(expected, DocumentRequestSchedule.Due(request, Today, last));
        request.EmailOwed = true;   // asked again: the next run, but never a second email the same day
        if (lastDaysAgo is > 0 && sent < DocumentRequestSchedule.MaxReminders) Assert.NotNull(DocumentRequestSchedule.Due(request, Today, last));
        if (lastDaysAgo == 0) Assert.Null(DocumentRequestSchedule.Due(request, Today, last));
        request.RemindersPaused = true;
        Assert.Null(DocumentRequestSchedule.Due(request, Today, last));
    }

    [Fact]
    public void Ready_lists_fit_the_limits_ask_for_no_social_insurance_number_and_follow_the_profession()
    {
        Assert.Equal(DocumentRequestLists.All.Count, DocumentRequestLists.All.Select(l => l.Key).Distinct().Count());
        foreach (var list in DocumentRequestLists.All)
        {
            Assert.Equal(list.Items, DocumentRequestLists.ParseItems(string.Join("\r\n", list.Items)));
            Assert.InRange(list.Items.Length, 1, ClientDocumentRequest.MaxItems);
            Assert.DoesNotContain(list.Items, i => i.Contains("social insurance", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(i, @"\bSIN\b"));
        }
        Assert.Contains(DocumentRequestLists.For("Accountants"), l => l.Key == "personal-tax");
        Assert.DoesNotContain(DocumentRequestLists.For("Accountants"), l => l.Profession == DocumentRequestLists.Mortgage);
        Assert.Contains(DocumentRequestLists.For("Mortgage"), l => l.Key == "mortgage-employed");
        Assert.Contains(DocumentRequestLists.For("Insurance / Financial"), l => l.Key == "annual-review");
        Assert.Equal(DocumentRequestLists.All.Count, DocumentRequestLists.For("Generic").Count);
    }

    [Fact]
    public async Task A_request_goes_from_the_adviser_to_the_client_and_back_until_it_is_completed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(testDb, "a660");
        var email = new TestEmailRecorder();

        // Sent: one email, with the list, and the invitation in it (this client never used the portal).
        var adviser = Adviser(db, email, agentId);
        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(await adviser.Create(new DocumentRequestsController.CreateForm
        {
            ClientId = clientId, Title = "Personal tax return", ItemsText = "T4 slips\n\n Receipts <b> \nT4 slips\nNotice of assessment", Note = "Thank you", SaveAs = "My list"
        })).ActionName);
        var first = Assert.Single(email.Sent);
        Assert.Equal("Lee Advisory needs 3 documents from you", first.Subject);
        Assert.Contains("&bull; T4 slips<br>&bull; Receipts &lt;b&gt;<br>&bull; Notice of assessment", first.Html);
        Assert.Contains("/ClientPortalAccount/Activate?token=", first.Html);
        db.ChangeTracker.Clear();
        var token = Uri.UnescapeDataString(Regex.Match(first.Html, "token=([^\"]+)").Groups[1].Value);
        Assert.Equal(AccountLinkTokens.Hash(token), (await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId)).PortalInviteToken);
        Assert.Equal("T4 slips\nReceipts <b>\nNotice of assessment", (await db.DocumentRequestTemplates.AsNoTracking().SingleAsync()).ItemsText);

        // A second request within two minutes is refused and nothing is saved.
        Assert.IsType<ViewResult>(await Adviser(db, email, agentId).Create(new DocumentRequestsController.CreateForm { ClientId = clientId, Title = "More", ItemsText = "One" }));
        Assert.Single(email.Sent);
        Assert.Equal(1, await db.ClientDocumentRequests.CountAsync());

        // The client uploads one, does not have another.
        var items = await db.ClientDocumentRequestItems.AsNoTracking().OrderBy(i => i.SortOrder).Select(i => i.Id).ToListAsync();
        var blob = new BuilderImport571Tests.MemoryBlob();
        await ClientDocuments(db, blob, email, clientId, agentId).Upload(TextFile("t4.txt"), items[0]);
        await ClientDocuments(db, blob, email, clientId, agentId).NotAvailable(items[1], "Nothing this year");
        db.ChangeTracker.Clear();
        Assert.Equal(1, await DocumentRequests.WaitingForClientAsync(db, clientId));
        var file = await db.PortalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal((items[0], true), (file.DocumentRequestItemId, file.UploadedByClient));

        // Asked again with a reason; the file is deleted and sent again; then everything is accepted.
        await Adviser(db, email, agentId).AskAgain(items[0], "Page 2 is missing");
        db.ChangeTracker.Clear();
        var asked = await db.ClientDocumentRequestItems.AsNoTracking().SingleAsync(i => i.Id == items[0]);
        Assert.Equal((DocumentRequestItemStatus.Waiting, "Page 2 is missing"), (asked.Status, asked.AskedAgainReason));
        var owed = await db.ClientDocumentRequests.AsNoTracking().SingleAsync();
        Assert.True(owed.EmailOwed);
        Assert.NotNull(owed.LastEmailedAt);

        // Asking again does not lift the two minutes between emails to one client; after them the email goes, once owed.
        var mailsBefore = email.Sent.Count;
        var pressed = Adviser(db, email, agentId);
        await pressed.Remind(owed.Id);
        Assert.Equal(DocumentRequestsController.TooSoon, pressed.TempData["Error"]);
        Assert.Equal(mailsBefore, email.Sent.Count);
        await db.ClientDocumentRequests.ExecuteUpdateAsync(s => s.SetProperty(r => r.LastEmailedAt, (DateTime?)DateTime.UtcNow.AddMinutes(-3)));
        db.ChangeTracker.Clear();
        await Adviser(db, email, agentId).Remind(owed.Id);
        Assert.Contains("please send it again: Page 2 is missing", email.Sent[^1].Html);
        db.ChangeTracker.Clear();
        Assert.False((await db.ClientDocumentRequests.AsNoTracking().SingleAsync()).EmailOwed);
        await ClientDocuments(db, blob, email, clientId, agentId).Upload(TextFile("t4-again.txt"), items[0]);
        await ClientDocuments(db, blob, email, clientId, agentId).Upload(TextFile("noa.txt"), items[2]);
        db.ChangeTracker.Clear();
        var noa = await db.PortalDocuments.AsNoTracking().SingleAsync(d => d.DocumentRequestItemId == items[2]);
        await ClientDocuments(db, blob, email, clientId, agentId).Delete(noa.Id);
        db.ChangeTracker.Clear();
        Assert.Equal(DocumentRequestItemStatus.Waiting, (await db.ClientDocumentRequestItems.AsNoTracking().SingleAsync(i => i.Id == items[2])).Status);
        await Adviser(db, email, agentId).Accept(items[0]);
        await Adviser(db, email, agentId).Accept(items[2]);   // handed over in person
        db.ChangeTracker.Clear();
        var done = await db.ClientDocumentRequests.AsNoTracking().SingleAsync();
        Assert.Equal(DocumentRequestStatus.Completed, done.Status);
        Assert.NotNull(done.CompletedAt);

        // What the adviser accepted stays: the client can neither delete it nor add to it.
        var kept = await db.PortalDocuments.AsNoTracking().Where(d => d.DocumentRequestItemId == items[0]).Select(d => d.Id).ToListAsync();
        var refused = ClientDocuments(db, blob, email, clientId, agentId);
        await refused.Delete(kept[0]);
        Assert.Contains("has accepted it", (string)refused.TempData["Error"]!);
        await ClientDocuments(db, blob, email, clientId, agentId).Upload(TextFile("late.txt"), items[0]);
        db.ChangeTracker.Clear();
        Assert.Equal(kept.Count, await db.PortalDocuments.CountAsync(d => d.DocumentRequestItemId == items[0]));
    }

    [Fact]
    public async Task Another_adviser_and_another_client_reach_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(testDb, "b660");
        var (otherAgentId, otherClientId) = await SeedAsync(testDb, "c660");
        var request = await RequestAsync(db, clientId, DateTime.UtcNow.AddDays(-1));
        var itemId = request.Items.First().Id;
        db.ChangeTracker.Clear();
        var email = new TestEmailRecorder();

        var other = Adviser(db, email, otherAgentId);
        Assert.IsType<NotFoundResult>(await other.Details(request.Id));
        Assert.IsType<NotFoundResult>(await other.Accept(itemId));
        Assert.IsType<NotFoundResult>(await other.AskAgain(itemId, "x"));
        Assert.IsType<NotFoundResult>(await other.Remind(request.Id));
        Assert.IsType<NotFoundResult>(await other.Pause(request.Id, true));
        Assert.IsType<NotFoundResult>(await other.Close(request.Id));
        Assert.IsType<NotFoundResult>(await other.Create(clientId));
        db.DocumentRequestTemplates.Add(new DocumentRequestTemplate { AgentUserId = agentId, Name = "Private list", ItemsText = "Private item" });
        await db.SaveChangesAsync();
        var listId = await db.DocumentRequestTemplates.Select(t => t.Id).SingleAsync();
        var blank = Assert.IsType<DocumentRequestsController.CreatePage>(Assert.IsType<ViewResult>(await other.Create(otherClientId, own: listId)).Model);
        Assert.Null(blank.Form.ItemsText);
        Assert.Empty(blank.OwnLists);
        await other.DeleteList(listId, otherClientId);
        Assert.Equal(1, await db.DocumentRequestTemplates.CountAsync());
        await ClientDocuments(db, new BuilderImport571Tests.MemoryBlob(), email, otherClientId, otherAgentId).Upload(TextFile("x.txt"), itemId);
        await ClientDocuments(db, new BuilderImport571Tests.MemoryBlob(), email, otherClientId, otherAgentId).NotAvailable(itemId, null);

        // And a plan without the client portal opens nothing.
        Assert.Equal("Billing", Assert.IsType<RedirectToActionResult>(await Adviser(db, email, agentId, portal: false).Details(request.Id)).ControllerName);
        db.ChangeTracker.Clear();
        Assert.Equal(0, await db.PortalDocuments.CountAsync());
        Assert.Equal(DocumentRequestItemStatus.Waiting, (await db.ClientDocumentRequestItems.AsNoTracking().SingleAsync(i => i.Id == itemId)).Status);
        Assert.Equal(DocumentRequestStatus.Open, (await db.ClientDocumentRequests.AsNoTracking().SingleAsync()).Status);
        Assert.Empty(email.Sent);
    }

    [Fact]
    public async Task The_morning_job_reminds_lists_only_what_is_missing_and_after_the_fourth_asks_the_adviser_to_phone()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (_, clientId) = await SeedAsync(testDb, "d660", activated: true);
        var start = new DateTime(2027, 2, 1, 14, 15, 0, DateTimeKind.Utc);
        var request = await RequestAsync(db, clientId, start, DocumentRequestItemStatus.Received, DocumentRequestItemStatus.Waiting);
        var email = new TestEmailRecorder();

        for (var day = 1; day <= 40; day++)
        {
            await Job(db, email).RunAsync(start.AddDays(day));
            await Job(db, email).RunAsync(start.AddDays(day));   // Trigger now, the same morning
        }
        Assert.Equal(4, email.Sent.Count);
        Assert.All(email.Sent, sent =>
        {
            Assert.Equal("Reminder: Lee Advisory is waiting for 1 document from you", sent.Subject);
            Assert.Contains("&bull; Item 2", sent.Html);
            Assert.DoesNotContain("Item 1", sent.Html);
            Assert.Contains("/ClientPortalAccount/Login", sent.Html);
        });
        db.ChangeTracker.Clear();
        var followUp = await db.ClientFollowUps.AsNoTracking().SingleAsync();
        Assert.Equal(("Phone about missing documents: Papers", "Still missing after the last reminder: Item 2"), (followUp.Title, followUp.Notes));
        Assert.Equal(new DateTime(2027, 2, 28), followUp.DueAt);   // reminders on Feb 4, 11, 18 and 25, then three days
        Assert.Equal(4, (await db.ClientDocumentRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id)).RemindersSent);
    }

    [Fact]
    public async Task The_job_leaves_alone_what_it_should_and_gives_back_a_send_that_failed_for_now()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var now = new DateTime(2027, 2, 10, 14, 15, 0, DateTimeKind.Utc);
        var (agentId, clientId) = await SeedAsync(testDb, "e660", activated: true);
        var request = await RequestAsync(db, clientId, now.AddDays(-3));
        // Revoked: no password and no invitation. Not invited back by a reminder.
        var (_, revokedId) = await SeedAsync(testDb, "f660");
        await RequestAsync(db, revokedId, now.AddDays(-3));
        db.ChangeTracker.Clear();

        var email = new TestEmailRecorder();
        await Job(db, email, portal: false).RunAsync(now);
        await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, false));
        await Job(db, email).RunAsync(now);
        Assert.Empty(email.Sent);
        await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, true));

        await Job(db, new TestEmailRecorder { Answer = EmailSendResult.FailedTransient("busy") }).RunAsync(now);
        var row = await db.ClientDocumentRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id);
        Assert.Equal((0, now.AddDays(-3), false), (row.RemindersSent, row.LastEmailedAt, row.RemindersPaused));

        await Job(db, new TestEmailRecorder { Answer = EmailSendResult.Failed("no such address") }).RunAsync(now);
        row = await db.ClientDocumentRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id);
        Assert.Equal((true, "no such address"), (row.RemindersPaused, row.EmailError));
        await Job(db, email).RunAsync(now.AddDays(30));
        Assert.Empty(email.Sent);
    }

    [Fact]
    public async Task A_deleted_client_comes_back_with_their_requests_and_the_files_that_answer_them()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(testDb, "g660", activated: true);
        var request = await RequestAsync(db, clientId, DateTime.UtcNow, DocumentRequestItemStatus.Waiting, DocumentRequestItemStatus.Received);
        var answered = request.Items.Single(i => i.Status == DocumentRequestItemStatus.Received);
        db.PortalDocuments.AddRange(
            new PortalDocument { ClientId = clientId, FileName = "answer.txt", BlobUrl = "https://x/a", UploadedByClient = true, DocumentRequestItemId = answered.Id },
            new PortalDocument { ClientId = clientId, FileName = "other.txt", BlobUrl = "https://x/b", UploadedByClient = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var item = (await ClientRecycleBin.DeleteToBinAsync(db, clientId))!;
        db.ChangeTracker.Clear();
        Assert.Equal((0, 0), (await db.ClientDocumentRequests.CountAsync(), await db.ClientDocumentRequestItems.CountAsync()));
        var restored = await ClientRecycleBin.RestoreAsync(db, item.Id, agentId);
        db.ChangeTracker.Clear();

        var back = await db.ClientDocumentRequests.AsNoTracking().Include(r => r.Items).SingleAsync();
        Assert.Equal(restored, back.ClientId);
        Assert.Equal(2, back.Items.Count);
        var files = await db.PortalDocuments.AsNoTracking().ToDictionaryAsync(d => d.FileName, d => d.DocumentRequestItemId);
        Assert.Equal(back.Items.Single(i => i.Status == DocumentRequestItemStatus.Received).Id, files["answer.txt"]);
        Assert.Null(files["other.txt"]);
    }

    // 768: the portal colour replaces .bg-primary whole, so a faded badge hid the letters on it. 769: the owner could not
    // find the way into a request, nor see that a file waited for him.
    [Fact]
    public async Task The_clients_page_shows_the_initials_and_a_button_into_each_request_with_what_waits_for_the_adviser()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (_, clientId) = await SeedAsync(testDb, "h660", activated: true);
        var waits = await RequestAsync(db, clientId, DateTime.UtcNow, DocumentRequestItemStatus.Waiting, DocumentRequestItemStatus.Received, DocumentRequestItemStatus.Received);
        var quiet = await RequestAsync(db, clientId, DateTime.UtcNow, DocumentRequestItemStatus.Waiting, DocumentRequestItemStatus.Accepted);
        var closed = await RequestAsync(db, clientId, DateTime.UtcNow, DocumentRequestItemStatus.Received);
        closed.Status = DocumentRequestStatus.Closed;
        Assert.Equal((2, 0, 0), (DocumentRequestsController.ToCheck(waits), DocumentRequestsController.ToCheck(quiet), DocumentRequestsController.ToCheck(closed)));

        var client = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
        var html = await Accessibility.PortalScreens637Tests.RenderAsync("~/Views/Clients/Details.cshtml", $"/portal/Clients/Details/{clientId}", client,
            new() { ["DocumentRequests"] = new System.Collections.Generic.List<ClientDocumentRequest> { waits, quiet, closed } });

        Assert.Matches("bg-primary-subtle[^>]*>\\s*<span class=\"fw-bold text-primary-emphasis fs-3\">AC</span>", html);
        foreach (var request in new[] { waits, quiet, closed })
            Assert.Contains($"href=\"/portal/DocumentRequests/Details/{request.Id}\" aria-label=\"Open request: Papers\">Open</a>", html);
        Assert.Contains(">2 to check</span>", html);
        Assert.Single(Regex.Matches(html, "to check</span>"));
        Assert.Contains("2 of 3 answered", html);

        var faded = Directory.EnumerateFiles(Path.Combine(Accessibility.PublicSitePages.RepoRoot(), "src", "IPRO.Web", "Views"), "*.cshtml", SearchOption.AllDirectories)
            .Where(f => Regex.IsMatch(File.ReadAllText(f), "bg-(primary|success|danger|warning|info) bg-opacity-")).Select(Path.GetFileName);
        Assert.Empty(faded);
    }

    // ---- set-up ------------------------------------------------------------------------------------

    private static async Task<(int AgentId, int ClientId)> SeedAsync(TestDatabase testDb, string name, bool activated = false)
    {
        var agentId = await Lock583.SeedAgentAsync(testDb, name, $"{name}@example.test");
        await using var db = testDb.CreateContext();
        var client = new Client
        {
            AgentUserId = agentId, FirstName = "Ann", LastName = "Client", Email = $"{name}.client@example.test",
            PortalActivatedAt = activated ? DateTime.UtcNow.AddDays(-30) : null
        };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return (agentId, client.Id);
    }

    private static async Task<ClientDocumentRequest> RequestAsync(IPRODbContext db, int clientId, DateTime emailedAt, params DocumentRequestItemStatus[] items)
    {
        if (items.Length == 0) items = new[] { DocumentRequestItemStatus.Waiting };
        var request = new ClientDocumentRequest
        {
            ClientId = clientId, Title = "Papers", CreatedAt = emailedAt, LastEmailedAt = emailedAt,
            Items = items.Select((status, i) => new ClientDocumentRequestItem { Name = $"Item {i + 1}", SortOrder = i, Status = status }).ToList()
        };
        db.ClientDocumentRequests.Add(request);
        await db.SaveChangesAsync();
        return request;
    }

    private static DocumentRequestReminderJob Job(IPRODbContext db, IEmailService email, bool portal = true) =>
        new(db, new Plan(portal), email, PortalBatch598Tests.Config(), NullLogger<DocumentRequestReminderJob>.Instance);

    private static DocumentRequestsController Adviser(IPRODbContext db, IEmailService email, int agentId, bool portal = true)
    {
        var controller = PortalBatch598Tests.AsClient(new DocumentRequestsController(db, email, new Plan(portal), PortalBatch598Tests.Config(),
            new BuilderImport571Tests.MemoryBlob(), NullLogger<DocumentRequestsController>.Instance), agentId, agentId);
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"));
        return controller;
    }

    private static ClientPortalDocumentsController ClientDocuments(IPRODbContext db, BuilderImport571Tests.MemoryBlob blob, IEmailService email, int clientId, int agentId)
    {
        db.ChangeTracker.Clear();
        // The adviser's hourly notices are another test's subject: their mail goes to a recorder of its own.
        return PortalBatch598Tests.AsClient(new ClientPortalDocumentsController(db, blob, new Plan(portal: true), new TestEmailRecorder(),
            PortalBatch598Tests.Config(), NullLogger<ClientPortalDocumentsController>.Instance), clientId, agentId);
    }

    private static IFormFile TextFile(string name)
    {
        var bytes = Encoding.UTF8.GetBytes("a document");
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name);
    }
}
