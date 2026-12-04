using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 18, group C: clients and the dashboard. The Upcoming card counted what its link
// does not list (W02-10), support tickets past the first 20 had no page links (W02-11), a document was reported
// deleted while its file stayed in storage (W02-18), package names went into HTML attributes unencoded (W02-19),
// and the public invoice page asked no search engine to keep out (W02-20).
public class Batch18ClientsTests
{
    // ---- W02-10: the dashboard's Upcoming number ------------------------------------------------------

    [Fact]
    public async Task The_upcoming_number_counts_the_next_7_days_as_its_link_does()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b18up");
        var otherAgentId = await SeedAgentAsync(db, "b18up2");
        var clientId = await SeedClientAsync(db, agentId);
        var otherClientId = await SeedClientAsync(db, otherAgentId);
        var today = new DateTime(2026, 12, 4);

        db.ClientFollowUps.AddRange(
            FollowUp(clientId, today.AddHours(10)),                  // today: its own card
            FollowUp(clientId, today.AddDays(1).AddHours(9)),        // counted
            FollowUp(clientId, today.AddDays(7).AddHours(16)),       // the last day the link lists: counted
            FollowUp(clientId, today.AddDays(8).AddHours(9)),        // past the week the link lists
            FollowUp(clientId, today.AddDays(30)),                   // past the week the link lists
            FollowUp(clientId, today.AddDays(2), completed: true),   // done
            FollowUp(otherClientId, today.AddDays(2)));              // another adviser's
        await db.SaveChangesAsync();

        Assert.Equal(2, await DashboardController.UpcomingFollowUpCountAsync(db, agentId, today));
    }

    [Fact]
    public void The_dashboard_card_takes_its_number_from_the_7_day_count()
    {
        Assert.Contains("ViewBag.UpcomingFollowUpCount = await UpcomingFollowUpCountAsync(_db, agentId, today);", Read(@"src\IPRO.Web\Controllers\DashboardController.cs"));
        Assert.Contains("href=\"/portal/Clients/FollowUps?status=upcoming\"", Read(@"src\IPRO.Web\Views\Dashboard\Index.cshtml"));
    }

    // ---- W02-11: support tickets past the first 20 ----------------------------------------------------

    [Fact]
    public async Task The_21st_ticket_is_on_page_2()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b18sup");
        var start = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 21; i++)
            db.SupportTickets.Add(new SupportTicket { AgentUserId = agentId, Subject = $"Question {i:00}", LastMessageAt = start.AddHours(i) });
        await db.SaveChangesAsync();

        var controller = Support(db, agentId);
        var view = Assert.IsType<ViewResult>(await controller.Index("all", 2));
        var tickets = Assert.IsAssignableFrom<IEnumerable<SupportTicket>>(view.Model).ToList();
        Assert.Equal("Question 00", Assert.Single(tickets).Subject);   // the oldest
        Assert.Equal(2, (int)controller.ViewBag.TotalPages);
        Assert.Equal(2, (int)controller.ViewBag.Page);
    }

    [Fact]
    public void The_ticket_list_has_page_links_that_keep_the_status_filter()
    {
        var view = Read(@"src\IPRO.Web\Views\Support\Index.cshtml");
        Assert.Contains("string PageUrl(int target) => $\"/portal/Support?status={Uri.EscapeDataString(status ?? \"all\")}&page={target}\";", view);
        Assert.Contains("@if (totalPages > 1)", view);
        Assert.Contains("<a class=\"page-link\" href=\"@PageUrl(page - 1)\">Previous</a>", view);
        Assert.Contains("<a class=\"page-link\" href=\"@PageUrl(i)\">@i</a>", view);
        Assert.Contains("<a class=\"page-link\" href=\"@PageUrl(page + 1)\">Next</a>", view);
    }

    // ---- W02-18: a document is deleted only when its file is ------------------------------------------

    [Fact]
    public async Task A_document_whose_file_storage_could_not_remove_is_kept_with_a_message()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b18doc");
        var docId = await SeedDocumentAsync(db, agentId, "https://blob.example.test/agent-documents/kept.pdf");

        var blob = new OutcomeBlob(BlobDeleteOutcome.Failed);
        var controller = Documents(db, agentId, blob);
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await controller.Delete(docId)).ActionName);

        Assert.Contains("https://blob.example.test/agent-documents/kept.pdf", blob.Asked);
        Assert.Null(controller.TempData["Success"]);
        Assert.Contains("could not be removed from storage", (string)controller.TempData["Error"]!);
        await using var fresh = testDb.CreateContext();
        Assert.True(await fresh.AgentDocuments.AnyAsync(d => d.Id == docId));
    }

    [Theory]
    [InlineData(BlobDeleteOutcome.Deleted)]
    [InlineData(BlobDeleteOutcome.AlreadyGone)]
    public async Task A_document_whose_file_is_removed_or_already_gone_is_deleted(BlobDeleteOutcome outcome)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b18doc");
        var docId = await SeedDocumentAsync(db, agentId, "https://blob.example.test/agent-documents/gone.pdf");

        var controller = Documents(db, agentId, new OutcomeBlob(outcome));
        Assert.IsType<RedirectToActionResult>(await controller.Delete(docId));

        Assert.Equal("Document deleted.", controller.TempData["Success"]);
        await using var fresh = testDb.CreateContext();
        Assert.False(await fresh.AgentDocuments.AnyAsync(d => d.Id == docId));
    }

    [Fact]
    public async Task A_storage_service_without_outcomes_keeps_the_old_reading_of_true_and_false()
    {
        var blob = new BuilderImport571Tests.MemoryBlob();
        const string present = "https://blob.example.test/agent-documents/present.pdf";
        blob.Files[present] = new byte[] { 1 };

        Assert.Equal(BlobDeleteOutcome.Deleted, await blob.RemoveFileAsync(present));
        Assert.Equal(BlobDeleteOutcome.AlreadyGone, await blob.RemoveFileAsync("https://blob.example.test/agent-documents/never.pdf"));
    }

    // ---- W02-19: upgrade prompts encode what SuperAdmin typed -----------------------------------------

    [Fact]
    public void A_package_name_with_quotes_and_markup_is_encoded_in_the_upgrade_attributes()
    {
        var access = new PackageFeatureAccess
        {
            FeatureCode = PackageFeatureCodes.CalendarScheduler,
            FeatureName = "Calendar \"Pro\" <b>x</b>",
            IsIncluded = false,
            RequiredPackageName = "Gold \"Plus\" & more"
        };

        var attributes = UpgradeLockAttributes.For(access);

        Assert.StartsWith("data-upgrade-lock=\"true\" ", attributes);
        Assert.Contains("data-upgrade-title=\"Calendar &quot;Pro&quot; &lt;b&gt;x&lt;/b&gt;\"", attributes);
        Assert.Contains("Gold &quot;Plus&quot; &amp; more", attributes);
        Assert.DoesNotContain("<b>", attributes);
        Assert.DoesNotContain("\"Pro\"", attributes);
    }

    [Fact]
    public void An_included_feature_or_no_record_gives_no_attributes()
    {
        Assert.Equal("", UpgradeLockAttributes.For(null));
        Assert.Equal("", UpgradeLockAttributes.For(new PackageFeatureAccess { FeatureName = "Calendar", IsIncluded = true }));
    }

    [Theory]
    [InlineData(@"src\IPRO.Web\Views\Clients\Index.cshtml", "return IPRO.Web.Infrastructure.UpgradeLockAttributes.For(importAccess);")]
    [InlineData(@"src\IPRO.Web\Views\Dashboard\Index.cshtml", "return IPRO.Web.Infrastructure.UpgradeLockAttributes.For(access);")]
    public void The_clients_and_dashboard_screens_build_the_upgrade_attributes_encoded(string file, string call)
    {
        var view = Read(file);
        Assert.Contains(call, view);
        Assert.DoesNotContain("data-upgrade-title=\\\"{", view);
    }

    // ---- W02-20: the public invoice page ---------------------------------------------------------------

    [Fact]
    public async Task The_public_invoice_page_tells_search_engines_to_keep_out()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b18inv");
        var clientId = await SeedClientAsync(db, agentId);
        var invoice = new ClientInvoice
        {
            AgentUserId = agentId, ClientId = clientId,
            DocumentType = ClientInvoiceDocumentType.Invoice, Status = ClientInvoiceStatus.Sent,
            DocumentNumber = "INV-B18", Total = 100m, Currency = "CAD",
            ViewToken = Guid.NewGuid().ToString("N"),
            DueDate = DateTime.UtcNow.Date.AddDays(15), SentAt = DateTime.UtcNow.AddDays(-1)
        };
        db.ClientInvoices.Add(invoice);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var ctx = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) };
        var controller = new ClientDocumentController(db) { ControllerContext = new ControllerContext { HttpContext = ctx } };
        Assert.IsType<ViewResult>(await controller.Show(invoice.ViewToken));

        Assert.Equal("noindex, nofollow", ctx.Response.Headers["X-Robots-Tag"].ToString());
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    private static ClientFollowUp FollowUp(int clientId, DateTime dueAt, bool completed = false) =>
        new() { ClientId = clientId, Title = "Call back", DueAt = dueAt, IsCompleted = completed, CompletedAt = completed ? DateTime.UtcNow : null };

    private static async Task<int> SeedAgentAsync(IPRODbContext db, string prefix)
    {
        var agent = new AgentUser
        {
            UserName = $"{prefix}-{Guid.NewGuid():N}"[..20],
            Email = $"{prefix}-{Guid.NewGuid():N}"[..14] + "@example.test",
            FirstName = "Pat", LastName = "Sample",
            DomainName = $"{prefix}-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario"
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<int> SeedClientAsync(IPRODbContext db, int agentId)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Ava", LastName = "Example", Email = $"{Guid.NewGuid():N}@example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
    }

    private static async Task<int> SeedDocumentAsync(IPRODbContext db, int agentId, string blobUrl)
    {
        var document = new AgentDocument { AgentUserId = agentId, FileName = "statement.pdf", BlobUrl = blobUrl, ContentType = "application/pdf", FileSizeBytes = 10 };
        db.AgentDocuments.Add(document);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return document.Id;
    }

    // The ticket list sends nothing, so the email service is not needed.
    private static SupportController Support(IPRODbContext db, int agentId) =>
        Wire(new SupportController(db, null!, new ConfigurationBuilder().Build(), NullLogger<SupportController>.Instance), agentId);

    private static DocumentsController Documents(IPRODbContext db, int agentId, IBlobStorageService blob) =>
        Wire(new DocumentsController(db, new GrantAll(), blob), agentId);

    private static T Wire<T>(T controller, int agentId) where T : Controller
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, agentId.ToString()) };
        var ctx = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        controller.TempData = new TempDataDictionary(ctx, new NoTempData());
        return controller;
    }

    // A storage service that reports a chosen delete outcome, as the real Azure service does.
    private sealed class OutcomeBlob : IBlobStorageService, IBlobDeleteWithOutcome
    {
        private readonly BlobDeleteOutcome _outcome;
        public readonly List<string> Asked = new();
        public OutcomeBlob(BlobDeleteOutcome outcome) => _outcome = outcome;

        public Task<BlobDeleteOutcome> DeleteWithOutcomeAsync(string blobUrl)
        {
            Asked.Add(blobUrl);
            return Task.FromResult(_outcome);
        }

        // The old call cannot tell a failure from "already gone"; the screen must not use it.
        public Task<bool> DeleteAsync(string blobUrl) => throw new InvalidOperationException("DeleteAsync was called instead of the outcome.");
        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) => throw new NotSupportedException();
        public Task<Stream?> DownloadAsync(string blobUrl) => Task.FromResult<Stream?>(null);
        public Task<List<string>> ListAsync(string containerName) => Task.FromResult(new List<string>());
        public string GetPublicUrl(string containerName, string fileName) => $"https://blob.example.test/{containerName}/{fileName}";
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => Task.CompletedTask;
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

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
