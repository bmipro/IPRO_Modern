using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 22, group E: page loads and small correctness fixes. Screens that loaded whole rows
// (or whole books) to show a few columns (W02-15, W02-16, W02-17, W08-21, W11-14), home page prices rounded to whole
// dollars and a fixed year (W10-19), a startup lock that gave up at 30 seconds (W10-14), a seeder skip that left no
// trace (D02-16), dead catalogue blocks (W11-16), a wrong comment (D01-19) and a dead invoice-number method (U01-18).
public class Batch22PagesTests
{
    // ---- W02-15: the Dashboard's newsletter count and money glance -------------------------------------

    [Fact]
    public async Task The_newsletter_card_counts_the_advisers_own_newsletters_in_the_database()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22nl");
        var otherAgentId = await SeedAgentAsync(db, "b22nl2");
        for (var i = 0; i < 3; i++)
            db.NewsLetters.Add(new NewsLetter { AgentUserId = agentId, Subject = $"Issue {i}", HtmlBody = "<p>" + new string('x', 5000) + "</p>" });
        db.NewsLetters.Add(new NewsLetter { AgentUserId = otherAgentId, Subject = "Not theirs", HtmlBody = "<p>x</p>" });
        await db.SaveChangesAsync();

        Assert.Equal(3, await DashboardController.NewsletterCountAsync(db, agentId));
    }

    [Fact]
    public void The_dashboard_counts_newsletters_without_loading_them()
    {
        var controller = Read(@"src\IPRO.Web\Controllers\DashboardController.cs");
        Assert.Contains("ViewBag.NewsletterCount = await NewsletterCountAsync(_db, agentId);", controller);
        Assert.DoesNotContain("_newsletters.GetByAgentAsync(agentId)).Count()", controller);
        Assert.Contains("var glanceInvoices = await GlanceInvoicesAsync(_db, agentId);", controller);
    }

    [Fact]
    public async Task The_money_glance_reads_only_its_columns_and_the_numbers_stay_the_same()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22gl");
        var clientId = await SeedClientAsync(db, agentId, "Ava", "Example", "");
        var today = new DateTime(2026, 12, 6);
        AddInvoice(db, agentId, clientId, ClientInvoiceStatus.Sent, 100m, today.AddDays(-20), today.AddDays(-5), null);
        AddInvoice(db, agentId, clientId, ClientInvoiceStatus.Sent, 40m, today.AddDays(-2), today.AddDays(10), null);
        AddInvoice(db, agentId, clientId, ClientInvoiceStatus.Paid, 250m, today.AddDays(-10), today.AddDays(5), new DateTime(2026, 12, 3, 15, 0, 0, DateTimeKind.Utc));
        AddInvoice(db, agentId, clientId, ClientInvoiceStatus.Draft, 999m, today, today.AddDays(30), null);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await DashboardController.GlanceInvoicesAsync(db, agentId);
        Assert.Equal(4, rows.Count);
        Assert.All(rows, r => Assert.Equal(string.Empty, r.Notes));            // the long notes stay in the database
        Assert.All(rows, r => Assert.Equal(string.Empty, r.DocumentNumber));

        var full = await db.ClientInvoices.AsNoTracking().Where(i => i.AgentUserId == agentId).ToListAsync();
        var fromRows = ClientInvoiceGlance.From(rows, today, null);
        var fromFull = ClientInvoiceGlance.From(full, today, null);
        Assert.Equal(fromFull.Outstanding, fromRows.Outstanding);
        Assert.Equal(140m, fromRows.Outstanding);
        Assert.Equal(fromFull.Overdue, fromRows.Overdue);
        Assert.Equal(100m, fromRows.Overdue);
        Assert.Equal(fromFull.PaidThisMonth, fromRows.PaidThisMonth);
        Assert.Equal(250m, fromRows.PaidThisMonth);
        Assert.Equal(fromFull.AverageDaysToPay, fromRows.AverageDaysToPay);
        Assert.Equal(fromFull.InvoiceCount, fromRows.InvoiceCount);
        Assert.Equal(fromFull.Currency, fromRows.Currency);
    }

    // ---- W02-16: the follow-up queue's Client box -------------------------------------------------------

    [Fact]
    public async Task The_follow_up_client_box_offers_at_most_20_of_the_advisers_own_matches()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22fq");
        var otherAgentId = await SeedAgentAsync(db, "b22fq2");
        for (var i = 0; i < 25; i++)
            await SeedClientAsync(db, agentId, "Ava", $"Example{i:00}", $"ava{i:00}-{Guid.NewGuid():N}"[..20] + "@example.com");
        var zedId = await SeedClientAsync(db, agentId, "Zed", "Quillfeather", "zed@example.com");
        var noEmailId = await SeedClientAsync(db, agentId, "Nora", "Quillfeather", "");
        await SeedClientAsync(db, otherAgentId, "Zed", "Quillfeather", "other@example.com");

        Assert.Equal(ClientsController.FollowUpClientSearchLimit, (await ClientsController.FollowUpClientMatchesAsync(db, agentId, "Ava")).Count);
        Assert.Equal(20, ClientsController.FollowUpClientSearchLimit);

        var zed = Assert.Single(await ClientsController.FollowUpClientMatchesAsync(db, agentId, "Zed Quill"));
        Assert.Equal(zedId, zed.Id);
        Assert.Equal("Zed Quillfeather (zed@example.com)", zed.Label);   // the words the list options carried

        var byEmail = Assert.Single(await ClientsController.FollowUpClientMatchesAsync(db, agentId, "zed@example"));
        Assert.Equal(zedId, byEmail.Id);

        var both = await ClientsController.FollowUpClientMatchesAsync(db, agentId, "Quillfeather");
        Assert.Equal(new[] { noEmailId, zedId }, both.Select(m => m.Id).ToArray());   // first name order; another adviser's Zed is not offered
        Assert.Equal("Nora Quillfeather", both[0].Label);

        Assert.Empty(await ClientsController.FollowUpClientMatchesAsync(db, agentId, "   "));
        Assert.Empty(await ClientsController.FollowUpClientMatchesAsync(db, agentId, null));
    }

    [Fact]
    public void The_follow_up_queue_no_longer_sends_every_client_with_the_page()
    {
        var controller = Read(@"src\IPRO.Web\Controllers\ClientsController.cs");
        Assert.DoesNotContain("ViewBag.Clients = await _db.Clients", controller);
        var view = Read(@"src\IPRO.Web\Views\Clients\FollowUpQueue.cshtml");
        Assert.DoesNotContain("ViewBag.Clients", view);
        Assert.Contains("<datalist id=\"clientPickerOptions\"></datalist>", view);
        Assert.Contains("fetch('/portal/Clients/FollowUpClientSearch?q=' + encodeURIComponent(term)", view);
        Assert.Contains("<label for=\"clientPickerInput\"", view);
    }

    // ---- W02-17: Recently Deleted ----------------------------------------------------------------------

    [Fact]
    public async Task Recently_deleted_lists_its_columns_without_the_snapshots()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22rb");
        var otherAgentId = await SeedAgentAsync(db, "b22rb2");
        var now = DateTime.UtcNow;
        db.ClientRecycleBinItems.AddRange(
            new ClientRecycleBinItem
            {
                AgentUserId = agentId, OriginalClientId = 11, DisplayName = "Older Example", Email = "older@example.com",
                DeletedAt = now.AddDays(-5), PurgeAfter = now.AddDays(25),
                PayloadJson = "{\"client\":\"" + new string('p', 4000) + "\"}", BlobUrlsJson = "[\"https://blobs.example.com/a.pdf\"]"
            },
            new ClientRecycleBinItem
            {
                AgentUserId = agentId, OriginalClientId = 12, DisplayName = "Newer Example", Email = "newer@example.com",
                DeletedAt = now.AddDays(-1), PurgeAfter = now.AddDays(29),
                PayloadJson = "{\"client\":\"x\"}", BlobUrlsJson = "[]"
            },
            new ClientRecycleBinItem
            {
                AgentUserId = otherAgentId, OriginalClientId = 13, DisplayName = "Not Theirs", Email = "other@example.com",
                DeletedAt = now, PurgeAfter = now.AddDays(30), PayloadJson = "{}", BlobUrlsJson = "[]"
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var items = await ClientsController.RecycleBinListAsync(db, agentId);
        Assert.Equal(new[] { "Newer Example", "Older Example" }, items.Select(i => i.DisplayName).ToArray());
        Assert.Equal("older@example.com", items[1].Email);
        Assert.Equal(now.AddDays(25), items[1].PurgeAfter, TimeSpan.FromSeconds(1));
        Assert.Equal(now.AddDays(-5), items[1].DeletedAt, TimeSpan.FromSeconds(1));
        Assert.True(items[1].Id > 0);
        Assert.All(items, i => Assert.Equal("{}", i.PayloadJson));     // the snapshot stays in the database
        Assert.All(items, i => Assert.Equal("[]", i.BlobUrlsJson));
    }

    // ---- W08-21: the page editor's pickers --------------------------------------------------------------

    [Fact]
    public async Task The_page_editor_reads_no_list_for_a_page_without_a_block_that_offers_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22pe");
        await SeedEditorChoicesAsync(db, agentId);

        var choices = await WebsitePagesController.BlockChoicesAsync(db, agentId, new[] { Block(WebsiteBlockTypes.Text), Block(WebsiteBlockTypes.Hero) });
        Assert.Empty(choices.SentPolls);
        Assert.Empty(choices.VotePolls);
        Assert.Empty(choices.Documents);
        Assert.Empty(choices.Forms);
        Assert.Empty(choices.Articles);
    }

    [Fact]
    public async Task The_page_editor_offers_each_list_with_only_the_columns_its_picker_shows()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22pf");
        var otherAgentId = await SeedAgentAsync(db, "b22pf2");
        await SeedEditorChoicesAsync(db, agentId);
        await SeedEditorChoicesAsync(db, otherAgentId);

        var blocks = new[]
        {
            Block(WebsiteBlockTypes.PollResults), Block(WebsiteBlockTypes.PollVote), Block(WebsiteBlockTypes.LeadMagnet),
            Block(WebsiteBlockTypes.Form), Block(WebsiteBlockTypes.ArticleContent)
        };
        var choices = await WebsitePagesController.BlockChoicesAsync(db, agentId, blocks);

        var sent = Assert.Single(choices.SentPolls);                        // the draft is not a sent poll
        Assert.Equal("Sent poll", sent.Title);
        Assert.Equal(14, sent.TotalResponded);
        Assert.Equal(new[] { "Draft poll", "Sent poll" }, choices.VotePolls.Select(p => p.Title).OrderBy(t => t).ToArray());   // both have a question
        var document = Assert.Single(choices.Documents);
        Assert.Equal("guide.pdf", document.FileName);
        Assert.Equal(string.Empty, document.BlobUrl);                         // not read
        var form = Assert.Single(choices.Forms);                             // the inactive form is not offered
        Assert.Equal("Book a call", form.Title);
        Assert.Equal(string.Empty, form.Description);                        // not read
        var article = Assert.Single(choices.Articles);
        Assert.Equal("Year-end tips", article.Title);
        Assert.True(article.IsPublished);
        Assert.Equal(string.Empty, article.Content);                          // the article's text is not read

        var didYouKnow = await WebsitePagesController.BlockChoicesAsync(db, agentId, new[] { Block(WebsiteBlockTypes.DidYouKnow) });
        Assert.Single(didYouKnow.Articles);
        Assert.Empty(didYouKnow.Forms);
    }

    // ---- W11-14: the Blog block's list ------------------------------------------------------------------

    [Fact]
    public async Task The_blog_list_reads_no_post_body_and_the_opened_post_keeps_its_body()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var agentId = await SeedAgentAsync(db, "b22bl");
        var first = new Article
        {
            AgentUserId = agentId, Title = "First post", Summary = "A short summary", Content = "<p>" + new string('b', 3000) + "</p>",
            ImageUrl = "https://images.example.com/one.jpg", ImageDescription = "A desk", IsPublished = true, PublishedAt = new DateTime(2026, 11, 1)
        };
        var second = new Article
        {
            AgentUserId = agentId, Title = "Second post", Summary = "Another summary", Content = "<p>Body two</p>",
            IsPublished = true, PublishedAt = new DateTime(2026, 11, 20)
        };
        db.Articles.AddRange(first, second);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var page = new WebsitePage { Blocks = new List<WebsiteContentBlock> { new() { Id = 7001, BlockType = WebsiteBlockTypes.Blog, IsVisible = true } } };
        var data = (await BlogBuilder.BuildAsync(db, agentId, page, first.Id))[7001];

        Assert.Equal(new[] { "Second post", "First post" }, data.Posts.Select(p => p.Title).ToArray());
        var listed = data.Posts[1];
        Assert.Equal(first.Id, listed.Id);
        Assert.Equal("A short summary", listed.Summary);
        Assert.Equal("https://images.example.com/one.jpg", listed.ImageUrl);
        Assert.Equal("A desk", listed.ImageDescription);
        Assert.Equal(new DateTime(2026, 11, 1), listed.PublishedAt);
        Assert.All(data.Posts, p => Assert.Equal(string.Empty, p.Content));   // the list never shows a body
        Assert.NotNull(data.SelectedPost);
        Assert.Equal(first.Content, data.SelectedPost!.Content);              // the post opened is read in full
    }

    // ---- W10-19: home page prices, year and sentence ------------------------------------------------------

    [Fact]
    public void A_package_price_keeps_its_cents_and_whole_dollars_stay_whole()
    {
        Assert.Equal(49.95m.ToString("N2"), PackagePriceText.Money(49.95m));
        Assert.Equal(49m.ToString("N0"), PackagePriceText.Money(49m));
        Assert.Equal(1200m.ToString("N0"), PackagePriceText.Money(1200m));
    }

    [Fact]
    public void The_home_page_prints_prices_with_cents_the_current_year_and_one_client_list()
    {
        var home = Read(@"src\IPRO.Web\Views\Home\Index.cshtml");
        Assert.Contains("$@IPRO.Web.Infrastructure.PackagePriceText.Money(package.MonthlyPrice) <small>/ month</small>", home);
        Assert.Contains("or $@IPRO.Web.Infrastructure.PackagePriceText.Money(package.AnnualPrice)/yr", home);
        Assert.Contains("<s>$@IPRO.Web.Infrastructure.PackagePriceText.Money(package.SetupFee)</s> setup fee waived", home);
        Assert.Contains("+ $@IPRO.Web.Infrastructure.PackagePriceText.Money(package.SetupFee) one-time setup", home);
        Assert.DoesNotContain("Price.ToString(\"N0\")", home);
        Assert.DoesNotContain("SetupFee.ToString(\"N0\")", home);
        Assert.Contains("&copy; @DateTime.UtcNow.Year IPRO Advisers.", home);
        Assert.DoesNotContain("&copy; 2026", home);
        Assert.Contains("creates a record in your client list the moment it is submitted.", home);
        Assert.DoesNotContain("in your client list in your client list", home);

        var landing = Read(@"src\IPRO.Web\Views\Home\_LandingPricing.cshtml");
        Assert.Contains("IPRO.Web.Infrastructure.PackagePriceText.Money(amount)", landing);
    }

    // ---- W10-14: the startup lock's command outlives its wait -------------------------------------------

    [Fact]
    public void The_lock_commands_may_run_longer_than_the_lock_waits()
    {
        Assert.True(StartupGuard.LockCommandTimeoutSeconds(StartupGuard.LockWaitSeconds) > StartupGuard.LockWaitSeconds);
        Assert.True(StartupGuard.LockCommandTimeoutSeconds(30) > 30);

        var guard = Read(@"src\IPRO.DataAccess\StartupGuard.cs");
        Assert.Contains("command.CommandTimeout = LockCommandTimeoutSeconds(timeoutSeconds);", guard);
        var seed = Read(@"src\IPRO.DataAccess\SeedGuard.cs");
        Assert.Contains("command.CommandTimeout = StartupGuard.LockCommandTimeoutSeconds((int)LockTimeout.TotalSeconds);", seed);
    }

    // ---- D02-16: a skipped seeder leaves a trace ----------------------------------------------------------

    [Fact]
    public void A_seeder_skipped_on_a_busy_lock_is_a_warning_and_a_line_on_stderr()
    {
        var seed = Read(@"src\IPRO.DataAccess\SeedGuard.cs");
        Assert.Contains("logger?.LogWarning(\n                    \"Seed lock '{Lock}' held by another process; skipping this run.\", lockName);", seed.Replace("\r\n", "\n"));
        Assert.DoesNotContain("LogInformation(", seed);
        Assert.Contains("Console.Error.WriteLine(SkipLine(lockName));", seed);
        Assert.Equal("[Seed:TaxRates] SKIPPED: another process held the seed lock for 30s.", SeedGuard.SkipLine("TaxRates"));
    }

    // ---- W11-16: the catalogue assigns each market once --------------------------------------------------

    [Fact]
    public void The_prospect_catalogue_assigns_each_market_once()
    {
        var catalog = Read(@"src\IPRO.Web\Infrastructure\MockDailyInsightCatalog.cs");
        Assert.Single(Regex.Matches(catalog, Regex.Escape("[\"Mortgage\"] = new()")));
        Assert.Single(Regex.Matches(catalog, Regex.Escape("[\"Accountants\"] = new()")));
        Assert.Contains("renewal conversation", MockDailyInsightCatalog.Get("Mortgage").ActionText);   // what was shown all along
        Assert.Contains("year-end planning call", MockDailyInsightCatalog.Get("Accountants").ActionText);
    }

    // ---- D01-19: the claim comment says what the driver does ---------------------------------------------

    [Fact]
    public void The_send_table_comment_says_an_update_reports_matched_rows()
    {
        var schema = Read(@"src\IPRO.DataAccess\EmailDeliverySchema.cs");
        Assert.DoesNotContain("UseAffectedRows defaulting to true", schema);
        Assert.Contains("an UPDATE reports the rows its WHERE", schema);
    }

    // ---- U01-18: no invoice-number generator in the token class ------------------------------------------

    [Fact]
    public void The_dead_invoice_number_generator_is_gone()
    {
        Assert.Null(typeof(EncryptionService).GetMethod("GenerateInvoiceNumber"));
        Assert.NotNull(typeof(EncryptionService).GetMethod("GenerateToken"));
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    private static WebsiteContentBlock Block(string type) => new() { BlockType = type, IsVisible = true };

    private static async Task SeedEditorChoicesAsync(IPRODbContext db, int agentId)
    {
        var sent = new PollSurvey { AgentUserId = agentId, Title = "Sent poll", Subject = "One question", Status = PollSurveyStatus.Sent, TotalResponded = 14 };
        var draft = new PollSurvey { AgentUserId = agentId, Title = "Draft poll", Subject = "One question" };
        db.AddRange(sent, draft);
        await db.SaveChangesAsync();
        db.AddRange(
            new PollQuestion { PollSurveyId = sent.Id, Text = "Best month for a review?", SortOrder = 1 },
            new PollQuestion { PollSurveyId = draft.Id, Text = "Shall we meet in April?", SortOrder = 1 });
        db.AgentDocuments.Add(new AgentDocument { AgentUserId = agentId, FileName = "guide.pdf", BlobUrl = "https://blobs.example.com/guide.pdf", ContentType = "application/pdf", FileSizeBytes = 10 });
        db.WebsiteForms.AddRange(
            new WebsiteForm { AgentUserId = agentId, Title = "Book a call", Description = "Pick a time that suits you.", IsActive = true },
            new WebsiteForm { AgentUserId = agentId, Title = "Old form", Description = "Retired.", IsActive = false });
        db.Articles.Add(new Article { AgentUserId = agentId, Title = "Year-end tips", Content = "<p>" + new string('t', 2000) + "</p>", IsPublished = true, PublishedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static void AddInvoice(IPRODbContext db, int agentId, int clientId, ClientInvoiceStatus status, decimal total, DateTime issued, DateTime due, DateTime? paidAt) =>
        db.ClientInvoices.Add(new ClientInvoice
        {
            AgentUserId = agentId, ClientId = clientId,
            DocumentType = ClientInvoiceDocumentType.Invoice, Status = status,
            DocumentNumber = ($"E-{Guid.NewGuid():N}")[..20], Total = total, SubTotal = total, Currency = "CAD",
            ViewToken = Guid.NewGuid().ToString("N"),
            IssueDate = issued, DueDate = due, PaidAt = paidAt,
            Notes = "Notes the glance never shows. " + new string('n', 2000)
        });

    private static async Task<int> SeedAgentAsync(IPRODbContext db, string prefix)
    {
        var agent = new AgentUser
        {
            UserName = $"{prefix}-{Guid.NewGuid():N}"[..20],
            Email = $"{prefix}-{Guid.NewGuid():N}"[..14] + "@example.com",
            FirstName = "Pat", LastName = "Sample",
            DomainName = $"{prefix}-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario"
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<int> SeedClientAsync(IPRODbContext db, int agentId, string firstName, string lastName, string email)
    {
        var client = new Client { AgentUserId = agentId, FirstName = firstName, LastName = lastName, Email = email };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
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
