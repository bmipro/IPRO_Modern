using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using IPRO.Business.SiteImport;
using Xunit;

namespace IPRO.IntegrationTests;

// 747 (audit 2026-11-26, X06-19). The hand-over contract between iPro and the builder was tested, in both
// repositories, on packages made in October: a builder release that changed what it writes passed both suites and
// would have been refused at a customer's first "Send to iPro".
//
// Fixtures/builder/builder-return-current.zip is made by TODAY's builder: its own test takes iPro's hand-over
// (roundtrip-v05-ipro-handover.zip: three locked boxes, two pictures) through the real hosted path and sends it
// straight back; what iPro's side received is this file. The builder's tests fail when its code no longer makes
// this file, and its staging workflow refuses a builder whose file is not the one on iPro's main. So a change in
// what the builder writes has to arrive here first, and pass the strict importer below, before that builder can
// be released.
public class BuilderFreshReturnX0619Tests
{
    [Fact]
    public void The_package_todays_builder_sends_back_is_taken_by_the_strict_importer()
    {
        var sent = Entries(BuilderImport571Tests.Fixture("roundtrip-v05-ipro-handover.zip"));
        var said = JsonNode.Parse(Encoding.UTF8.GetString(sent["handover.json"]))!;
        var delivered = sent.Where(f => f.Key.StartsWith("assets/", StringComparison.Ordinal))
            .Select(f => BuilderPackageReader.Hex(System.Security.Cryptography.SHA256.HashData(f.Value))).ToHashSet();
        var context = new BuilderImportContext(
            said["handoverId"]!.GetValue<string>(),
            said["allowedBlockTypes"]!.AsArray().Select(t => t!.GetValue<string>()).ToHashSet(),
            said["catalog"]!["articles"]!.AsArray().Select(a => a!["id"]!.GetValue<int>()).ToHashSet(),
            said["catalog"]!["forms"]!.AsArray().Select(f => f!["id"]!.GetValue<int>()).ToHashSet(),
            delivered, RemainingBytes: 0,
            said["catalog"]!["hostSections"]!.AsArray().Select(h => h!["id"]!.GetValue<int>()).ToHashSet());

        var returned = BuilderImport571Tests.Fixture("builder-return-current.zip");
        Assert.Equal(context.HandoverId, BuilderPackageReader.PeekHandoverId(returned));
        var back = BuilderPackageReader.Read(returned, context);

        Assert.True(back.IsValid, string.Join("\n", back.Problems.Select(p => $"[{p.Rule}] {p.Where}: {p.Message}")));
        // Nothing was edited: the pages and the three locked boxes come back as they went out, in their places.
        var handedOver = JsonNode.Parse(Encoding.UTF8.GetString(sent["template.json"]))!;
        Assert.Equal(
            handedOver["pages"]!.AsArray().Select(p => p!["slug"]!.GetValue<string>()),
            back.Template!.Pages.OrderBy(p => p.SortOrder).Select(p => p.Slug));
        Assert.Equal(
            handedOver["pages"]!.AsArray().SelectMany(p => p!["blocks"]!.AsArray().Select(b => p!["slug"]!.GetValue<string>() + ":" + b!["type"]!.GetValue<string>())),
            back.Template.Pages.OrderBy(p => p.SortOrder).SelectMany(p => p.Blocks.OrderBy(b => b.SortOrder).Select(b => p.Slug + ":" + b.Type)));
        Assert.Equal(new[] { 1, 2, 3 },
            back.Template.Pages.SelectMany(p => p.Blocks).Where(b => b.Type == BuilderContract.HostSection).Select(b => (int)b.HostSectionId!).OrderBy(id => id).ToArray());
        Assert.Empty(back.NewImages(delivered));   // both pictures are recognized by content
    }

    private static Dictionary<string, byte[]> Entries(byte[] zip)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            files[entry.FullName] = copy.ToArray();
        }
        return files;
    }
}
