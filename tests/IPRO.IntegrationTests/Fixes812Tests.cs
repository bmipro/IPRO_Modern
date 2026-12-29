using System;
using System.Collections.Generic;
using System.IO;
using IPRO.Business.SiteImport;
using IPRO.Entities;
using Xunit;

namespace IPRO.IntegrationTests;

// 812: what the owner's staging test and the first staging walk found on 2026-12-29, after the 811 batch.
//  - The announcement bar switched on under My Website was not drawn in the builder. iPro now sends it with a
//    session's look (BuilderBeta.Announcement); the builder draws it above the header and never sends it back.
//  - The portal's page preview never drew a Blog section (the live site did).
//  - One word for the builder's kept copies: History, the name of the builder's own tab.
public class Fixes812Tests
{
    private static AgentWebsite Site(WebsiteAnnouncementBar bar) => new()
    {
        HeaderSettingsJson = new WebsiteHeaderSettings { Announcement = bar }.ToJson()
    };

    [Fact]
    public void The_announcement_bar_travels_with_the_look_when_the_site_shows_one()
    {
        var sent = BuilderBeta.Announcement(Site(new WebsiteAnnouncementBar
        {
            Enabled = true, Message = "Closed December 25 and 26", LinkText = "See our hours", LinkUrl = "/contact", Style = "dark", Dismissible = false
        }));

        Assert.NotNull(sent);
        Assert.Equal("Closed December 25 and 26", sent!["text"]);
        Assert.Equal("See our hours", sent["linkText"]);
        Assert.Equal("dark", sent["style"]);
        Assert.Equal(false, sent["canClose"]);
        // The link's address stays in iPro: the builder draws words, not a link.
        Assert.Equal(new[] { "canClose", "linkText", "style", "text" }, Sorted(sent.Keys));
    }

    [Fact]
    public void A_link_with_no_address_sends_no_link_words()
    {
        var sent = BuilderBeta.Announcement(Site(new WebsiteAnnouncementBar { Enabled = true, Message = "Hello", LinkText = "More", LinkUrl = "" }));
        Assert.Equal(string.Empty, sent!["linkText"]);
        Assert.Equal("theme", sent["style"]);
        Assert.Equal(true, sent["canClose"]);
    }

    [Fact]
    public void No_bar_is_sent_when_it_is_off_or_has_nothing_to_say()
    {
        Assert.Null(BuilderBeta.Announcement(Site(new WebsiteAnnouncementBar { Enabled = false, Message = "Hello" })));
        Assert.Null(BuilderBeta.Announcement(Site(new WebsiteAnnouncementBar { Enabled = true, Message = "   " })));
        Assert.Null(BuilderBeta.Announcement(new AgentWebsite()));
        // The look itself never carries it: only a session's answer adds it, after asking the package.
        Assert.False(BuilderBeta.Look(Site(new WebsiteAnnouncementBar { Enabled = true, Message = "Hello" })).ContainsKey("announcement"));
    }

    [Fact]
    public void A_session_sends_the_bar_under_the_live_sites_three_conditions()
    {
        var api = File.ReadAllText(FindRepoFile(@"src\IPRO.Web\Controllers\BuilderApiController.cs"));
        Assert.Contains("var announcement = BuilderBeta.Announcement(granted.Site);", api);
        Assert.Contains("if (announcement != null && await _entitlements.HasAccessAsync(agent.Id, PackageFeatureCodes.AnnouncementBar)) look[\"announcement\"] = announcement;", api);
        // The same feature code the live site asks.
        var live = File.ReadAllText(FindRepoFile(@"src\IPRO.Web\Controllers\PublicWebsiteController.cs"));
        Assert.Contains("_entitlements.HasAccessAsync(website.AgentUserId, PackageFeatureCodes.AnnouncementBar)", live);
        // An import leaves the bar alone, so nothing needs to come back.
        var contract = File.ReadAllText(FindRepoFile(@"DOCS\TEMPLATE_BUILDER_CONTRACT.md"));
        Assert.Contains("`announcement` (`{ text, linkText, style, canClose }`", contract);
        Assert.Contains("nothing of it travels back", contract);
    }

    [Fact]
    public void The_page_preview_fills_a_blog_section_as_the_live_site_does()
    {
        var pages = File.ReadAllText(FindRepoFile(@"src\IPRO.Web\Controllers\WebsitePagesController.cs"));
        var model = pages[pages.IndexOf("private async Task<PublicWebsiteViewModel> BuildPreviewViewModelAsync(WebsitePage page)", StringComparison.Ordinal)..];
        model = model[..model.IndexOf("\n    }", StringComparison.Ordinal)];
        Assert.Contains("BlogByBlockId = await IPRO.Web.Infrastructure.BlogBuilder.BuildAsync(_db, AgentId, page, 0),", model);
        // Every kind of section the preview's sibling fills (the Design page's view) is filled here too.
        foreach (var filled in new[] { "PollResultsByBlockId", "PollVoteByBlockId", "FormsByBlockId", "DidYouKnowByBlockId", "ArticleContentByBlockId", "BlogByBlockId", "Booking", "PictureDescriptions" })
            Assert.Contains(filled + " = ", model);
    }

    [Fact]
    public void The_builders_kept_copies_are_called_History_everywhere_the_adviser_reads()
    {
        var card = File.ReadAllText(FindRepoFile(@"src\IPRO.Web\Views\Website\_BuilderBetaCard.cshtml"));
        Assert.Contains("under History", card);
        Assert.DoesNotContain("under Versions", card);
        var guide = File.ReadAllText(FindRepoFile(@"DOCS\04_WEBSITE_BUILDER.md"));
        Assert.DoesNotContain("under Versions", guide);
        Assert.DoesNotContain("under **Versions**", guide);
    }

    private static string[] Sorted(IEnumerable<string> keys)
    {
        var list = new List<string>(keys);
        list.Sort(StringComparer.Ordinal);
        return list.ToArray();
    }

    private static string FindRepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return Path.Combine(dir!, relative);
    }
}
