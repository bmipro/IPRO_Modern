using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

public static class WebsiteStarterContentSeeder
{
    // Guarded by SeedGuard: this same check-then-insert shape, run by both apps against the same
    // shared database on every deploy, is what produced a duplicate-key crash elsewhere in this
    // seeder family on 2026-07-29. This table has no unique constraint, so an unguarded race here
    // would not crash -- it would silently double every starter page instead. See SeedGuard.
    public static async Task SeedAsync(IPRODbContext db, Microsoft.Extensions.Logging.ILogger? logger = null) =>
        await SeedGuard.RunAsync(db, "WebsiteStarterPages", logger, async () =>
        {
            // 683 (audit 2026-11-26, A03-13): done once and recorded (SeedLedger.FixUps), as the other seeders are.
            // It used to be decided from the rows at every start of either app: with every starter page deleted in
            // SuperAdmin, the next release brought the first sixteen back.
            if (await DoneBeforeAsync(db, BaseStep)) return;
            if (await db.WebsiteStarterPages.AnyAsync())
            {
                await db.SaveChangesAsync();   // already there (every database today): recorded as it stands
                return;
            }

            AddSet(db, "All", "your business", "professional services", new[]
            {
                "Personalized service", "Clear answers and practical support", "A convenient way to stay connected"
            });
            AddSet(db, "Insurance / Financial", "your financial future", "insurance and financial guidance", new[]
            {
                "Insurance planning", "Retirement and investment guidance", "Ongoing reviews and client support"
            });
            AddSet(db, "Mortgage", "your home financing goals", "mortgage advice and financing solutions", new[]
            {
                "First-time home buyers", "Renewals and refinancing", "Investment property financing"
            });
            AddSet(db, "Accountants", "your financial records and decisions", "accounting and business support", new[]
            {
                "Tax preparation and planning", "Bookkeeping and reporting", "Business advisory services"
            });

            await db.SaveChangesAsync();
        });

    // Nav v2: Services is retired from the default starter-page set (a future "Resources" nav
    // mechanism takes over that role) and replaced with Testimonials / Free Newsletter / Request
    // Meeting. Separately guarded from SeedAsync above -- that one is already fully seeded in
    // production and its body never runs again, so this needs its own one-time run.
    public static async Task SeedNavV2AdditionsAsync(IPRODbContext db, Microsoft.Extensions.Logging.ILogger? logger = null) =>
        await SeedGuard.RunAsync(db, "WebsiteStarterPages_NavV2", logger, async () =>
        {
            // 683 (audit 2026-11-26, A03-13): done once and recorded. It used to run again at any start that found no
            // page addressed "testimonials": deleting or re-addressing those pages in SuperAdmin brought twelve pages
            // back at the next release (a second Free Newsletter and Request Meeting for each business type) and
            // switched every Services page off again.
            if (await DoneBeforeAsync(db, NavV2Step)) return;
            // 683 (TODO 738 (16)): the Generic set has a Testimonials page of its own, so it is not a sign that this step
            // ran. On a new database where this step failed at the first start and the Generic step went through, the
            // next start took Generic's page as the mark, recorded this step as done and never added its twelve pages.
            if (await db.WebsiteStarterPages.AnyAsync(p => p.Slug == "testimonials" && p.BusinessType != StarterBusinessTypes.Generic))
            {
                await db.SaveChangesAsync();   // already there: recorded as it stands
                return;
            }

            foreach (var servicesPage in await db.WebsiteStarterPages.Where(p => p.Slug == "services").ToListAsync())
            {
                servicesPage.IsActive = false;
            }

            AddNavV2Set(db, "All", "your business", "professional services");
            AddNavV2Set(db, "Insurance / Financial", "your financial future", "insurance and financial guidance");
            AddNavV2Set(db, "Mortgage", "your home financing goals", "mortgage advice and financing solutions");
            AddNavV2Set(db, "Accountants", "your financial records and decisions", "accounting and business support");

            await db.SaveChangesAsync();
        });

    // 495 (2026-09-18): the Generic edition's own starter pages. 494 made Generic a business type that
    // took the shared "All" set, but that set was only ever a fallback -- its home page reads
    // "Professional professional services with responsive, personal service", because the vertical's
    // name is substituted into a sentence that already says "professional". These six are written for
    // ANY professional-service business and read as finished on day one. Same slugs as every other
    // set, so for a Generic adviser they take the place of the shared pages (exact business type wins)
    // and the Request Meeting page still receives the shared meeting form at provisioning.
    //
    // Its own guard and its own existence check, like SeedNavV2AdditionsAsync: SeedAsync above ran in
    // production long ago and its body never runs again. Block bodies are plain text (the public
    // site encodes them); only articles carry markup. Editable afterwards under SuperAdmin ->
    // Starter Content.
    public static async Task SeedGenericEditionAsync(IPRODbContext db, Microsoft.Extensions.Logging.ILogger? logger = null) =>
        await SeedGuard.RunAsync(db, "WebsiteStarterPages_Generic", logger, async () =>
        {
            const string generic = StarterBusinessTypes.Generic;
            // 683 (audit 2026-11-26, A03-13): done once and recorded. It used to run again at any start that found no
            // Generic page, so a Generic set deleted in SuperAdmin came back at the next release.
            if (await DoneBeforeAsync(db, GenericStep)) return;
            if (await db.WebsiteStarterPages.AnyAsync(p => p.BusinessType == generic))
            {
                await db.SaveChangesAsync();   // already there: recorded as it stands
                return;
            }

            db.WebsiteStarterPages.AddRange(
                Page(generic, "Home", "home", true, 0,
                    Block(WebsiteBlockTypes.Hero, "Good work starts with a conversation.",
                        "Tell us what you need. We will listen, give you a straight answer, and look after it properly.",
                        "", "Get in touch", "/contact", 0),
                    Block(WebsiteBlockTypes.Services, "How we can help", "Practical help, shaped around what you actually need.",
                        "Clear advice you can act on\nWork delivered when we said it would be\nA real person who knows your situation", "", "", 1),
                    Block(WebsiteBlockTypes.Text, "How we work", "Simple, and the same every time.",
                        "First we listen, so we understand what you need and why it matters. Then we tell you plainly what we recommend, what it involves and what it will cost. Then we do the work, keep you posted as it moves along, and stay in touch afterwards.",
                        "", "", 2),
                    Block(WebsiteBlockTypes.CallToAction, "Ready to talk it through?",
                        "Tell us what you are working on and we will suggest a sensible next step.", "", "Request a meeting", "/request-meeting", 3)),
                Page(generic, "About", "about", false, 1,
                    Block(WebsiteBlockTypes.Text, "About us", "Experienced, approachable, and easy to reach.",
                        "We take pride in doing careful work for people we enjoy working with. Clients come to us because they want something done properly, explained in plain language, and finished when promised. That is what we set out to do, every time.",
                        "", "", 0),
                    Block(WebsiteBlockTypes.Text, "What you can expect from us", "A few things we hold ourselves to.",
                        "We return calls and messages promptly. We tell you what something will involve before we begin. We say so when something is outside what we do, and point you to someone who can help. And we treat your information as confidential, always.",
                        "", "", 1)),
                Page(generic, "Testimonials", "testimonials", false, 2,
                    Block(WebsiteBlockTypes.TestimonialForm, "What our clients say", "Kind words from people we have worked with.",
                        "Have we worked together? We would be glad to hear how it went.", "", "", 0)),
                Page(generic, "Contact", "contact", false, 3,
                    Block(WebsiteBlockTypes.ContactForm, "Get in touch", "Call, email, or send a note below.",
                        "Tell us a little about what you need and the best way to reach you. We will get back to you shortly.", "Send message", "", 0)),
                Page(generic, "Free Newsletter", "free-newsletter", false, 4,
                    Block(WebsiteBlockTypes.NewsletterSignup, "Stay in the loop", "Short, useful updates, only now and then.",
                        "Sign up for our free newsletter. Practical tips and news from us, and you can unsubscribe at any time.", "", "", 0)),
                Page(generic, "Request Meeting", "request-meeting", false, 5,
                    Block(WebsiteBlockTypes.ContactForm, "Request a meeting", "Book a time to talk through what you need.",
                        "Share a few details and we will follow up to find a time that works.", "Request a meeting", "", 0)));

            await db.SaveChangesAsync();
        });

    // 683 (audit 2026-11-26, A03-13): the names the three steps are recorded under (SeedLedger.FixUps).
    public const string BaseStep = "starter-pages.base";
    public const string NavV2Step = "starter-pages.nav-v2";
    public const string GenericStep = "starter-pages.generic";

    // True when this step was recorded at an earlier start. Otherwise the record is added here and written by the
    // step's own save, together with its pages (or alone, when the pages were already there).
    private static async Task<bool> DoneBeforeAsync(IPRODbContext db, string step)
    {
        if ((await SeedLedger.RecordedAsync(db, SeedLedger.FixUps)).Contains(step)) return true;
        SeedLedger.Record(db, SeedLedger.FixUps, new[] { step });
        return false;
    }

    private static void AddNavV2Set(IPRODbContext db, string businessType, string goal, string serviceDescription)
    {
        db.WebsiteStarterPages.AddRange(
            Page(businessType, "Testimonials", "testimonials", false, 2,
                Block(WebsiteBlockTypes.TestimonialForm, "What clients say", $"Real feedback from people we've helped with {goal}.", "Have you worked with us? We would love to hear about your experience.", "", "", 0)),
            Page(businessType, "Free Newsletter", "free-newsletter", false, 4,
                Block(WebsiteBlockTypes.NewsletterSignup, "Stay in the loop", "Get occasional updates on topics that matter to you.", $"Sign up for our free newsletter covering {serviceDescription} and more.", "", "", 0)),
            Page(businessType, "Request Meeting", "request-meeting", false, 5,
                Block(WebsiteBlockTypes.ContactForm, "Request a meeting", $"Book time to talk through {goal}.", "Share a few details and we will follow up to find a time that works.", "Request a meeting", "", 0)));
    }

    private static void AddSet(IPRODbContext db, string businessType, string goal, string serviceDescription, string[] services)
    {
        db.WebsiteStarterPages.AddRange(
            Page(businessType, "Home", "home", true, 0,
                Block(WebsiteBlockTypes.Hero, $"Build confidence in {goal}", $"Professional {serviceDescription} with responsive, personal service.", "", "Contact us", "/contact", 0),
                Block(WebsiteBlockTypes.Services, "How we can help", "Solutions designed around your needs.", string.Join("\n", services), "", "", 1),
                Block(WebsiteBlockTypes.CallToAction, "Ready to start a conversation?", "Tell us what you are working toward and we will help you identify the next step.", "", "Get in touch", "/contact", 2)),
            Page(businessType, "About", "about", false, 1,
                Block(WebsiteBlockTypes.Text, "A relationship built around your needs", "Professional guidance should feel clear, useful, and personal.", "We take time to understand your priorities, explain your options, and stay connected as your needs change.", "", "", 0)),
            Page(businessType, "Services", "services", false, 2,
                Block(WebsiteBlockTypes.Services, "Services", $"Explore our {serviceDescription}.", string.Join("\n", services), "", "", 0),
                Block(WebsiteBlockTypes.CallToAction, "Need something specific?", "Contact us to discuss a solution designed for your situation.", "", "Contact us", "/contact", 1)),
            Page(businessType, "Contact", "contact", false, 3,
                Block(WebsiteBlockTypes.ContactForm, "Let us connect", "Send an email or call to begin the conversation.", "We look forward to learning more about your goals.", "Send an email", "", 0)));
    }

    private static WebsiteStarterPage Page(string businessType, string title, string slug, bool isHome, int order, params WebsiteStarterBlock[] blocks) => new()
    {
        BusinessType = businessType,
        Title = title,
        Slug = slug,
        NavigationLabel = title,
        MetaTitle = title,
        MetaDescription = $"{title} - professional service and support.",
        IsHomePage = isHome,
        ShowInNavigation = true,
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
