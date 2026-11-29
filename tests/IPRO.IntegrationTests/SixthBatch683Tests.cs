using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using IPRO.Admin.Controllers;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: a sixth batch of confirmed Medium findings.
//   W09-03, A02-10  "is this file still used?" was asked one file at a time, 36 queries a file
//   DAT-10          a 40-megapixel PNG inside the size cap still took 160 MB to read
//   DAT-13          a contact file saved by Excel in the older Windows encoding lost its accented letters
// W09-01 (a section added in the page editor taken for one removed in the builder) is tested in
// HostSections576Tests, and W09-04 (no allowance on "Send to iPro") in BuilderBeta585Tests, beside the cases they extend.
public class SixthBatch683Tests
{
    private const string Storage = "https://iprostorageprod.blob.core.windows.net/";

    // ---------------------------------------------------------------- W09-03, A02-10

    [Fact]
    public async Task Many_files_asked_about_at_once_get_the_answers_they_get_one_at_a_time()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0903", "w0903@example.test");
        await using var db = testDb.CreateContext();

        // 120 addresses (three queries a column at fifty each): every fourth is an article's cover, every sixth
        // is inside a newsletter, one has an accent that stored JSON writes as an escape, one holds LIKE's wildcards.
        var accented = Storage + "website-gallery/Montr" + (char)0xE9 + "al.jpg";
        var wild = Storage + "article-media/100%_real.jpg";
        var urls = Enumerable.Range(1, 118).Select(i => $"{Storage}article-media/photo-{i}.jpg").Append(accented).Append(wild).ToList();
        for (var i = 1; i <= 118; i++)
        {
            if (i % 4 == 0) db.Add(new Article { AgentUserId = agentId, Title = "T" + i, Content = "body", ImageUrl = urls[i - 1] });
            if (i % 6 == 0) db.Add(new NewsLetter { AgentUserId = agentId, Subject = "S" + i, HtmlBody = $"<p>Hello</p><img src=\"{urls[i - 1]}\" alt=\"\">" });
        }
        // The accent as stored JSON spells it (the settings writer), inside an article's text.
        db.Add(new Article { AgentUserId = agentId, Title = "Gallery", Content = "{\"Images\":[{\"Url\":" + System.Text.Json.JsonSerializer.Serialize(accented) + "}]}" });
        // A name that only LOOKS like the wildcard one: "100%_real" must not match "100x-real".
        db.Add(new Article { AgentUserId = agentId, Title = "Near", Content = $"<img src=\"{Storage}article-media/100x-real.jpg\">" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var counts = await BlobReferences.CountReferencesAsync(db, urls);
        Assert.Equal(urls.Count, counts.Count);
        foreach (var url in urls) Assert.Equal(await BlobReferences.CountReferencesAsync(db, url), counts[url]);
        Assert.Equal(2, counts[urls[11]]);    // photo-12: a cover and a newsletter
        Assert.Equal(1, counts[urls[3]]);     // photo-4: a cover
        Assert.Equal(1, counts[urls[5]]);     // photo-6: a newsletter
        Assert.Equal(0, counts[urls[0]]);     // photo-1: nothing
        Assert.Equal(1, counts[accented]);
        Assert.Equal(0, counts[wild]);

        var unused = await BlobReferences.UnreferencedAsync(db, urls.Append(null).Append("  ").Append(" " + urls[0] + " "));
        Assert.Equal(urls.Where(u => counts[u] == 0).Append(" " + urls[0] + " ").OrderBy(u => u), unused.OrderBy(u => u));
        Assert.Empty(await BlobReferences.CountReferencesAsync(db, new string?[] { null, "" }));

        // A table that is gone after it was seen (a database restored from before it existed) is passed over.
        await db.Database.ExecuteSqlRawAsync("SET FOREIGN_KEY_CHECKS = 0; DROP TABLE `NewsLetterArticles`; SET FOREIGN_KEY_CHECKS = 1;");
        Assert.Equal(2, await BlobReferences.CountReferencesAsync(db, urls[11]));
        Assert.Equal(2, (await BlobReferences.CountReferencesAsync(db, urls))[urls[11]]);
    }

    [Fact]
    public async Task The_blob_storage_report_names_the_files_nothing_uses()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "a0210", "a0210@example.test");
        await using var db = testDb.CreateContext();
        var blob = new BuilderImport571Tests.MemoryBlob();
        var stored = new List<string>();
        for (var i = 1; i <= 60; i++)
            stored.Add(await blob.UploadAsync(new MemoryStream(new byte[] { (byte)i }), $"file-{i}.png", "website-media", "image/png", false));
        foreach (var url in stored.Take(45)) db.Add(new Article { AgentUserId = agentId, Title = "T", Content = "body", ImageUrl = url });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var reports = Assert.IsType<List<BlobReportController.ContainerReport>>(Assert.IsType<ViewResult>(await new BlobReportController(db, blob).Index()).Model);
        Assert.Equal(BlobReferences.Containers.Select(c => c.Container), reports.Select(r => r.Container));
        Assert.All(reports, report =>
        {
            Assert.Null(report.Error);
            Assert.Equal((60, 45), (report.TotalBlobs, report.Referenced));
            Assert.Equal(stored.Skip(45).OrderBy(u => u), report.Unreferenced.OrderBy(u => u));
        });

        // The builder's three places ask once for all the freed files, not once for each.
        var service = Read(@"src\IPRO.Business\SiteImport\BuilderImportService.cs");
        Assert.DoesNotContain("BlobReferences.IsReferencedAsync(db, url)", service);
        Assert.Equal(3, service.Split("BlobReferences.UnreferencedAsync(db, freed)").Length - 1);
    }

    // ---------------------------------------------------------------- DAT-10

    [Fact]
    public async Task A_picture_that_must_be_read_whole_is_capped_by_the_memory_it_takes()
    {
        // 4,001 x 4,000 pixels is inside the size cap (40 megapixels). As a PNG it can only be read whole, 64 MB and
        // more; as a JPEG it is read already made smaller.
        byte[] png, jpeg;
        using (var bitmap = new SKBitmap(new SKImageInfo(4001, 4000, SKColorType.Rgba8888, SKAlphaType.Opaque)))
        {
            bitmap.Erase(new SKColor(20, 87, 217));
            using var image = SKImage.FromBitmap(bitmap);
            using (var data = image.Encode(SKEncodedImageFormat.Png, 100)) png = data.ToArray();
            using (var data = image.Encode(SKEncodedImageFormat.Jpeg, 80)) jpeg = data.ToArray();
        }

        Assert.Null(GalleryImages.TooLarge(png));          // the size cap says nothing: this is the new one
        var refusal = GalleryImages.TooLargeToRead(png);
        Assert.NotNull(refusal);
        Assert.Contains("4,001 x 4,000 pixels", refusal);
        Assert.Contains("at most 16 megapixels", refusal);
        Assert.Contains("save it as a JPG", refusal);
        Assert.Null(GalleryImages.Process(png));           // and whoever calls, it is never read

        Assert.Null(GalleryImages.TooLargeToRead(jpeg));
        var photo = await GalleryImages.ProcessOneAtATimeAsync(jpeg);
        Assert.NotNull(photo);
        Assert.Equal((1600, 1600), (photo!.Full.Width, Math.Max(photo.Full.Width, photo.Full.Height)));
        Assert.Equal((4001, 4000), (photo.SourceWidth, photo.SourceHeight));

        // An ordinary PNG is untouched by any of this, and two at once are both done.
        var small = Gallery535Tests.Png(1000, 500, transparent: false);
        Assert.Null(GalleryImages.TooLargeToRead(small));
        var both = await Task.WhenAll(GalleryImages.ProcessOneAtATimeAsync(small), GalleryImages.ProcessOneAtATimeAsync(small));
        Assert.All(both, p => Assert.Equal(1000, p!.Full.Width));
        Assert.Null(GalleryImages.TooLargeToRead(Encoding.ASCII.GetBytes("not a picture")));

        // The upload and the tile job both go through the one-at-a-time door, and the upload says why it refused.
        var upload = Read(@"src\IPRO.Web\Controllers\WebsitePagesController.cs");
        Assert.Contains("GalleryImages.TooLargeToRead(original)", upload);
        Assert.Contains("GalleryImages.ProcessOneAtATimeAsync(original, HttpContext.RequestAborted)", upload);
        Assert.Contains("GalleryImages.ProcessOneAtATimeAsync(original, ct)", Read(@"src\IPRO.Web\Infrastructure\GalleryTileBackfill.cs"));
    }

    // ---------------------------------------------------------------- DAT-13

    [Fact]
    public async Task A_contact_file_is_read_in_the_encoding_it_was_saved_in()
    {
        // Renee Cote with their accents, and O'Brien with the curly apostrophe Word and Excel write.
        var renee = "Ren" + (char)0xE9 + "e";
        var cote = "C" + (char)0xF4 + "t" + (char)0xE9;
        var obrien = "O" + (char)0x2019 + "Brien";
        var text = "First Name,Last Name,Email\r\n" + renee + "," + cote + ",renee@example.test\r\nPat," + obrien + ",pat@example.test\r\n";
        var windows = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        var utf8WithMark = new UTF8Encoding(true);

        Assert.Equal(text, ContactImporter.ReadText(windows.GetBytes(text)));                                    // Excel: CSV (Comma delimited)
        Assert.Equal(text, ContactImporter.ReadText(Encoding.UTF8.GetBytes(text)));                              // UTF-8, no mark
        Assert.Equal(text, ContactImporter.ReadText(utf8WithMark.GetPreamble().Concat(utf8WithMark.GetBytes(text)).ToArray()));   // Excel: CSV UTF-8
        Assert.Equal(text, ContactImporter.ReadText(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray()));   // Unicode Text
        Assert.Equal("plain,ascii\r\n", ContactImporter.ReadText(Encoding.ASCII.GetBytes("plain,ascii\r\n")));
        Assert.Equal(string.Empty, ContactImporter.ReadText(Array.Empty<byte>()));
        // A UTF-8 file with one damaged letter stays UTF-8: its other accents are not turned into two wrong letters each.
        var damaged = Encoding.UTF8.GetBytes(renee + " " + cote + " " + renee + " x").Append((byte)0xE9).ToArray();
        Assert.StartsWith(renee + " " + cote + " " + renee, ContactImporter.ReadText(damaged));

        // Through the importer itself, from the bytes Excel writes.
        var importer = new ContactImporter(NullLogger<ContactImporter>.Instance);
        var result = await importer.ImportCsvAsync(new MemoryStream(windows.GetBytes(text)), 7);
        Assert.Equal(new[] { $"{renee} {cote}", $"Pat {obrien}" }, result.Clients.Select(c => $"{c.FirstName} {c.LastName}"));
        Assert.Equal((2, 0, 0), (result.Imported, result.Skipped, result.Errors));
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
