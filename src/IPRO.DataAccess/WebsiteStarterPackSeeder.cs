using System.Linq;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// 816 (decisions 89 and 92, 2026-12-30): the pages of the five starter packs (StarterPacks). The wording is the
// owner-approved proposal's (IPRO_Notes DOCS/STARTER_SETS_816_PROPOSAL.md): true of any business in the family, with
// no price, year, guarantee or licence in it. Block bodies are plain text (the public site encodes them).
//
// Put in once and recorded (SeedLedger.FixUps), as the older sets are since 683: a page changed or deleted in
// SuperAdmin -> Starter Content stays that way at the next release.
public static class WebsiteStarterPackSeeder
{
    public const string PagesStep = "starter-pages.packs-816";

    public static async Task SeedAsync(IPRODbContext db, Microsoft.Extensions.Logging.ILogger? logger = null) =>
        await SeedGuard.RunAsync(db, "WebsiteStarterPages_Packs", logger, async () =>
        {
            if ((await SeedLedger.RecordedAsync(db, SeedLedger.FixUps)).Contains(PagesStep)) return;
            SeedLedger.Record(db, SeedLedger.FixUps, new[] { PagesStep });
            var names = StarterPacks.All.Select(p => p.Name).ToList();
            if (!await db.WebsiteStarterPages.AnyAsync(p => names.Contains(p.BusinessType)))
            {
                AddHomeTrades(db);
                AddBuilding(db);
                AddOutdoor(db);
                AddHealth(db);
                AddCreative(db);
            }
            await db.SaveChangesAsync();
        });

    private static void AddHomeTrades(IPRODbContext db)
    {
        var pack = StarterPacks.All.First(p => p.Name == StarterPacks.HomeTrades);
        var services = "Repairs\nInstallations and replacements\nMaintenance and inspections";
        Add(db, pack,
            hero: ("Reliable help when something needs fixing.",
                "Tell us what is wrong. We will tell you plainly what it needs and when we can be there."),
            services: ("What we do", "The jobs we are called for most.", services),
            how: ("How a service call works",
                "You tell us what is happening. We tell you what we expect it involves and arrange a time. We do the work, explain what we found, and leave the place tidy."),
            close: ("Need someone to take a look?", "Tell us what is going on and we will get back to you."),
            servicesClose: ("Not sure what you need?", "Describe the problem and we will tell you whether it is something we do."),
            about: ("The people who come to your door.",
                "We are a local business that takes pride in work done properly. When you call us, you deal with the people who do the work. We turn up when we say we will and explain what we find in plain language."),
            expect: "A clear answer about whether we can help. A time we keep. The cost explained before the work starts. A tidy job when we leave.");
    }

    private static void AddBuilding(IPRODbContext db)
    {
        var pack = StarterPacks.All.First(p => p.Name == StarterPacks.Building);
        Add(db, pack,
            hero: ("Building and renovation work, done properly.",
                "Tell us about your project. We will come and look, talk it through, and give you a written quote."),
            services: ("What we build", "Work we take on.", "Renovations\nRepairs\nNew work"),
            how: ("How a project runs",
                "We start by looking at the job and listening to what you want. You get a written quote that says what is included. Once you agree, we schedule the work, keep you posted as it goes, and walk through it with you at the end."),
            close: ("Thinking about a project?", "Tell us what you have in mind and we will arrange a time to look at it."),
            servicesClose: ("Every job is different.", "Tell us about yours and we will say whether it is work we do."),
            about: ("Careful work, and straight answers.",
                "We take pride in building things that last. You deal with the people who do the work, from the first visit to the final walk-through."),
            expect: "A visit to see the job before we quote. A written quote that says what is included. A start date we keep you informed about. A tidy site at the end of each day.");
    }

    private static void AddOutdoor(IPRODbContext db)
    {
        var pack = StarterPacks.All.First(p => p.Name == StarterPacks.Outdoor);
        Add(db, pack,
            hero: ("Your property, looked after.",
                "Tell us what needs doing and how often. We will suggest a plan and give you a price."),
            services: ("What we look after", "One visit or a regular schedule.", "One-time jobs\nRegular visits\nSeasonal work"),
            how: ("How it works",
                "Tell us about your property and what you need. We give you a price for a single visit or a regular schedule. We come when we said we would, and the schedule can change as your needs do."),
            close: ("Want a price?", "Tell us about your property and we will get back to you."),
            servicesClose: ("Homes, businesses and rental properties.", "Tell us what you have and we will say how we can help."),
            about: ("Local, dependable, and easy to reach.",
                "We look after properties as if they were our own. You get the same people each time where we can manage it, and a quick answer when you call."),
            expect: "A price before we start. Visits on the days we agreed. A message if the weather changes the plan. Work you do not have to check.");
    }

    private static void AddHealth(IPRODbContext db)
    {
        var pack = StarterPacks.All.First(p => p.Name == StarterPacks.Health);
        Add(db, pack,
            hero: ("Welcome. We look forward to seeing you.",
                "Book a visit, ask a question, or find out what to expect the first time you come in."),
            services: ("What we offer", "Ask us if you do not see what you are looking for.", "First visits\nRegular appointments\nSomething specific? Ask us"),
            how: ("Your first visit",
                "Arrive a few minutes early so we can get to know you. Tell us what brings you in and anything we should know. We explain what we suggest before we begin, and you can ask questions at any point."),
            close: ("Ready to book?", "Choose a time that suits you, or tell us what you need and we will be in touch."),
            servicesClose: ("Not sure which appointment to book?", "Tell us what you have in mind and we will point you to the right one."),
            about: ("A friendly place where you are listened to.",
                "We want every visit to be a good one. We take the time to understand what you are looking for, explain your options plainly, and never rush you."),
            expect: "A warm welcome. Appointments that start on time. Clear answers to your questions. Your personal information kept private.");
    }

    private static void AddCreative(IPRODbContext db)
    {
        var pack = StarterPacks.All.First(p => p.Name == StarterPacks.Creative);
        Add(db, pack,
            hero: ("Let us make something you will be proud of.",
                "Tell us about your idea, your date and your budget. We will tell you how we would approach it."),
            services: ("What we do", "Large or small, one-off or ongoing.", "Projects\nEvents and occasions\nOngoing work"),
            how: ("How we work",
                "It starts with a conversation about what you have in mind. We send a proposal that says what is included and what it costs. Once you agree, we plan the details together and keep you posted until it is delivered."),
            close: ("Have something in mind?", "Tell us about it and we will get back to you with ideas."),
            servicesClose: ("Every project is its own.", "Tell us about yours."),
            about: ("We care about the details.",
                "We love what we do and it shows in the work. You deal with the people who make it, and we listen before we suggest anything."),
            expect: "A proposal that says what is included. Clear dates. A chance to review before anything is final. Replies that do not keep you waiting.");
    }

    // The six pages every pack has, in the menu's order (Tips, the pack's articles, is built as the Resources tree and
    // sits between Reviews and Contact), and the request page, which the buttons lead to and the menu leaves out.
    private static void Add(IPRODbContext db, StarterPacks.Pack pack,
        (string Heading, string Line) hero,
        (string Heading, string Line, string Lines) services,
        (string Heading, string Body) how,
        (string Heading, string Line) close,
        (string Heading, string Line) servicesClose,
        (string Line, string Body) about,
        string expect)
    {
        var requestUrl = "/" + pack.RequestSlug;
        db.WebsiteStarterPages.AddRange(
            Page(pack.Name, "Home", "home", true, true, 0,
                Block(WebsiteBlockTypes.Hero, hero.Heading, hero.Line, "", pack.RequestButton, requestUrl, 0),
                Block(WebsiteBlockTypes.Services, services.Heading, services.Line, services.Lines, "", "", 1),
                Block(WebsiteBlockTypes.Text, how.Heading, "", how.Body, "", "", 2),
                Block(WebsiteBlockTypes.CallToAction, close.Heading, close.Line, "", pack.RequestButton, requestUrl, 3)),
            Page(pack.Name, "Services", "services", false, true, 1,
                Block(WebsiteBlockTypes.Services, services.Heading, services.Line, services.Lines, "", "", 0),
                Block(WebsiteBlockTypes.CallToAction, servicesClose.Heading, servicesClose.Line, "", pack.RequestButton, requestUrl, 1)),
            Page(pack.Name, "About", "about", false, true, 2,
                Block(WebsiteBlockTypes.Text, "About us", about.Line, about.Body, "", "", 0),
                Block(WebsiteBlockTypes.Text, "What you can expect from us", "", expect, "", "", 1)),
            Page(pack.Name, "Reviews", ReviewsSlug, false, true, 3,
                Block(WebsiteBlockTypes.TestimonialForm, "What our customers say", "",
                    "Have we done work for you? We would be glad to hear how it went.", "", "", 0)),
            Page(pack.Name, "Contact", "contact", false, true, 5,
                Block(WebsiteBlockTypes.ContactForm, "Get in touch", "Call, email, or send a note below.",
                    "Tell us a little about what you need and the best way to reach you.", "Send message", "", 0)),
            RequestPage(pack));
    }

    // The request page. Its contact block is replaced by the pack's own form when a site is made; it stays a contact
    // block if that form was deactivated or deleted in SuperAdmin. Health, beauty and wellness also carries the online
    // booking section above it, which shows free times once Online Booking is switched on.
    private static WebsiteStarterPage RequestPage(StarterPacks.Pack pack)
    {
        // Its heading only: the form's own description says the rest, right beneath it.
        var form = Block(WebsiteBlockTypes.ContactForm, pack.RequestButton, "", "", pack.RequestButton, "", 1);
        return pack.Name == StarterPacks.Health
            ? Page(pack.Name, pack.RequestTitle, pack.RequestSlug, false, false, 6,
                Block(WebsiteBlockTypes.Booking, "Book a time", "Choose a time that suits you.", "", "", "", 0), form)
            : Page(pack.Name, pack.RequestTitle, pack.RequestSlug, false, false, 6, form);
    }

    public const string ReviewsSlug = "reviews";

    private static WebsiteStarterPage Page(string pack, string title, string slug, bool isHome, bool inMenu, int order, params WebsiteStarterBlock[] blocks) => new()
    {
        BusinessType = pack,
        Title = title,
        Slug = slug,
        NavigationLabel = title,
        MetaTitle = title,
        MetaDescription = string.Empty,
        IsHomePage = isHome,
        ShowInNavigation = inMenu,
        IsActive = true,
        SortOrder = order,
        Blocks = blocks.ToList()
    };

    private static WebsiteStarterBlock Block(string type, string heading, string subheading, string body, string buttonText, string buttonUrl, int order) => new()
    {
        BlockType = type,
        Heading = heading,
        Subheading = subheading,
        Body = body,
        ButtonText = buttonText,
        ButtonUrl = buttonUrl,
        SortOrder = order,
        IsVisible = true
    };
}
