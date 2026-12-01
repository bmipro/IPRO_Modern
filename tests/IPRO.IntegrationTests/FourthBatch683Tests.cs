using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: eight more confirmed Medium findings.
//   W02-03  on a plan without the client portal the adviser could not end a client's access or remove what was shared
//   W11-02  a client's portal session outlived Revoke and a new invitation
//   W02-09  two overlapping Deletes put a client in the bin twice; one copy's purge deleted the restored client's files
//   W03-02  a portal message had no length and a client no hourly count
//   W03-04  a poll could be sent twice, sent again after it was sent, or sent with no questions
//   A01-02  SuperAdmin's Edit switched an adviser off without cancelling their billing
//   A01-03  an admin account was saved whole, so a save could undo a password reset or a deactivation
//   ACC-2   the team sign-in link could be sent without limit
public class FourthBatch683Tests
{
    // ---------------------------------------------------------------- W02-03

    [Fact]
    public async Task On_a_plan_without_the_portal_the_adviser_can_still_end_access_and_fetch_or_delete_what_is_shared()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0203", "w0203@example.test");
        var otherAgentId = await Lock583.SeedAgentAsync(testDb, "w0203-other", "w0203-other@example.test");
        var clientId = await Lock583.SeedClientAsync(testDb, agentId, "reader-w0203@example.test", "Portal-Pass-1");
        await using var db = testDb.CreateContext();
        var blob = new BuilderImport571Tests.MemoryBlob();
        const string kept = "https://blob.example.test/portal-documents/kept.pdf";
        const string gone = "https://blob.example.test/portal-documents/gone.pdf";
        blob.Files[kept] = new byte[] { 1, 2, 3 };
        blob.Files[gone] = new byte[] { 4 };
        var keptDoc = new PortalDocument { ClientId = clientId, FileName = "kept.pdf", BlobUrl = kept, ContentType = "application/pdf", FileSizeBytes = 3 };
        var goneDoc = new PortalDocument { ClientId = clientId, FileName = "gone.pdf", BlobUrl = gone, ContentType = "application/pdf", FileSizeBytes = 1 };
        db.PortalDocuments.AddRange(keptDoc, goneDoc);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var noPortal = new PortalBatch598Tests.Plan(portal: false);

        // Fetching and deleting what is already shared, and ending the access: all three were refused with the upgrade message.
        Assert.IsType<FileStreamResult>(await Clients(db, agentId, noPortal, blob).DownloadPortalDocument(keptDoc.Id));

        var deleting = Clients(db, agentId, noPortal, blob);
        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(await deleting.DeletePortalDocument(goneDoc.Id)).ActionName);
        Assert.Equal("Document deleted.", deleting.TempData["Success"]);
        Assert.Contains(gone, blob.Deleted);
        Assert.False(await db.PortalDocuments.AsNoTracking().AnyAsync(d => d.Id == goneDoc.Id));

        // Another adviser cannot do any of it to this client.
        Assert.IsType<NotFoundResult>(await Clients(db, otherAgentId, noPortal, blob).RevokePortal(clientId));
        Assert.IsType<NotFoundResult>(await Clients(db, otherAgentId, noPortal, blob).DownloadPortalDocument(keptDoc.Id));
        Assert.NotNull(await db.Clients.AsNoTracking().Where(c => c.Id == clientId).Select(c => c.PortalPasswordHash).SingleAsync());

        var revoking = Clients(db, agentId, noPortal, blob);
        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(await revoking.RevokePortal(clientId)).ActionName);
        Assert.Equal("Portal access revoked.", revoking.TempData["Success"]);
        var after = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
        Assert.Null(after.PortalPasswordHash);
        Assert.Null(after.PortalActivatedAt);

        // Adding to the portal still needs the plan.
        var adding = Clients(db, agentId, noPortal, blob);
        var bytes = new byte[] { 37, 80, 68, 70 };
        var upload = await adding.UploadPortalDocument(clientId, new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "new.pdf"));
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(upload).ActionName);
        Assert.Equal(1, await db.PortalDocuments.AsNoTracking().CountAsync(d => d.ClientId == clientId));

        // The client's page offers Revoke on a plan without the portal.
        var view = Read(@"src\IPRO.Web\Views\Clients\Details.cshtml");
        var from = view.IndexOf("@if (portalAccess?.IsIncluded != true)", StringComparison.Ordinal);
        var to = view.IndexOf("else if (Model.PortalActivatedAt.HasValue)", StringComparison.Ordinal);
        Assert.True(from > 0 && to > from);
        Assert.Contains("asp-action=\"RevokePortal\"", view[from..to]);
    }

    // ---------------------------------------------------------------- W11-02

    [Fact]
    public async Task A_client_session_made_before_a_new_invitation_ends_and_stays_ended_when_the_client_activates_again()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w1102", "w1102@example.test");
        int clientId;
        await using (var seed = testDb.CreateContext())
        {
            var client = new Client { AgentUserId = agentId, FirstName = "Kim", LastName = "Reader", Email = "reader-w1102@example.test" };
            seed.Clients.Add(client);
            await seed.SaveChangesAsync();
            clientId = client.Id;
        }

        var before = await ActivateAsync(testDb, clientId, "Same-Pass-1102");
        await using var db = testDb.CreateContext();
        var hash = await db.Clients.AsNoTracking().Where(c => c.Id == clientId).Select(c => c.PortalPasswordHash).SingleAsync();
        Assert.Equal(TwoStepGate.Fingerprint(hash), before.FindFirstValue(ClientPortalCookieRevalidator.PasswordClaimType));
        Assert.Equal(ClientPortalCookieRevalidator.Verdict.Ok, await VerdictAsync(db, before));

        // The adviser sends a new invitation (the way to reset a client's password): the session ends...
        await db.Clients.Where(c => c.Id == clientId).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.PortalPasswordHash, (string?)null)
            .SetProperty(c => c.PortalActivatedAt, (DateTime?)null));
        Assert.Equal(ClientPortalCookieRevalidator.Verdict.Reject, await VerdictAsync(db, before));

        // ...and stays ended once the client has activated again, even with the same password. It came back before.
        var afterwards = await ActivateAsync(testDb, clientId, "Same-Pass-1102");
        Assert.Equal(ClientPortalCookieRevalidator.Verdict.Reject, await VerdictAsync(db, before));
        Assert.Equal(ClientPortalCookieRevalidator.Verdict.Ok, await VerdictAsync(db, afterwards));

        // A session from before sessions carried the password signs in once more.
        Assert.Equal(ClientPortalCookieRevalidator.Verdict.Reject, await ClientPortalCookieRevalidator.EvaluateAsync(db,
            clientId.ToString(), agentId.ToString(), "reader-w1102@example.test", null));
    }

    // ---------------------------------------------------------------- W02-09

    [Fact]
    public async Task Two_overlapping_Deletes_put_the_client_in_the_bin_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0209", "w0209@example.test");
        var clientId = await Lock583.SeedClientAsync(testDb, agentId, "twice-w0209@example.test", "Portal-Pass-1");
        await using var holder = testDb.CreateContext();
        await using var one = testDb.CreateContext();
        await using var two = testDb.CreateContext();

        Task<ClientRecycleBinItem?> first, second;
        // The client's row is held for a moment, so both Deletes are under way before either can finish.
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync("UPDATE `Clients` SET `FirstName` = `FirstName` WHERE `Id` = {0}", clientId);
            first = Task.Run(() => ClientRecycleBin.DeleteToBinAsync(one, clientId));
            second = Task.Run(() => ClientRecycleBin.DeleteToBinAsync(two, clientId));
            await Task.Delay(1500);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            await held.CommitAsync();
        }
        var items = await Task.WhenAll(first, second);

        Assert.Single(items, i => i != null);
        await using var db = testDb.CreateContext();
        Assert.Equal(1, await db.ClientRecycleBinItems.AsNoTracking().CountAsync(i => i.OriginalClientId == clientId));
        Assert.False(await db.Clients.AsNoTracking().AnyAsync(c => c.Id == clientId));

        // A press after the client is gone adds nothing and raises nothing.
        Assert.Null(await ClientRecycleBin.DeleteToBinAsync(db, clientId));
        Assert.Equal(1, await db.ClientRecycleBinItems.AsNoTracking().CountAsync(i => i.OriginalClientId == clientId));
    }

    [Fact]
    public async Task The_nightly_purge_keeps_a_file_that_a_live_document_still_uses()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0209p", "w0209p@example.test");
        var restoredId = await Lock583.SeedClientAsync(testDb, agentId, "restored-w0209@example.test", "Portal-Pass-1");
        await using var db = testDb.CreateContext();
        var blob = new BuilderImport571Tests.MemoryBlob();
        const string inUse = "https://blob.example.test/portal-documents/in-use.pdf";
        const string unused = "https://blob.example.test/portal-documents/unused.pdf";
        blob.Files[inUse] = new byte[] { 1 };
        blob.Files[unused] = new byte[] { 2 };
        // The restored client's document, and the second copy of the same deletion whose 30 days are over.
        db.PortalDocuments.Add(new PortalDocument { ClientId = restoredId, FileName = "in-use.pdf", BlobUrl = inUse, ContentType = "application/pdf", FileSizeBytes = 1 });
        db.ClientRecycleBinItems.Add(new ClientRecycleBinItem
        {
            AgentUserId = agentId, OriginalClientId = restoredId + 1000, DisplayName = "Second Copy", Email = "restored-w0209@example.test",
            DeletedAt = DateTime.UtcNow.AddDays(-31), PurgeAfter = DateTime.UtcNow.AddDays(-1),
            PayloadJson = "{}", BlobUrlsJson = JsonSerializer.Serialize(new[] { inUse, unused })
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await new ClientRecycleBinPurgeJob(db, blob, NullLogger<ClientRecycleBinPurgeJob>.Instance).RunAsync();

        Assert.Equal(new[] { unused }, blob.Deleted);
        Assert.True(blob.Files.ContainsKey(inUse));
        Assert.False(await db.ClientRecycleBinItems.AsNoTracking().AnyAsync());
    }

    // 683 (audit 2026-11-26, D01-10): the purge asked about each file of a bin item on its own, twenty queries a
    // file. It asks once for all of an item's files. Same answers: the files something still uses are kept, the
    // others are deleted, in the order they are listed; an empty entry in the list is not sent to storage as a
    // file to delete (it was, before).
    [Fact]
    public async Task The_nightly_purge_asks_once_about_all_of_an_items_files()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d0110p", "d0110p@example.test");
        var liveClientId = await Lock583.SeedClientAsync(testDb, agentId, "live-d0110@example.test", "Portal-Pass-1");
        await using var db = testDb.CreateContext();
        var blob = new BuilderImport571Tests.MemoryBlob();
        const string storage = "https://blob.example.test/portal-documents/";
        const string inUseByADocument = storage + "d0110-in-use.pdf";
        const string inUseInALetter = storage + "d0110-in-a-letter.png";
        var unused = Enumerable.Range(1, 40).Select(i => $"{storage}d0110-unused-{i}.pdf").ToList();
        foreach (var url in unused.Append(inUseByADocument).Append(inUseInALetter)) blob.Files[url] = new byte[] { 1 };
        db.PortalDocuments.Add(new PortalDocument { ClientId = liveClientId, FileName = "in-use.pdf", BlobUrl = inUseByADocument, ContentType = "application/pdf", FileSizeBytes = 1 });
        db.Add(new NewsLetter { AgentUserId = agentId, Subject = "Kept", HtmlBody = $"<p>Hello</p><img src=\"{inUseInALetter}\" alt=\"\">" });
        // The list as a bin item holds it: the two in-use files among the others, an empty entry and a blank one.
        var listed = unused.Take(20).Append(inUseByADocument).Append(string.Empty).Concat(unused.Skip(20)).Append(inUseInALetter).Append("  ").ToList();
        db.ClientRecycleBinItems.Add(new ClientRecycleBinItem
        {
            AgentUserId = agentId, OriginalClientId = liveClientId + 1000, DisplayName = "Many Files", Email = "many-d0110@example.test",
            DeletedAt = DateTime.UtcNow.AddDays(-31), PurgeAfter = DateTime.UtcNow.AddDays(-1),
            PayloadJson = "{}", BlobUrlsJson = JsonSerializer.Serialize(listed)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var statements = await SessionStatements683.CountAsync(db,
            () => new ClientRecycleBinPurgeJob(db, blob, NullLogger<ClientRecycleBinPurgeJob>.Instance).RunAsync());

        Assert.Equal(unused, blob.Deleted);
        Assert.True(blob.Files.ContainsKey(inUseByADocument));
        Assert.True(blob.Files.ContainsKey(inUseInALetter));
        Assert.Equal(2, blob.Files.Count);
        Assert.False(await db.ClientRecycleBinItems.AsNoTracking().AnyAsync());
        // Forty-two files asked about one at a time were more than 800 queries; together they are about forty.
        Assert.True(statements < 42 * 5, $"purging one bin item with 42 files took {statements} statements");
    }

    // 683 (D01-10): the bin row is gone by the time the files are asked about. If the question itself fails,
    // every file of the item is kept and the log names them all in one Warning line: the only record left of them.
    [Fact]
    public async Task A_purge_whose_question_about_the_files_fails_keeps_them_and_names_them_in_the_log()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d0110f", "d0110f@example.test");
        await using var db = testDb.CreateContext();
        var blob = new BuilderImport571Tests.MemoryBlob();
        const string first = "https://blob.example.test/portal-documents/d0110-unasked-1.pdf";
        const string second = "https://blob.example.test/portal-documents/d0110-unasked-2.pdf";
        blob.Files[first] = new byte[] { 1 };
        blob.Files[second] = new byte[] { 2 };
        db.ClientRecycleBinItems.Add(new ClientRecycleBinItem
        {
            AgentUserId = agentId, OriginalClientId = 4242, DisplayName = "Not Asked", Email = "unasked-d0110@example.test",
            DeletedAt = DateTime.UtcNow.AddDays(-31), PurgeAfter = DateTime.UtcNow.AddDays(-1),
            PayloadJson = "{}", BlobUrlsJson = JsonSerializer.Serialize(new[] { first, second })
        });
        await db.SaveChangesAsync();
        var itemId = await db.ClientRecycleBinItems.AsNoTracking().Select(i => i.Id).SingleAsync();
        db.ChangeTracker.Clear();
        await BrokenFileCheck683.BreakAsync(testDb);
        var log = new RecordingLogger();

        await new ClientRecycleBinPurgeJob(db, blob, log.For<ClientRecycleBinPurgeJob>()).RunAsync();

        Assert.Empty(blob.Deleted);
        Assert.True(blob.Files.ContainsKey(first));
        Assert.True(blob.Files.ContainsKey(second));
        Assert.False(await db.ClientRecycleBinItems.AsNoTracking().AnyAsync());   // the 30 days are over all the same
        var warning = Assert.Single(log.Lines, l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.Equal($"Recycle bin purge: item {itemId}: the files could not be checked and were LEFT in storage: {first} {second}", warning.Text);
        Assert.DoesNotContain(log.Lines, l => l.Level == Microsoft.Extensions.Logging.LogLevel.Error);
    }

    // ---------------------------------------------------------------- W03-02

    [Fact]
    public async Task A_portal_message_has_a_length_and_a_client_an_hourly_count()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0302", "w0302@example.test");
        var clientId = await Lock583.SeedClientAsync(testDb, agentId, "writer-w0302@example.test", "Portal-Pass-1");
        await using var db = testDb.CreateContext();
        ClientPortalMessagesController AsTheClient() => PortalBatch598Tests.AsClient(
            new ClientPortalMessagesController(db, new PortalBatch598Tests.Plan(portal: true), new PortalBatch598Tests.RecordingEmail(), PortalBatch598Tests.Config(),
                NullLogger<ClientPortalMessagesController>.Instance), clientId, agentId);
        Task<int> FromClientAsync() => db.PortalMessages.AsNoTracking().CountAsync(m => m.ClientId == clientId && m.IsFromClient);

        var tooLong = AsTheClient();
        await tooLong.Send(new string('a', PortalMessage.MaxBodyLength + 1));
        Assert.StartsWith("That message is longer than", tooLong.TempData["Error"] as string);
        Assert.Equal(0, await FromClientAsync());

        // Exactly at the limit as the text box counts it: a line end is one character there and two as posted.
        var posted = string.Join("\r\n", Enumerable.Repeat(new string('b', 99), 50)) + "c";   // 50 x 99 + 49 line ends + 1 = 5,000
        Assert.True(posted.Length > PortalMessage.MaxBodyLength);
        var atLimit = AsTheClient();
        await atLimit.Send(posted);
        Assert.Equal("Message sent.", atLimit.TempData["Success"]);
        var stored = await db.PortalMessages.AsNoTracking().Where(m => m.ClientId == clientId).Select(m => m.Body).SingleAsync();
        Assert.Equal(PortalMessage.MaxBodyLength, stored.Length);
        Assert.DoesNotContain('\r', stored);

        // 30 from the client inside the hour: the next is refused. The adviser's replies and older messages do not count.
        db.PortalMessages.AddRange(Enumerable.Range(0, PortalMessage.MaxFromClientPerHour - 1).Select(i =>
            new PortalMessage { ClientId = clientId, IsFromClient = true, AuthorName = "Kim Reader", Body = $"note {i}", CreatedAt = DateTime.UtcNow.AddMinutes(-5) }));
        db.PortalMessages.AddRange(Enumerable.Range(0, 10).Select(i =>
            new PortalMessage { ClientId = clientId, IsFromClient = false, AuthorName = "Pat Lee", Body = $"reply {i}", CreatedAt = DateTime.UtcNow.AddMinutes(-4) }));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(PortalMessage.MaxFromClientPerHour, await FromClientAsync());

        var oneTooMany = AsTheClient();
        await oneTooMany.Send("and another");
        Assert.StartsWith("You have sent a lot of messages in the last hour.", oneTooMany.TempData["Error"] as string);
        Assert.Equal(PortalMessage.MaxFromClientPerHour, await FromClientAsync());

        await db.PortalMessages.Where(m => m.ClientId == clientId && m.IsFromClient).ExecuteUpdateAsync(u => u.SetProperty(m => m.CreatedAt, DateTime.UtcNow.AddHours(-2)));
        var later = AsTheClient();
        await later.Send("an hour on");
        Assert.Equal("Message sent.", later.TempData["Success"]);

        // The adviser's reply has the same length.
        PortalMessagesController AsTheAdviser() => Lock583.Prepare(new PortalMessagesController(db, new Lock583.GrantAll()),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
        var longReply = AsTheAdviser();
        Assert.Equal("Thread", Assert.IsType<RedirectToActionResult>(await longReply.Reply(clientId, new string('r', PortalMessage.MaxBodyLength + 1))).ActionName);
        Assert.StartsWith("That message is longer than", longReply.TempData["Error"] as string);
        Assert.Equal(10, await db.PortalMessages.AsNoTracking().CountAsync(m => m.ClientId == clientId && !m.IsFromClient));
        var reply = AsTheAdviser();
        await reply.Reply(clientId, "a short reply");
        Assert.Equal("Message sent.", reply.TempData["Success"]);
        Assert.Equal(11, await db.PortalMessages.AsNoTracking().CountAsync(m => m.ClientId == clientId && !m.IsFromClient));

        // Both text boxes carry the limit, so a person is stopped while typing.
        Assert.Contains("maxlength=\"@IPRO.Entities.PortalMessage.MaxBodyLength\"", Read(@"src\IPRO.Web\Views\ClientPortalMessages\Index.cshtml"));
        Assert.Contains("maxlength=\"@IPRO.Entities.PortalMessage.MaxBodyLength\"", Read(@"src\IPRO.Web\Views\PortalMessages\Thread.cshtml"));
    }

    // ---------------------------------------------------------------- W03-04

    [Fact]
    public async Task A_poll_is_sent_once_and_only_as_a_draft_with_questions()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0304", "w0304@example.test");
        await using var db = testDb.CreateContext();
        var survey = new PollSurvey { AgentUserId = agentId, Title = "Year-end check", Subject = "Two questions" };
        var empty = new PollSurvey { AgentUserId = agentId, Title = "Nothing asked yet", Subject = "Empty" };
        db.AddRange(survey, empty);
        await db.SaveChangesAsync();
        db.Add(new PollQuestion { PollSurveyId = survey.Id, Text = "Shall we meet in January?", SortOrder = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        PollsController Polls() => Lock583.Prepare(new PollsController(db, new ClientService(new UnitOfWork(db), db), new Lock583.GrantAll(), null!),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
        PollSendViewModel Later(int id) => new() { PollSurveyId = id, SendNow = false, ScheduledAt = DateTime.UtcNow.AddDays(2), AudienceType = NewsLetterAudienceType.AllSubscribers };
        Task<List<PollSendStatus>> SendsAsync(int id) => db.PollSends.AsNoTracking().Where(s => s.PollSurveyId == id).OrderBy(s => s.Id).Select(s => s.Status).ToListAsync();
        Task<PollSurveyStatus> StatusAsync(int id) => db.PollSurveys.AsNoTracking().Where(p => p.Id == id).Select(p => p.Status).SingleAsync();

        var first = Polls();
        Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(await first.Send(Later(survey.Id))).ActionName);
        Assert.StartsWith("Poll send scheduled for", first.TempData["Success"] as string);
        Assert.Equal(new[] { PollSendStatus.Scheduled }, await SendsAsync(survey.Id));
        Assert.Equal(PollSurveyStatus.Scheduled, await StatusAsync(survey.Id));

        // The second press of Confirm Send (or the address posted again): no second send.
        db.ChangeTracker.Clear();
        var second = Polls();
        Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(await second.Send(Later(survey.Id))).ActionName);
        Assert.StartsWith("A send of this poll is already scheduled or going out", second.TempData["Error"] as string);
        Assert.Equal(new[] { PollSendStatus.Scheduled }, await SendsAsync(survey.Id));

        // A poll with no questions is not sent by its address either.
        db.ChangeTracker.Clear();
        var nothingAsked = Polls();
        Assert.Equal("Preview", Assert.IsType<RedirectToActionResult>(await nothingAsked.Send(Later(empty.Id))).ActionName);
        Assert.Equal("Add at least one question before sending this poll.", nothingAsked.TempData["Error"]);
        Assert.Empty(await SendsAsync(empty.Id));
        Assert.Equal(PollSurveyStatus.Draft, await StatusAsync(empty.Id));

        // A cancelled send puts the poll back to a draft, and it can go again.
        db.ChangeTracker.Clear();
        var sendId = await db.PollSends.AsNoTracking().Where(s => s.PollSurveyId == survey.Id).Select(s => s.Id).SingleAsync();
        await Polls().CancelSend(sendId, survey.Id);
        Assert.Equal(PollSurveyStatus.Draft, await StatusAsync(survey.Id));
        db.ChangeTracker.Clear();
        var again = Polls();
        await again.Send(Later(survey.Id));
        Assert.StartsWith("Poll send scheduled for", again.TempData["Success"] as string);
        Assert.Equal(new[] { PollSendStatus.Cancelled, PollSendStatus.Scheduled }, await SendsAsync(survey.Id));
    }

    // ---------------------------------------------------------------- A01-02

    [Fact]
    public async Task SuperAdmins_Edit_neither_switches_an_adviser_off_nor_a_suspended_one_on()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var rule = new BillingRule { PackageName = ($"T683-{Guid.NewGuid():N}")[..20], MonthlyPrice = 60m, AnnualPrice = 600m };
        db.Add(rule);
        await db.SaveChangesAsync();
        AgentUser Adviser(string tag, bool active) => new()
        {
            UserName = $"a0102-{tag}", Email = $"a0102-{tag}@example.test", FirstName = "Sam", LastName = "Smith", CompanyName = "Smith Advisory",
            DomainName = $"a0102-{tag}.247advisers.com", City = "Toronto", Province = "Ontario", PostalCode = "M5V 1A1", Country = "Canada",
            Phone = "416-555-0100", BusinessType = "Insurance", PackageId = rule.Id, IsActive = active,
            SuspendedAt = active ? null : DateTime.UtcNow.AddDays(-3), DataReviewDueAt = active ? null : DateTime.UtcNow.AddDays(362)
        };
        var paying = Adviser("paying", active: true);
        var suspended = Adviser("suspended", active: false);
        db.AddRange(paying, suspended);
        await db.SaveChangesAsync();

        async Task<IPRO.Admin.Controllers.AgentsController> EditAsync(int id, bool postedActive)
        {
            db.ChangeTracker.Clear();
            var agent = await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == id);
            var uow = new UnitOfWork(db);
            var controller = Lock583.Prepare(new IPRO.Admin.Controllers.AgentsController(
                    new AgentService(uow, new PasswordHasher<AgentUser>()), new WebsiteService(uow), uow, null!,
                    new PasswordHasher<AgentUser>(), NullLogger<IPRO.Admin.Controllers.AgentsController>.Instance, new NoAudit(), db,
                    new ServiceCollection().BuildServiceProvider()),
                Lock583.User(new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", "SuperAdmin")));
            var result = await controller.Edit(id, new IPRO.Admin.Models.AgentEditViewModel
            {
                Id = id, UserName = agent.UserName, Email = agent.Email, FirstName = agent.FirstName, LastName = "Renamed",
                CompanyName = agent.CompanyName, City = agent.City, Province = agent.Province, PostalCode = agent.PostalCode, Country = agent.Country,
                Phone = agent.Phone, BusinessType = agent.BusinessType, PackageId = agent.PackageId, DomainName = agent.DomainName, IsActive = postedActive
            });
            Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(result).ActionName);
            return controller;
        }

        // Unticked for a paying adviser: the rest of the form is saved, the adviser stays active (Suspend cancels the billing first).
        await EditAsync(paying.Id, postedActive: false);
        var stillPaying = await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == paying.Id);
        Assert.Equal("Renamed", stillPaying.LastName);
        Assert.True(stillPaying.IsActive);
        Assert.Null(stillPaying.SuspendedAt);

        // Ticked for a suspended one: still suspended, with its dates (Activate clears them).
        await EditAsync(suspended.Id, postedActive: true);
        var stillSuspended = await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == suspended.Id);
        Assert.Equal("Renamed", stillSuspended.LastName);
        Assert.False(stillSuspended.IsActive);
        Assert.NotNull(stillSuspended.SuspendedAt);
        Assert.NotNull(stillSuspended.DataReviewDueAt);

        // The form shows the status and has no switch for it.
        var form = Read(@"src\IPRO.Admin\Views\Agents\Edit.cshtml");
        Assert.DoesNotContain("asp-for=\"IsActive\"", form);
    }

    // ---------------------------------------------------------------- A01-03

    [Fact]
    public async Task An_admin_save_writes_what_it_changed_and_cannot_undo_a_reset_or_a_deactivation()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var bossId = await Lock583.SeedAdminAsync(testDb, "boss");
        var staffId = await Lock583.SeedAdminAsync(testDb, "staff");
        var boss = Lock583.User(new Claim(ClaimTypes.NameIdentifier, bossId.ToString()), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", "SuperAdmin"));
        var staff = Lock583.User(new Claim(ClaimTypes.NameIdentifier, staffId.ToString()), new Claim(ClaimTypes.Name, "staff"), new Claim("Role", "SuperAdmin"));
        AdminController Admin(IPRODbContext db, ClaimsPrincipal? user = null) => Lock583.Prepare(new AdminController(new UnitOfWork(db), new PasswordHasher<AdminUser>(),
            new AdminAuditLogService(new UnitOfWork(db)), new RecordingLogger().For<AdminController>()), user);
        AdminUsersController AdminUsers(IPRODbContext db) => Lock583.Prepare(new AdminUsersController(new UnitOfWork(db), new PasswordHasher<AdminUser>(),
            new AdminAuditLogService(new UnitOfWork(db)), new RecordingLogger().For<AdminUsersController>()), boss);
        // What another request does meanwhile: staff is made Support and deactivated.
        async Task DemoteAndDeactivateAsync()
        {
            await using var other = testDb.CreateContext();
            await other.AdminUsers.Where(a => a.Id == staffId).ExecuteUpdateAsync(u => u.SetProperty(a => a.Role, AdminRoles.Support).SetProperty(a => a.IsActive, false));
        }
        async Task<AdminUser> StaffAsync()
        {
            await using var look = testDb.CreateContext();
            return await look.AdminUsers.AsNoTracking().SingleAsync(a => a.Id == staffId);
        }
        async Task RestoreAsync()
        {
            await using var other = testDb.CreateContext();
            await other.AdminUsers.Where(a => a.Id == staffId).ExecuteUpdateAsync(u => u.SetProperty(a => a.Role, AdminRoles.SuperAdmin).SetProperty(a => a.IsActive, true));
        }

        // A sign-in that read the row before the change: its LastLoginAt save used to put the old role and Active back.
        await using (var db = testDb.CreateContext())
        {
            _ = await db.AdminUsers.SingleAsync(a => a.Id == staffId);   // this request's copy, read first
            await DemoteAndDeactivateAsync();
            await Admin(db).Login("staff", Lock583.Password);
        }
        var afterSignIn = await StaffAsync();
        Assert.NotNull(afterSignIn.LastLoginAt);
        Assert.Equal(AdminRoles.Support, afterSignIn.Role);
        Assert.False(afterSignIn.IsActive);

        // The accent colour, the same way.
        await RestoreAsync();
        await using (var db = testDb.CreateContext())
        {
            _ = await db.AdminUsers.SingleAsync(a => a.Id == staffId);
            await DemoteAndDeactivateAsync();
            await Admin(db, staff).SetPortalAccentColor("#1f7a4d", null);
        }
        var afterColour = await StaffAsync();
        Assert.Equal(AdminRoles.Support, afterColour.Role);
        Assert.False(afterColour.IsActive);

        // A password reset that read the row first: the new password is written, the deactivation stays.
        await RestoreAsync();
        var oldHash = (await StaffAsync()).PasswordHash;
        await using (var db = testDb.CreateContext())
        {
            _ = await db.AdminUsers.SingleAsync(a => a.Id == staffId);
            await DemoteAndDeactivateAsync();
            await AdminUsers(db).ResetPassword(staffId, "a-brand-new-password");
        }
        var afterReset = await StaffAsync();
        Assert.NotEqual(oldHash, afterReset.PasswordHash);
        Assert.Equal(AdminRoles.Support, afterReset.Role);
        Assert.False(afterReset.IsActive);

        // An Edit that read the row before a password reset: the name is written, the new password stays.
        await RestoreAsync();
        await using (var db = testDb.CreateContext())
        {
            _ = await db.AdminUsers.SingleAsync(a => a.Id == staffId);
            await using (var other = testDb.CreateContext())
                await other.AdminUsers.Where(a => a.Id == staffId).ExecuteUpdateAsync(u => u.SetProperty(a => a.PasswordHash, "hash-set-by-the-reset"));
            await AdminUsers(db).Edit(staffId, "Staff Renamed", AdminRoles.SuperAdmin, true);
        }
        var afterEdit = await StaffAsync();
        Assert.Equal("Staff Renamed", afterEdit.FullName);
        Assert.Equal("hash-set-by-the-reset", afterEdit.PasswordHash);
    }

    // ---------------------------------------------------------------- ACC-2

    [Fact]
    public async Task The_team_sign_in_link_has_a_pace()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await Lock583.SeedAgentAsync(testDb, "acc2", "acc2@example.test");
        var memberId = await Lock583.SeedTeamMemberAsync(testDb, ownerId, "helper-acc2@example.test");
        await using var db = testDb.CreateContext();
        var email = new TestEmailRecorder();

        var first = Team(db, ownerId, email);
        await first.SendSignInLink(memberId);
        Assert.StartsWith("A sign-in link went to helper-acc2@example.test.", first.TempData["Success"] as string);
        Assert.Single(email.Sent);

        // Straight away again: refused, no email, and the link already sent still works.
        db.ChangeTracker.Clear();
        var linkBefore = await db.TeamMembers.AsNoTracking().Where(t => t.Id == memberId).Select(t => t.SignInLinkHash).SingleAsync();
        var again = Team(db, ownerId, email);
        await again.SendSignInLink(memberId);
        Assert.StartsWith("A sign-in link went to helper-acc2@example.test a few minutes ago", again.TempData["Error"] as string);
        Assert.Single(email.Sent);
        Assert.Equal(linkBefore, await db.TeamMembers.AsNoTracking().Where(t => t.Id == memberId).Select(t => t.SignInLinkHash).SingleAsync());

        // Eleven minutes on (the link was issued eleven minutes ago): another may go.
        await db.TeamMembers.Where(t => t.Id == memberId).ExecuteUpdateAsync(u => u.SetProperty(t => t.SignInLinkExpiresAt,
            DateTime.UtcNow.AddMinutes(TeamSignInLinks.ValidMinutes - TeamSignInLinks.MinutesBetweenLinks - 1)));
        db.ChangeTracker.Clear();
        var later = Team(db, ownerId, email);
        await later.SendSignInLink(memberId);
        Assert.NotNull(later.TempData["Success"]);
        Assert.Equal(2, email.Sent.Count);

        // Links waiting for five other members of the account: a sixth person's is refused until one is used or runs out.
        for (var i = 0; i < TeamSignInLinks.MembersWithALinkAtOnce; i++)
            db.TeamMembers.Add(new TeamMember
            {
                AgentUserId = ownerId, FullName = $"Waiting {i}", Email = $"waiting{i}-acc2@example.test", PasswordHash = "x", IsActive = true,
                SignInLinkHash = $"hash-{i}", SignInLinkExpiresAt = DateTime.UtcNow.AddMinutes(30)
            });
        var sixth = new TeamMember { AgentUserId = ownerId, FullName = "Sixth Person", Email = "sixth-acc2@example.test", PasswordHash = "x", IsActive = true };
        db.TeamMembers.Add(sixth);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var capped = Team(db, ownerId, email);
        await capped.SendSignInLink(sixth.Id);
        Assert.StartsWith("Sign-in links are waiting for", capped.TempData["Error"] as string);
        Assert.Equal(2, email.Sent.Count);

        await db.TeamMembers.Where(t => t.AgentUserId == ownerId && t.Email.StartsWith("waiting")).ExecuteUpdateAsync(u => u.SetProperty(t => t.SignInLinkExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        await db.TeamMembers.Where(t => t.Id == memberId).ExecuteUpdateAsync(u => u.SetProperty(t => t.SignInLinkHash, (string?)null).SetProperty(t => t.SignInLinkExpiresAt, (DateTime?)null));
        db.ChangeTracker.Clear();
        var freed = Team(db, ownerId, email);
        await freed.SendSignInLink(sixth.Id);
        Assert.NotNull(freed.TempData["Success"]);
        Assert.Equal(3, email.Sent.Count);
    }

    // ---------------------------------------------------------------- helpers

    private static ClientsController Clients(IPRODbContext db, int agentId, IPackageEntitlementService plan, IPRO.Utility.IBlobStorageService blob)
    {
        var uow = new UnitOfWork(db);
        return Lock583.Prepare(new ClientsController(new ClientService(uow, db), null!, uow, db, plan, null!, blob, null!,
                new EphemeralDataProtectionProvider(), Lock583.Config, null!),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
    }

    // A new invitation, then the client's own activation with `password`: the session that makes.
    private static async Task<ClaimsPrincipal> ActivateAsync(TestDatabase testDb, int clientId, string password)
    {
        await using var db = testDb.CreateContext();
        var token = Guid.NewGuid().ToString("N");
        await db.Clients.Where(c => c.Id == clientId).ExecuteUpdateAsync(u => u
            .SetProperty(c => c.PortalInviteToken, token)
            .SetProperty(c => c.PortalInviteTokenExpiresAt, DateTime.UtcNow.AddDays(7))
            .SetProperty(c => c.PortalPasswordHash, (string?)null)
            .SetProperty(c => c.PortalActivatedAt, (DateTime?)null));
        var controller = Lock583.Prepare(new ClientPortalAccountController(db, new PasswordHasher<Client>(), new RecordingLockNotices(),
            new RecordingLogger().For<ClientPortalAccountController>(), Lock583.Config));
        var auth = new RecordingAuthentication();
        var services = new ServiceCollection();
        services.AddSingleton<IAuthenticationService>(auth);
        controller.HttpContext.RequestServices = services.BuildServiceProvider();
        Assert.IsType<RedirectToActionResult>(await controller.Activate(token, password, password));
        Assert.NotNull(auth.SignedIn);
        return auth.SignedIn!;
    }

    private static Task<ClientPortalCookieRevalidator.Verdict> VerdictAsync(IPRODbContext db, ClaimsPrincipal session) =>
        ClientPortalCookieRevalidator.EvaluateAsync(db, session.FindFirstValue(ClaimTypes.NameIdentifier), session.FindFirstValue("AgentUserId"),
            session.FindFirstValue(ClaimTypes.Email), session.FindFirstValue(ClientPortalCookieRevalidator.PasswordClaimType));

    private static TeamController Team(IPRODbContext db, int ownerId, TestEmailRecorder email)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(Lock583.Config);
        services.AddSingleton<IPRO.Email.IEmailService>(email);
        var controller = Lock583.Prepare(new TeamController(new UnitOfWork(db), new PasswordHasher<TeamMember>(), NullLogger<TeamController>.Instance),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, ownerId.ToString())));
        controller.HttpContext.RequestServices = services.BuildServiceProvider();
        return controller;
    }

    private sealed class NoAudit : IAdminAuditLogService
    {
        public Task LogAsync(int adminUserId, string adminUsername, string action, string details) => Task.CompletedTask;
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }

    private sealed class RecordingAuthentication : IAuthenticationService
    {
        public ClaimsPrincipal? SignedIn { get; private set; }
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) => Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
        {
            SignedIn = principal;
            return Task.CompletedTask;
        }
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
    }
}
