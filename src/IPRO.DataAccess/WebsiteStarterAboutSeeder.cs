using System.Linq;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.DataAccess;

// 820 (the owner's staging try, 2026-12-30: "add a call to action for all the About pages, without it it looks
// empty"). Every starter set's About page ended on a paragraph of text. Each now ends with a short invitation and a
// button: a trade's own request page for the five starter packs (816), Contact for every other set.
//
// It is put in ONCE (SeedLedger.FixUps) for the starter pages that are there at that start, the packs and the older
// sets alike, and only where an About page has no call to action of its own: what SuperAdmin wrote stays, and one
// SuperAdmin removes afterwards stays removed. It changes what a NEW website starts with. No website that already
// exists is touched.
public static class WebsiteStarterAboutSeeder
{
    public const string Step = "starter-pages.about-cta-820";

    public static async Task SeedAsync(IPRODbContext db, ILogger? logger = null) =>
        await SeedGuard.RunAsync(db, "WebsiteStarterPages_AboutCta", logger, async () =>
        {
            if ((await SeedLedger.RecordedAsync(db, SeedLedger.FixUps)).Contains(Step)) return;
            SeedLedger.Record(db, SeedLedger.FixUps, new[] { Step });
            var pages = await db.WebsiteStarterPages.Include(p => p.Blocks).Where(p => p.Slug == "about").ToListAsync();
            foreach (var page in pages)
            {
                if (page.Blocks.Any(b => b.BlockType == WebsiteBlockTypes.CallToAction)) continue;
                var words = For(page.BusinessType);
                page.Blocks.Add(new WebsiteStarterBlock
                {
                    BlockType = WebsiteBlockTypes.CallToAction,
                    Heading = words.Heading,
                    Subheading = words.Line,
                    Body = string.Empty,
                    ButtonText = words.Button,
                    ButtonUrl = words.Url,
                    SortOrder = page.Blocks.Count == 0 ? 0 : page.Blocks.Max(b => b.SortOrder) + 1,
                    IsVisible = true,
                });
            }
            await db.SaveChangesAsync();
        });

    // The invitation for one starter set. A pack's button is its own request button and leads to its request page;
    // every other set's leads to Contact, the one page each of them has.
    public static (string Heading, string Line, string Button, string Url) For(string businessType)
    {
        var pack = StarterPacks.All.FirstOrDefault(p => p.Name == businessType);
        if (pack == null) return ("Want to talk it over?", "Tell us what you need and we will get back to you.", "Contact us", "/contact");
        var (heading, line) = pack.Name switch
        {
            StarterPacks.HomeTrades => ("Something not working?", "Tell us about it and we will get back to you."),
            StarterPacks.Building => ("Have a project in mind?", "Tell us about it and we will arrange a time to look."),
            StarterPacks.Outdoor => ("Want your property looked after?", "Tell us what you need and we will send you a price."),
            StarterPacks.Health => ("Come and see us.", "Book a visit, or ask us a question first."),
            _ => ("Want to work together?", "Tell us what you have in mind."),
        };
        return (heading, line, pack.RequestButton, "/" + pack.RequestSlug);
    }
}
