using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 705: before anybody decides about a clean-up of the photos of galleries deleted in the past, the Blob
// Storage report has to say what such a clean-up would take: each file nothing uses with its size and the day it
// was uploaded, and the total for the container. The report still deletes nothing.
public class StorageReport705Tests
{
    [Fact]
    public async Task The_report_gives_each_unused_file_its_size_and_upload_day_and_the_total()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "s705", "s705@example.test");
        await using var db = testDb.CreateContext();
        var blob = new DetailedBlob();
        var used = await blob.UploadAsync(new MemoryStream(new byte[700]), "used.jpg", "website-gallery", "image/jpeg", false);
        var small = await blob.UploadAsync(new MemoryStream(new byte[2048]), "small.jpg", "website-gallery", "image/jpeg", false);
        var large = await blob.UploadAsync(new MemoryStream(new byte[3 * 1024 * 1024]), "large.jpg", "website-gallery", "image/jpeg", false);
        db.Add(new Article { AgentUserId = agentId, Title = "T", Content = "body", ImageUrl = used });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var reports = Assert.IsType<List<BlobReportController.ContainerReport>>(
            Assert.IsType<ViewResult>(await new BlobReportController(db, blob).Index()).Model);
        var gallery = reports.Single(r => r.Container == "website-gallery");

        Assert.Null(gallery.Error);
        Assert.Equal((3, 1), (gallery.TotalBlobs, gallery.Referenced));
        Assert.Equal(new[] { small, large }.OrderBy(u => u), gallery.Unreferenced.OrderBy(u => u));
        Assert.Equal(new[] { small, large }.OrderBy(u => u), gallery.Details.Keys.OrderBy(u => u));   // not the used one
        Assert.Equal(2048, gallery.Details[small].SizeBytes);
        Assert.Equal(DetailedBlob.Uploaded, gallery.Details[large].CreatedOn);
        Assert.Equal(2048 + 3 * 1024 * 1024, gallery.UnreferencedBytes);

        // A storage that gives no sizes has no total.
        var plain = new BuilderImport571Tests.MemoryBlob();
        await plain.UploadAsync(new MemoryStream(new byte[9]), "x.jpg", "website-gallery", "image/jpeg", false);
        var plainReports = Assert.IsType<List<BlobReportController.ContainerReport>>(
            Assert.IsType<ViewResult>(await new BlobReportController(db, plain).Index()).Model);
        Assert.Null(plainReports.Single(r => r.Container == "website-gallery").UnreferencedBytes);

        Assert.Equal("2 KB", BlobReportController.Size(2048));
        Assert.Equal("1 KB", BlobReportController.Size(10));
        Assert.Equal("3.0 MB", BlobReportController.Size(3 * 1024 * 1024));
    }

    [Fact]
    public void The_page_shows_them_and_still_has_no_way_to_delete()
    {
        var view = Lock583.Read(@"src\IPRO.Admin\Views\BlobReport\Index.cshtml");
        Assert.Contains("report.UnreferencedBytes is long bytes", view);
        Assert.Contains("\"uploaded \" + on.UtcDateTime.ToString(\"MMMM d, yyyy\"", view);
        Assert.Contains("nothing here deletes", view);
        Assert.DoesNotContain("<form", view);
        var controller = Lock583.Read(@"src\IPRO.Admin\Controllers\BlobReportController.cs");
        Assert.DoesNotContain("DeleteAsync", controller);
        Assert.DoesNotContain("[HttpPost]", controller);
    }

    // The tests' in-memory storage, answering the detailed listing the way the real service does.
    private sealed class DetailedBlob : IBlobStorageService
    {
        public static readonly DateTimeOffset Uploaded = new(2026, 10, 5, 14, 0, 0, TimeSpan.Zero);
        private readonly BuilderImport571Tests.MemoryBlob _inner = new();

        public Task<string> UploadAsync(Stream fileStream, string fileName, string containerName, string contentType, bool isPrivate) =>
            _inner.UploadAsync(fileStream, fileName, containerName, contentType, isPrivate);
        public Task<bool> DeleteAsync(string blobUrl) => _inner.DeleteAsync(blobUrl);
        public Task<Stream?> DownloadAsync(string blobUrl) => _inner.DownloadAsync(blobUrl);
        public Task<List<string>> ListAsync(string containerName) => _inner.ListAsync(containerName);
        public string GetPublicUrl(string containerName, string fileName) => _inner.GetPublicUrl(containerName, fileName);
        public Task EnsureContainerAccessAsync(string containerName, bool isPrivate) => _inner.EnsureContainerAccessAsync(containerName, isPrivate);

        public async Task<List<BlobFileInfo>> ListDetailedAsync(string containerName) =>
            (await _inner.ListAsync(containerName))
                .Select(u => new BlobFileInfo(u, u.Split('/').Last(), _inner.Files[u].Length, Uploaded)).ToList();
    }
}
