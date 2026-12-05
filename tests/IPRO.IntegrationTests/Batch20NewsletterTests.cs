using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 20, group E: newsletters, sign-up confirmations and portal helpers.
// L01-07  mailto: and tel: links survive the sanitiser; javascript:, data: and the like still do not.
// L01-08  a copied newsletter keeps its banner, edition and sidebar buttons.
// L01-09  a sidebar button naming one of the adviser's own pages leads to that page on the adviser's site.
// L01-17  a late or repeated delivery report never moves a recipient's status backwards.
// L01-21  a confirmation whose save fails is not used up: the same link works again.
// W11-13  a rate-limit refusal is logged as a warning, once per action, visitor and quiet period.
// W11-15  the Did You Know teaser drops multi-line tags and the words of <style> and <script> blocks.
// (W11-06 was already fixed in batch 18: DownloadAsync answers null for a missing file, W02-18 / W03-22.)
public class Batch20NewsletterTests
{
    // ============================================================================================ L01-07 ==

    [Fact]
    public void Email_and_phone_links_survive_the_sanitiser()
    {
        var html = HtmlContentSanitizer.Sanitize(
            "<p><a href=\"mailto:jane.b20@example.com\">Email me</a> or <a href=\"tel:+14165550100\">call me</a>.</p>");

        Assert.Contains("href=\"mailto:jane.b20@example.com\"", html);
        Assert.Contains("href=\"tel:+14165550100\"", html);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("file:///c:/windows/win.ini")]
    public void Other_schemes_are_still_removed(string href)
    {
        var html = HtmlContentSanitizer.Sanitize($"<p><a href=\"{href}\">Click</a></p>");

        Assert.DoesNotContain(href.Split(':')[0] + ":", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Click", html);
    }

    // ============================================================================================ L01-08 ==

    [Fact]
    public async Task A_copied_newsletter_keeps_its_banner_edition_and_sidebar_buttons()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agent = await SeedAgentAsync(db);
        var ctas = NewsLetterSidebarCtas.ToJson(new List<NewsLetterCta> { new() { Label = "Book a call", Url = "/contact", SortOrder = 0 } });
        var source = new NewsLetter
        {
            AgentUserId = agent.Id, Subject = "Spring news", HtmlBody = "<p>News</p>",
            BannerUrl = "/uploads/b20-banner.png", Edition = "Spring 2027", SidebarCtasJson = ctas
        };
        db.NewsLetters.Add(source);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var copy = await Service(db).DuplicateAsync(source.Id, agent.Id);

        Assert.NotNull(copy);
        db.ChangeTracker.Clear();
        var saved = await db.NewsLetters.AsNoTracking().SingleAsync(n => n.Id == copy!.Id);
        Assert.Equal("Spring news (copy)", saved.Subject);
        Assert.Equal("/uploads/b20-banner.png", saved.BannerUrl);
        Assert.Equal("Spring 2027", saved.Edition);
        Assert.Equal(ctas, saved.SidebarCtasJson);
        Assert.Equal(NewsLetterStatus.Draft, saved.Status);
    }

    // ============================================================================================ L01-09 ==

    [Fact]
    public void A_sidebar_button_to_an_own_page_leads_to_that_page_on_the_advisers_site()
    {
        var agent = new AgentUser { FirstName = "Riley", LastName = "Hart", Email = "riley.b20@example.com", DomainName = "b20-hart" };
        var ctas = new List<NewsLetterCta>
        {
            new() { Label = "Contact me", Url = "/contact", SortOrder = 0 },
            new() { Label = "Read more", Url = "https://www.example.org/guide", SortOrder = 1 }
        };

        var html = NewsletterHtmlComposer.Wrap(new NewsLetter { Edition = "Spring 2027", HtmlBody = "<p>News</p>" }, agent,
            "https://app.example.test", sidebarCtas: ctas, siteHost: "www.example.com");

        Assert.Contains("href=\"https://www.example.com/contact\"", html);
        Assert.DoesNotContain("href=\"/contact\"", html);
        // A full address is used as it is.
        Assert.Contains("href=\"https://www.example.org/guide\"", html);
    }

    [Fact]
    public void Only_an_own_page_path_is_given_the_site_address()
    {
        Assert.Equal("https://www.example.com/contact", NewsletterHtmlComposer.CtaHref("/contact", "https://www.example.com"));
        Assert.Equal("https://www.example.org/x", NewsletterHtmlComposer.CtaHref("https://www.example.org/x", "https://www.example.com"));
        // "//other-site" is another site's address, never a page of this one.
        Assert.Equal("//other.example.net", NewsletterHtmlComposer.CtaHref("//other.example.net", "https://www.example.com"));
        // No site address known: the path stays as it was.
        Assert.Equal("/contact", NewsletterHtmlComposer.CtaHref("/contact", null));
    }

    // ============================================================================================ L01-17 ==

    [Fact]
    public void A_status_only_moves_forward()
    {
        Assert.False(NewsLetterService.MovesForward(NewsLetterRecipientStatus.Opened, NewsLetterRecipientStatus.Delivered));
        Assert.False(NewsLetterService.MovesForward(NewsLetterRecipientStatus.Clicked, NewsLetterRecipientStatus.Opened));
        Assert.False(NewsLetterService.MovesForward(NewsLetterRecipientStatus.Delivered, NewsLetterRecipientStatus.Deferred));
        Assert.False(NewsLetterService.MovesForward(NewsLetterRecipientStatus.Unsubscribed, NewsLetterRecipientStatus.Bounced));
        Assert.False(NewsLetterService.MovesForward(NewsLetterRecipientStatus.Bounced, NewsLetterRecipientStatus.Opened));
        Assert.True(NewsLetterService.MovesForward(NewsLetterRecipientStatus.Sent, NewsLetterRecipientStatus.Delivered));
        Assert.True(NewsLetterService.MovesForward(NewsLetterRecipientStatus.Deferred, NewsLetterRecipientStatus.Delivered));
        Assert.True(NewsLetterService.MovesForward(NewsLetterRecipientStatus.Delivered, NewsLetterRecipientStatus.Bounced));
        Assert.True(NewsLetterService.MovesForward(NewsLetterRecipientStatus.Delivered, NewsLetterRecipientStatus.Opened));
        Assert.True(NewsLetterService.MovesForward(NewsLetterRecipientStatus.Bounced, NewsLetterRecipientStatus.Unsubscribed));
    }

    [Fact]
    public async Task A_late_delivered_or_deferred_report_does_not_demote_a_reader_who_opened()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agent = await SeedAgentAsync(db);
        var newsletter = new NewsLetter { AgentUserId = agent.Id, Subject = "S", HtmlBody = "<p>x</p>" };
        db.NewsLetters.Add(newsletter);
        await db.SaveChangesAsync();
        var openedAt = DateTime.UtcNow.AddMinutes(-5);
        var recipient = new NewsLetterRecipient
        {
            NewsLetterId = newsletter.Id, Email = "reader.b20@example.test", RecipientName = "Reader",
            Status = NewsLetterRecipientStatus.Opened, SentAt = openedAt.AddMinutes(-1), OpenedAt = openedAt,
            UnsubscribeToken = Guid.NewGuid().ToString("N"), TrackingToken = Guid.NewGuid().ToString("N")
        };
        db.NewsLetterRecipients.Add(recipient);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = Service(db);

        await service.RecordRecipientEventAsync(recipient.Id, "delivered", null, null, DateTime.UtcNow);
        Assert.Equal(NewsLetterRecipientStatus.Opened, await RecipientStatusAsync(db, recipient.Id));
        await service.RecordRecipientEventAsync(recipient.Id, "deferred", null, "mailbox busy", DateTime.UtcNow);
        Assert.Equal(NewsLetterRecipientStatus.Opened, await RecipientStatusAsync(db, recipient.Id));
        await service.RecordRecipientEventAsync(recipient.Id, "click", null, null, DateTime.UtcNow);
        Assert.Equal(NewsLetterRecipientStatus.Clicked, await RecipientStatusAsync(db, recipient.Id));
        await service.RecordRecipientEventAsync(recipient.Id, "open", null, null, DateTime.UtcNow);
        Assert.Equal(NewsLetterRecipientStatus.Clicked, await RecipientStatusAsync(db, recipient.Id));

        var row = await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.Id == recipient.Id);
        Assert.NotNull(row.DeliveredAt);        // the report itself is still recorded
        Assert.Equal(string.Empty, row.FailureReason);   // the deferral that did not apply left no reason behind
    }

    [Fact]
    public async Task A_late_delivered_report_does_not_demote_a_drip_email_that_was_clicked()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agent = await SeedAgentAsync(db);
        var client = new Client { AgentUserId = agent.Id, FirstName = "Dana", LastName = "Brook", Email = "dana.b20@example.test", Country = "Canada" };
        var campaign = new DripCampaign { AgentUserId = agent.Id, Name = "Welcome" };
        db.AddRange(client, campaign);
        await db.SaveChangesAsync();
        var step = new DripCampaignStep { DripCampaignId = campaign.Id, Subject = "Step 1", HtmlBody = "<p>x</p>" };
        db.Add(step);
        await db.SaveChangesAsync();
        var enrollment = new DripCampaignEnrollment
        {
            AgentUserId = agent.Id, DripCampaignId = campaign.Id, ClientId = client.Id, Status = DripCampaignEnrollmentStatus.Active
        };
        db.Add(enrollment);
        await db.SaveChangesAsync();
        var stepSend = new DripCampaignStepSend
        {
            DripCampaignEnrollmentId = enrollment.Id, DripCampaignStepId = step.Id, Email = client.Email,
            Status = NewsLetterRecipientStatus.Clicked, ClickedAt = DateTime.UtcNow.AddMinutes(-3), OpenedAt = DateTime.UtcNow.AddMinutes(-3)
        };
        db.Add(stepSend);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Service(db).RecordDripStepEventAsync(stepSend.Id, "delivered", null, null, DateTime.UtcNow);
        await Service(db).RecordDripStepEventAsync(stepSend.Id, "deferred", null, "mailbox busy", DateTime.UtcNow);

        db.ChangeTracker.Clear();
        var row = await db.DripCampaignStepSends.AsNoTracking().SingleAsync(s => s.Id == stepSend.Id);
        Assert.Equal(NewsLetterRecipientStatus.Clicked, row.Status);
        Assert.NotNull(row.DeliveredAt);
    }

    // ============================================================================================ L01-21 ==

    [Fact]
    public async Task A_confirmation_whose_save_fails_is_not_used_up_and_the_same_link_works_again()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agent = await SeedAgentAsync(db);
        // Unsubscribed earlier, so the click goes through the consent service's resubscribe (which fails below).
        var client = new Client
        {
            AgentUserId = agent.Id, FirstName = "Sam", LastName = "Lake", Email = "sam.b20@example.test", Country = "Canada",
            EmailOptOutAt = DateTime.UtcNow.AddDays(-3), EmailOptOutSource = "link"
        };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var now = DateTime.UtcNow;
        var token = SignupConfirmations.NewToken();
        var confirmation = new EmailSignupConfirmation
        {
            AgentUserId = agent.Id, ClientId = client.Id, Kind = EmailSignupKinds.Newsletter,
            TokenHash = SignupConfirmations.HashToken(token), SentToHash = SignupConfirmations.AddressKey(client.Email),
            SourceDomain = "site.example.test", CreatedAt = now, ExpiresAt = now.AddDays(SignupConfirmations.LinkDays)
        };
        db.EmailSignupConfirmations.Add(confirmation);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // The press fails half-way (a database blip while saving the subscription).
        var first = await SignupConfirmations.FindAsync(db, token, now);
        Assert.NotNull(first);
        await Assert.ThrowsAsync<NotSupportedException>(() => SignupConfirmations.ConfirmAsync(db, new FailingConsent(), first!, now));

        db.ChangeTracker.Clear();
        Assert.Null((await db.EmailSignupConfirmations.AsNoTracking().SingleAsync(c => c.Id == confirmation.Id)).ConfirmedAt);
        Assert.False((await db.Clients.AsNoTracking().SingleAsync(c => c.Id == client.Id)).IsNewsletterSubscribed);

        // The person presses again: subscribed, not "already confirmed".
        var again = await SignupConfirmations.FindAsync(db, token, now);
        Assert.Equal(SignupConfirmations.Outcome.Subscribed, await SignupConfirmations.ConfirmAsync(db, RealConsent(db), again!, now));
        db.ChangeTracker.Clear();
        var subscribed = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == client.Id);
        Assert.True(subscribed.IsNewsletterSubscribed);
        Assert.Null(subscribed.EmailOptOutAt);
        Assert.NotNull((await db.EmailSignupConfirmations.AsNoTracking().SingleAsync(c => c.Id == confirmation.Id)).ConfirmedAt);
    }

    // ============================================================================================ W11-13 ==

    [Fact]
    public void A_refusal_is_logged_once_per_action_visitor_and_quiet_period()
    {
        var key = "IPRO.Web.Controllers.AccountController.Login 203.0.113." + Guid.NewGuid().ToString("N")[..6];
        var other = key + "-other";
        var at = new DateTime(2026, 12, 4, 15, 0, 0, DateTimeKind.Utc);

        Assert.True(EndpointRateLimits.FirstRefusalInQuietPeriod(key, at));
        Assert.False(EndpointRateLimits.FirstRefusalInQuietPeriod(key, at.AddSeconds(1)));
        Assert.False(EndpointRateLimits.FirstRefusalInQuietPeriod(key, at.AddMinutes(59)));
        Assert.True(EndpointRateLimits.FirstRefusalInQuietPeriod(other, at.AddSeconds(2)));
        Assert.True(EndpointRateLimits.FirstRefusalInQuietPeriod(key, at + EndpointRateLimits.RefusalLogQuiet));
    }

    [Fact]
    public void A_refusal_is_logged_at_a_level_production_keeps()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IPRO.Web", "Infrastructure", "EndpointRateLimits.cs"));

        Assert.Contains(".LogWarning(\"Rate limit reached: {Method} {Path} for {Action} from {Visitor}\",", source);
        Assert.DoesNotContain("LogInformation", source);
        Assert.Contains("if (FirstRefusalInQuietPeriod(action + \" \" + visitor, DateTime.UtcNow))", source);
    }

    // ============================================================================================ W11-15 ==

    [Fact]
    public void The_teaser_drops_multi_line_tags_and_style_and_script_blocks()
    {
        var block = new WebsiteContentBlock
        {
            Id = 1,
            BlockType = WebsiteBlockTypes.DidYouKnow,
            IsVisible = true,
            SettingsJson = new WebsiteDidYouKnowSettings { ArticleIds = { 9 } }.ToJson()
        };
        var article = new Article
        {
            Id = 9,
            Title = "Plan ahead",
            IsPublished = true,
            Content = "<style>\r\np.MsoNormal { margin: 0; color: red; }\r\n</style><SCRIPT type=\"text/javascript\">var tracked = 1;</SCRIPT>"
                + "<span\r\n style=\"font-family:Calibri\">Plan ahead</span><p>Save tax every year.</p>"
        };

        var teaser = Assert.Single(DidYouKnowBuilder.Build(new[] { block }, new[] { article })[1].Teasers);

        Assert.Equal("Plan ahead Save tax every year.", teaser.Excerpt);
    }

    // ================================================================================================ helpers ==

    private static NewsLetterService Service(IPRODbContext db) => new(new UnitOfWork(db), new FailingConsent(), db);

    private static EmailConsentService RealConsent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static async Task<NewsLetterRecipientStatus> RecipientStatusAsync(IPRODbContext db, int id)
    {
        db.ChangeTracker.Clear();
        return (await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.Id == id)).Status;
    }

    private static async Task<AgentUser> SeedAgentAsync(IPRODbContext db)
    {
        var agent = new AgentUser
        {
            UserName = $"b20e-{Guid.NewGuid():N}"[..20],
            Email = $"b20e-{Guid.NewGuid():N}"[..14] + "@example.test",
            FirstName = "Batch", LastName = "Twenty",
            DomainName = $"b20e-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario"
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent;
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    // Every send-side call is refused; ResubscribeAsync fails the way a database blip would.
    private sealed class FailingConsent : IEmailConsentService
    {
        public bool IsSuppressed(Client client, EmailChannel channel, bool designSurvivesOptOut = false) => false;
        public Task<SuppressionResult> SuppressAllAsync(Client client, string source) => throw new NotSupportedException();
        public Task ResubscribeAsync(Client client) => throw new NotSupportedException();
        public bool LiftBounceSuppression(Client client) => throw new NotSupportedException();
        public Task<int> CancelSuppressedDripEnrollmentsAsync(int batchLimit = 500) => Task.FromResult(0);
        public Task<string> GetOrCreateTokenAsync(Client client) => Task.FromResult("tok");
        public string BuildPreferencesUrl(string token) => $"https://example.test/prefs/{token}";
    }
}
