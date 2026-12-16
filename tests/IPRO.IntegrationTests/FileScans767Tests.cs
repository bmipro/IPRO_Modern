using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Plan = IPRO.IntegrationTests.PortalBatch598Tests.Plan;

namespace IPRO.IntegrationTests;

// TODO 767 (decision 70): a stored file waits for the virus scanner's answer; an infected one opens for nobody and the
// people concerned are told; one that could not be checked opens after a warning.
public class FileScans767Tests
{
    private static readonly DateTime Now = new(2027, 1, 5, 15, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Malware Scanning scan result", "No threats found", FileScanAnswer.Clean)]
    [InlineData("Malware scanning scan result", "no threats found", FileScanAnswer.Clean)]
    [InlineData("Malware Scanning scan result", "Malicious", FileScanAnswer.Malicious)]
    [InlineData("Malware Scanning scan result", "Error", FileScanAnswer.NotScanned)]
    [InlineData("Malware Scanning scan result", "Not scanned", FileScanAnswer.NotScanned)]
    [InlineData("Malware Scanning scan result", "a word nobody knows yet", FileScanAnswer.NotScanned)]   // never read as clean
    [InlineData("Malware Scanning scan time UTC", "2027-01-05 15:00:00Z", FileScanAnswer.None)]
    [InlineData("department", "No threats found", FileScanAnswer.None)]
    public void The_scanners_tag_is_read_and_only_its_own_clean_answer_is_clean(string key, string value, FileScanAnswer expected) =>
        Assert.Equal(expected, AzureBlobStorageService.AnswerFrom(new Dictionary<string, string> { [key] = value }));

    [Theory]
    [InlineData(FileScanStatus.Pending, 5, FileScanAnswer.None, FileScanStatus.Pending)]
    [InlineData(FileScanStatus.Pending, 31, FileScanAnswer.None, FileScanStatus.NotScanned)]
    [InlineData(FileScanStatus.Pending, 5, FileScanAnswer.Clean, FileScanStatus.Clean)]
    [InlineData(FileScanStatus.Pending, 500, FileScanAnswer.Malicious, FileScanStatus.Infected)]
    [InlineData(FileScanStatus.Pending, 5, FileScanAnswer.NotScanned, FileScanStatus.NotScanned)]
    [InlineData(FileScanStatus.NotAsked, 90000, FileScanAnswer.None, FileScanStatus.NotAsked)]         // from before the scanner
    [InlineData(FileScanStatus.NotAsked, 90000, FileScanAnswer.Malicious, FileScanStatus.Infected)]    // found by the one-time scan
    [InlineData(FileScanStatus.NotScanned, 500, FileScanAnswer.Clean, FileScanStatus.Clean)]           // a late answer counts
    public void What_a_file_becomes(FileScanStatus stored, int minutesOld, FileScanAnswer answer, FileScanStatus expected) =>
        Assert.Equal(expected, FileScans.Decide(stored, Now.AddMinutes(-minutesOld), answer, Now));

    [Fact]
    public async Task A_client_file_waits_then_opens_for_both_sides()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(testDb, "a767");
        var blob = new ScannedBlob();

        await Client(db, blob, clientId, agentId).Upload(TextFile("t4.txt"));
        var file = await db.PortalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(FileScanStatus.Pending, file.ScanStatus);

        // No answer yet: neither side opens it, and "anyway" does not get past a file still being checked.
        var client = Client(db, blob, clientId, agentId);
        Assert.IsType<RedirectToActionResult>(await client.Download(file.Id, anyway: true));
        Assert.Equal(FileScans.StillChecking, client.TempData["Error"]);
        var adviser = Adviser(db, blob, agentId);
        Assert.IsType<RedirectToActionResult>(await adviser.DownloadPortalDocument(file.Id));
        Assert.Equal(FileScans.StillChecking, adviser.TempData["Error"]);

        blob.Answers[file.BlobUrl] = FileScanAnswer.Clean;
        Assert.IsType<FileStreamResult>(await Adviser(db, blob, agentId).DownloadPortalDocument(file.Id));
        Assert.Equal(FileScanStatus.Clean, (await db.PortalDocuments.AsNoTracking().SingleAsync()).ScanStatus);
        var asked = blob.Asked;
        Assert.IsType<FileStreamResult>(await Client(db, blob, clientId, agentId).Download(file.Id));
        Assert.Equal(asked, blob.Asked);   // a clean file is not asked about again
    }

    [Fact]
    public async Task An_infected_file_opens_for_nobody_the_request_asks_again_and_both_are_told_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(testDb, "b767");
        var blob = new ScannedBlob();
        var request = new ClientDocumentRequest
        {
            ClientId = clientId, Title = "Papers", CreatedAt = Now, LastEmailedAt = Now,
            Items = { new ClientDocumentRequestItem { Name = "T4 slips" } }
        };
        db.ClientDocumentRequests.Add(request);
        await db.SaveChangesAsync();
        var itemId = request.Items.Single().Id;
        await Client(db, blob, clientId, agentId).Upload(TextFile("bad <b>.txt"), itemId);
        var file = await db.PortalDocuments.AsNoTracking().SingleAsync();
        blob.Answers[file.BlobUrl] = FileScanAnswer.Malicious;

        // Opened before the job ran: refused, and left for the job to record and tell.
        var early = Client(db, blob, clientId, agentId);
        await early.Download(file.Id, anyway: true);
        Assert.Equal(FileScans.VirusFound, early.TempData["Error"]);
        Assert.Equal(FileScanStatus.Pending, (await db.PortalDocuments.AsNoTracking().SingleAsync()).ScanStatus);

        var email = new TestEmailRecorder();
        await Job(db, blob, email).RunAsync(DateTime.UtcNow);
        await Job(db, blob, email).RunAsync(DateTime.UtcNow);
        db.ChangeTracker.Clear();
        Assert.Equal(FileScanStatus.Infected, (await db.PortalDocuments.AsNoTracking().SingleAsync()).ScanStatus);
        Assert.Equal(2, email.Sent.Count);
        Assert.Equal("b767@example.test", email.Sent[0].To);
        Assert.Contains("bad &lt;b&gt;.txt", email.Sent[0].Html);
        Assert.Contains("asks the client for it again", email.Sent[0].Html);
        Assert.Equal("b767.client@example.test", email.Sent[1].To);
        Assert.Contains("upload a clean copy", email.Sent[1].Html);

        var item = await db.ClientDocumentRequestItems.AsNoTracking().Include(i => i.ClientDocumentRequest).SingleAsync();
        Assert.Equal(DocumentRequestItemStatus.Waiting, item.Status);
        Assert.Contains("virus", item.AskedAgainReason);
        Assert.True(item.ClientDocumentRequest.EmailOwed);

        var adviser = Adviser(db, blob, agentId);
        await adviser.DownloadPortalDocument(file.Id, anyway: true);
        Assert.Equal(FileScans.VirusFound, adviser.TempData["Error"]);
        Assert.Single(blob.Files);          // blocked, never deleted
        // Switching scanning off does not open it again.
        blob.ScansFiles = false;
        Assert.Equal(FileScans.VirusFound, await FileScans.WhyNotAsync(db, blob, await db.PortalDocuments.AsNoTracking().SingleAsync(), anyway: true));
    }

    [Fact]
    public async Task An_item_another_good_file_answers_is_not_asked_for_again()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(testDb, "c767");
        var blob = new ScannedBlob();
        var request = new ClientDocumentRequest { ClientId = clientId, Title = "Papers", CreatedAt = Now, Items = { new ClientDocumentRequestItem { Name = "T4 slips" } } };
        db.ClientDocumentRequests.Add(request);
        await db.SaveChangesAsync();
        var itemId = request.Items.Single().Id;
        await Client(db, blob, clientId, agentId).Upload(TextFile("bad.txt"), itemId);
        await Client(db, blob, clientId, agentId).Upload(TextFile("good.txt"), itemId);
        foreach (var f in await db.PortalDocuments.AsNoTracking().ToListAsync())
            blob.Answers[f.BlobUrl] = f.FileName == "bad.txt" ? FileScanAnswer.Malicious : FileScanAnswer.Clean;

        await Job(db, blob, new TestEmailRecorder()).RunAsync(DateTime.UtcNow);
        db.ChangeTracker.Clear();
        Assert.Equal(DocumentRequestItemStatus.Received, (await db.ClientDocumentRequestItems.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(new[] { FileScanStatus.Infected, FileScanStatus.Clean },
            await db.PortalDocuments.AsNoTracking().OrderBy(d => d.FileName).Select(d => d.ScanStatus).ToArrayAsync());
    }

    [Fact]
    public async Task A_file_that_could_not_be_checked_opens_after_the_warning_and_never_for_a_visitor()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await SeedAsync(testDb, "d767");
        var blob = new ScannedBlob();
        await Documents(db, blob, agentId).Upload(TextFile("locked.txt"), null);
        var file = await db.AgentDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(FileScanStatus.Pending, file.ScanStatus);
        Assert.False(await FileScans.MayVisitorOpenAsync(db, blob, file));
        blob.Answers[file.BlobUrl] = FileScanAnswer.NotScanned;

        var first = Documents(db, blob, agentId);
        Assert.IsType<RedirectToActionResult>(await first.Download(file.Id));
        Assert.Equal(FileScans.NotChecked, first.TempData["Error"]);
        Assert.IsType<FileStreamResult>(await Documents(db, blob, agentId).Download(file.Id, anyway: true));
        Assert.False(await FileScans.MayVisitorOpenAsync(db, blob, await db.AgentDocuments.AsNoTracking().SingleAsync()));

        // An adviser's own infected file: the adviser alone is told.
        blob.Answers[file.BlobUrl] = FileScanAnswer.Malicious;
        await Documents(db, blob, agentId).Download(file.Id, anyway: true);
        var email = new TestEmailRecorder();
        await Job(db, blob, email).RunAsync(DateTime.UtcNow);
        Assert.Equal("d767@example.test", Assert.Single(email.Sent).To);
        Assert.Equal(FileScanStatus.Infected, (await db.AgentDocuments.AsNoTracking().SingleAsync()).ScanStatus);
    }

    [Fact]
    public async Task With_no_scanner_everything_opens_as_before()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(testDb, "e767");
        var blob = new ScannedBlob { ScansFiles = false };
        await Client(db, blob, clientId, agentId).Upload(TextFile("plain.txt"));
        var file = await db.PortalDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(FileScanStatus.NotAsked, file.ScanStatus);
        Assert.IsType<FileStreamResult>(await Client(db, blob, clientId, agentId).Download(file.Id));

        // Switched off while a file waited: it opens, instead of waiting for ever.
        await db.PortalDocuments.ExecuteUpdateAsync(s => s.SetProperty(d => d.ScanStatus, FileScanStatus.Pending));
        Assert.IsType<FileStreamResult>(await Client(db, blob, clientId, agentId).Download(file.Id));
        Assert.Equal(0, blob.Asked);
    }

    // A new way to open or store one of these files must ask too.
    [Fact]
    public void Every_upload_and_download_of_these_files_goes_through_the_scan()
    {
        var controllers = Path.Combine(RepoRoot(), "src", "IPRO.Web", "Controllers");
        var downloads = 0;
        var uploads = 0;
        foreach (var path in Directory.GetFiles(controllers, "*.cs"))
        {
            var code = File.ReadAllText(path);
            foreach (Match m in Regex.Matches(code, @"DownloadAsync\(document\.BlobUrl\)"))
            {
                downloads++;
                var before = code[Math.Max(0, m.Index - 1200)..m.Index];
                Assert.True(before.Contains("FileScans."), $"{Path.GetFileName(path)}: a download that does not ask FileScans");
            }
            foreach (Match m in Regex.Matches(code, "UploadAsync\\([^;]*\"(portal|agent)-documents\""))
            {
                uploads++;
                var after = code[m.Index..Math.Min(code.Length, m.Index + 900)];
                Assert.True(after.Contains("FileScans.AtUpload("), $"{Path.GetFileName(path)}: an upload that does not set the scan status");
            }
        }
        Assert.Equal(4, downloads);
        Assert.Equal(3, uploads);
    }

    // ---- set-up ------------------------------------------------------------------------------------

    private sealed class ScannedBlob : IBlobStorageService
    {
        public readonly Dictionary<string, byte[]> Files = new();
        public readonly Dictionary<string, FileScanAnswer> Answers = new();
        public int Asked;
        public bool ScansFiles { get; set; } = true;

        public Task<FileScanAnswer> ReadScanAsync(string blobUrl)
        {
            Asked++;
            return Task.FromResult(Answers.GetValueOrDefault(blobUrl, FileScanAnswer.None));
        }

        public async Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate)
        {
            using var copy = new MemoryStream();
            await fileStream.CopyToAsync(copy);
            var url = $"https://blob.example.test/{containerName}/{Guid.NewGuid():N}_{fileName}";
            Files[url] = copy.ToArray();
            return url;
        }

        public Task<bool> DeleteAsync(string blobUrl) => Task.FromResult(Files.Remove(blobUrl));
        public Task<Stream?> DownloadAsync(string blobUrl) => Task.FromResult<Stream?>(Files.TryGetValue(blobUrl, out var bytes) ? new MemoryStream(bytes) : null);
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(Files.Keys.ToList());
        public string GetPublicUrl(string containerName, string fileName) => $"https://blob.example.test/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
    }

    private static async Task<(int AgentId, int ClientId)> SeedAsync(TestDatabase testDb, string name)
    {
        var agentId = await Lock583.SeedAgentAsync(testDb, name, $"{name}@example.test");
        await using var db = testDb.CreateContext();
        var client = new Client
        {
            AgentUserId = agentId, FirstName = "Ann", LastName = "Client", Email = $"{name}.client@example.test", PortalActivatedAt = DateTime.UtcNow.AddDays(-30)
        };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return (agentId, client.Id);
    }

    private static FileScanJob Job(IPRODbContext db, IBlobStorageService blob, TestEmailRecorder email) =>
        new(db, blob, email, PortalBatch598Tests.Config(), NullLogger<FileScanJob>.Instance);

    private static ClientPortalDocumentsController Client(IPRODbContext db, IBlobStorageService blob, int clientId, int agentId)
    {
        db.ChangeTracker.Clear();
        return PortalBatch598Tests.AsClient(new ClientPortalDocumentsController(db, blob, new Plan(portal: true), new TestEmailRecorder(),
            PortalBatch598Tests.Config(), NullLogger<ClientPortalDocumentsController>.Instance), clientId, agentId);
    }

    private static DocumentsController Documents(IPRODbContext db, IBlobStorageService blob, int agentId) =>
        AsAdviser(db, new DocumentsController(db, new Plan(portal: true), blob), agentId);

    private static ClientsController Adviser(IPRODbContext db, IBlobStorageService blob, int agentId) =>
        AsAdviser(db, (ClientsController)Activator.CreateInstance(typeof(ClientsController), typeof(ClientsController).GetConstructors().Single()
            .GetParameters().Select(p => p.ParameterType == typeof(IPRODbContext) ? db
                : p.ParameterType == typeof(IBlobStorageService) ? blob
                : p.ParameterType == typeof(IPRO.Business.Interfaces.IPackageEntitlementService) ? new Plan(portal: true)
                : p.ParameterType == typeof(Microsoft.AspNetCore.DataProtection.IDataProtectionProvider) ? new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()
                : (object?)null).ToArray())!, agentId);

    private static T AsAdviser<T>(IPRODbContext db, T controller, int agentId) where T : Controller
    {
        db.ChangeTracker.Clear();
        PortalBatch598Tests.AsClient(controller, agentId, agentId);
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"));
        return controller;
    }

    private static IFormFile TextFile(string name)
    {
        var bytes = Encoding.UTF8.GetBytes("a document");
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name);
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        return dir!;
    }
}
