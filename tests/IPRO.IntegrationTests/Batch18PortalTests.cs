using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 18, group A: the client portal.
// W03-22  a file missing from storage is Not Found; Delete keeps the row when storage could not remove the file
//         (as W02-18 does for the adviser's documents) and removes it when the file is already gone.
// W03-23  a file name sent with a backslash path is stored under its last part only.
// W03-27  line breaks in portal messages are kept.
// W03-28  "Upcoming" lists nothing from before the adviser's today.
public class Batch18PortalTests
{
    // ============================================================================================ W03-22 ==

    [Fact]
    public async Task A_document_whose_file_is_missing_from_storage_downloads_as_not_found()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(db);
        var docId = await SeedDocumentAsync(db, clientId);

        var blobs = new Blobs { DownloadThrows = new Azure.RequestFailedException(404, "BlobNotFound") };
        var documents = Documents(db, blobs, clientId, agentId);

        Assert.IsType<NotFoundResult>(await documents.Download(docId));
    }

    [Fact]
    public async Task A_document_whose_file_storage_could_not_remove_is_kept_and_not_called_deleted()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(db);
        var docId = await SeedDocumentAsync(db, clientId);
        var documents = Documents(db, new Blobs { DeleteOutcome = BlobDeleteOutcome.Failed }, clientId, agentId);

        await documents.Delete(docId);

        Assert.Equal(1, await db.PortalDocuments.CountAsync(d => d.Id == docId));
        Assert.Null(documents.TempData["Success"]);
        Assert.StartsWith("The document could not be deleted just now.", documents.TempData["Error"] as string);
    }

    [Fact]
    public async Task A_document_whose_file_is_already_gone_from_storage_can_still_be_deleted()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(db);
        var docId = await SeedDocumentAsync(db, clientId);
        var documents = Documents(db, new Blobs { DeleteOutcome = BlobDeleteOutcome.AlreadyGone }, clientId, agentId);

        await documents.Delete(docId);

        Assert.Equal(0, await db.PortalDocuments.CountAsync(d => d.Id == docId));
        Assert.Equal("Document deleted.", documents.TempData["Success"]);
    }

    // ============================================================================================ W03-23 ==

    [Fact]
    public async Task A_file_name_sent_with_a_backslash_path_is_stored_under_its_last_part()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(db);
        var blobs = new Blobs();
        var documents = Documents(db, blobs, clientId, agentId);

        await documents.Upload(TextFile("C:\\Users\\pat\\scans\\2026 notes.txt", "a note"));

        Assert.Equal("2026 notes.txt", Assert.Single(blobs.UploadedNames));
        var stored = await db.PortalDocuments.AsNoTracking().SingleAsync(d => d.ClientId == clientId);
        Assert.Equal("2026 notes.txt", stored.FileName);
        Assert.DoesNotContain("\\", stored.BlobUrl);
    }

    // ============================================================================================ W03-27 ==

    [Fact]
    public void The_clients_message_page_keeps_line_breaks()
    {
        var page = Read("src/IPRO.Web/Views/ClientPortalMessages/Index.cshtml");
        Assert.Contains("<div style=\"white-space:pre-wrap\">@message.Body</div>", page);
        Assert.DoesNotContain("<div>@message.Body</div>", page);
        // The adviser's side of the same conversation.
        Assert.Contains("<div style=\"white-space:pre-wrap\">@message.Body</div>", Read("src/IPRO.Web/Views/PortalMessages/Thread.cshtml"));
    }

    // ============================================================================================ W03-28 ==

    [Fact]
    public async Task Upcoming_leaves_out_an_appointment_from_before_today_that_was_never_ticked_done()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(db);
        // DueAt is the adviser's own wall-clock time; the adviser here has the default zone.
        var adviserToday = IPRO.Web.Infrastructure.AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, IPRO.Web.Infrastructure.AgentTimeZoneHelper.DefaultTimeZone).Date;
        await SeedAppointmentAsync(db, clientId, adviserToday.AddDays(-30).AddHours(10), "last month's review");
        await SeedAppointmentAsync(db, clientId, adviserToday.AddDays(-1).AddHours(23), "yesterday evening");
        await SeedAppointmentAsync(db, clientId, adviserToday.AddMinutes(1), "early today");
        await SeedAppointmentAsync(db, clientId, adviserToday.AddDays(4).AddHours(14), "next week");
        db.ChangeTracker.Clear();

        var controller = PortalBatch598Tests.AsClient(PortalBatch598Tests.Appointments(db), clientId, agentId);
        await controller.Index();

        var upcoming = Assert.IsType<List<PortalUpcomingAppointment>>(controller.ViewData["UpcomingAppointments"]);
        Assert.Equal(new[] { "early today", "next week" }, upcoming.Select(a => a.ClientNotes).ToArray());
    }

    // ---- harness ------------------------------------------------------------------------------

    private static IPRO.Web.Controllers.ClientPortalDocumentsController Documents(IPRODbContext db, Blobs blobs, int clientId, int agentId) =>
        PortalBatch598Tests.AsClient(new IPRO.Web.Controllers.ClientPortalDocumentsController(db, blobs, new PortalBatch598Tests.Plan(portal: true),
            new PortalBatch598Tests.RecordingEmail(), PortalBatch598Tests.Config(), NullLogger<IPRO.Web.Controllers.ClientPortalDocumentsController>.Instance), clientId, agentId);

    private static async Task<(int AgentId, int ClientId)> SeedAsync(IPRODbContext db)
    {
        var rule = new BillingRule { PackageName = ($"T18A-{Guid.NewGuid():N}")[..20], MonthlyPrice = 90m };
        db.Add(rule);
        await db.SaveChangesAsync();
        var agent = new AgentUser
        {
            UserName = ($"t18a-{Guid.NewGuid():N}")[..20],
            Email = $"adviser-{Guid.NewGuid():N}@example.test",
            FirstName = "Ada", LastName = "Adviser", CompanyName = "Portal Co",
            DomainName = ($"t18a-{Guid.NewGuid():N}")[..24],
            PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var client = new Client { AgentUserId = agent.Id, FirstName = "Pat", LastName = "Client", Email = $"client-{Guid.NewGuid():N}@example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return (agent.Id, client.Id);
    }

    private static async Task<int> SeedDocumentAsync(IPRODbContext db, int clientId)
    {
        var document = new PortalDocument
        {
            ClientId = clientId, UploadedByClient = true, FileName = "mine.txt",
            BlobUrl = "https://x/portal-documents/mine.txt", ContentType = "text/plain", FileSizeBytes = 5
        };
        db.PortalDocuments.Add(document);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return document.Id;
    }

    // What PortalRequestsController.Schedule makes (as PortalPrivacy597Tests seeds it), never ticked done.
    private static async Task SeedAppointmentAsync(IPRODbContext db, int clientId, DateTime due, string clientNotes)
    {
        var followUp = new ClientFollowUp { ClientId = clientId, Title = "Appointment: Pat Client", DueAt = due };
        db.ClientFollowUps.Add(followUp);
        await db.SaveChangesAsync();
        db.PortalAppointmentRequests.Add(new PortalAppointmentRequest
        {
            ClientId = clientId, Notes = clientNotes, Status = PortalAppointmentRequestStatus.Scheduled,
            ScheduledAt = due, RespondedAt = DateTime.UtcNow, ClientFollowUpId = followUp.Id
        });
        await db.SaveChangesAsync();
    }

    private static IFormFile TextFile(string name, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name);
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative.Replace('/', Path.DirectorySeparatorChar)));
    }

    // A storage that tells the three delete outcomes apart (IBlobDeleteWithOutcome), as the real one does.
    private sealed class Blobs : IBlobStorageService, IBlobDeleteWithOutcome
    {
        public Exception? DownloadThrows { get; init; }
        public BlobDeleteOutcome DeleteOutcome { get; init; } = BlobDeleteOutcome.Deleted;
        public List<string> UploadedNames { get; } = new();

        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(DeleteOutcome == BlobDeleteOutcome.Deleted);
        public Task<BlobDeleteOutcome> DeleteWithOutcomeAsync(string blobUrl) => Task.FromResult(DeleteOutcome);
        public Task<string> UploadAsync(Stream f, string n, string c, string t, bool p)
        {
            UploadedNames.Add(n);
            return Task.FromResult($"https://x/{c}/{Guid.NewGuid():N}_{Uri.EscapeDataString(n)}");
        }
        public Task<Stream?> DownloadAsync(string blobUrl) =>
            DownloadThrows != null ? throw DownloadThrows : Task.FromResult<Stream?>(new MemoryStream(Encoding.UTF8.GetBytes("x")));
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://x/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }
}
