using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Plan = IPRO.IntegrationTests.PortalBatch598Tests.Plan;

namespace IPRO.IntegrationTests;

// TODO 797 (the owner, 2026-12-24: "do the 797"): a campaign sends its own document request to each client added to
// it. The ready-made accountant series tell the client "I will send you a document request"; until now the adviser had
// to remember to. And TODO 795 (audit 779-27): a .txt or .csv upload must be text.
public partial class DocumentRequests660Tests
{
    private static readonly DateTime Now797 = new(2027, 2, 10, 16, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task A_client_added_after_the_switch_went_on_is_sent_the_campaigns_request_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(testDb, "c797a");
        var before = await OtherClientAsync(db, agentId, "before");
        var campaign = await CampaignAsync(db, agentId, on: true, since: Now797.AddHours(-1));
        await EnrolAsync(db, campaign, before, Now797.AddHours(-2));    // in the campaign before the switch went on
        var added = await EnrolAsync(db, campaign, clientId, Now797.AddMinutes(-1));
        db.ChangeTracker.Clear();

        var email = new TestEmailRecorder();
        await Requests(db, email).RunAsync(Now797);

        var sent = Assert.Single(email.Sent);
        Assert.Equal("c797a.client@example.test", sent.To);
        Assert.Contains("T4 slips", sent.Html);
        var request = await db.ClientDocumentRequests.AsNoTracking().Include(r => r.Items).SingleAsync();
        Assert.Equal((clientId, "Personal tax return", 2, (DateTime?)Now797), (request.ClientId, request.Title, request.Items.Count, request.LastEmailedAt));
        Assert.Equal(DocumentRequestStatus.Open, request.Status);
        // Never invited before: the same email invites them to the portal.
        Assert.False(string.IsNullOrEmpty((await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId)).PortalInviteToken));

        var row = await db.DripCampaignEnrollments.AsNoTracking().SingleAsync(e => e.Id == added);
        Assert.Equal(((int?)request.Id, (DateTime?)Now797, ""), (row.DocumentRequestId, row.DocumentRequestCheckedAt, row.DocumentRequestNote));

        // Nothing twice, and nothing for the client who was there before the switch.
        await Requests(db, email).RunAsync(Now797.AddMinutes(5));
        await Requests(db, email).RunAsync(Now797.AddMinutes(10));
        Assert.Single(email.Sent);
        Assert.Equal(1, await db.ClientDocumentRequests.CountAsync());
        Assert.Null((await db.DripCampaignEnrollments.AsNoTracking().SingleAsync(e => e.ClientId == before)).DocumentRequestCheckedAt);
    }

    [Fact]
    public async Task The_campaigns_request_waits_for_what_holds_it_and_says_why_when_none_can_go()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, clientId) = await SeedAsync(testDb, "c797b");
        var noAddress = await OtherClientAsync(db, agentId, "noaddress", email: "");
        var hasOne = await OtherClientAsync(db, agentId, "hasone");
        db.ClientDocumentRequests.Add(new ClientDocumentRequest
        {
            ClientId = hasOne, Title = "Personal tax return", CreatedAt = Now797.AddDays(-5), LastEmailedAt = Now797.AddDays(-5),
            Items = { new ClientDocumentRequestItem { Name = "T4 slips" } }
        });
        await db.SaveChangesAsync();

        var campaign = await CampaignAsync(db, agentId, on: true, since: Now797.AddHours(-1), active: false);
        var mine = await EnrolAsync(db, campaign, clientId, Now797.AddMinutes(-1));
        var none = await EnrolAsync(db, campaign, noAddress, Now797.AddMinutes(-1));
        var open = await EnrolAsync(db, campaign, hasOne, Now797.AddMinutes(-1));
        db.ChangeTracker.Clear();
        var email = new TestEmailRecorder();

        // Paused: nothing is sent and nothing is settled.
        await Requests(db, email).RunAsync(Now797);
        Assert.Empty(email.Sent);
        Assert.All(await db.DripCampaignEnrollments.AsNoTracking().ToListAsync(), e => Assert.Null(e.DocumentRequestCheckedAt));

        await db.DripCampaigns.Where(c => c.Id == campaign).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsActive, true));

        // A plan without the client portal: left for a later run.
        await Requests(db, email, portal: false).RunAsync(Now797);
        Assert.Empty(email.Sent);
        Assert.All(await db.DripCampaignEnrollments.AsNoTracking().ToListAsync(), e => Assert.Null(e.DocumentRequestCheckedAt));

        await Requests(db, email).RunAsync(Now797.AddMinutes(5));
        Assert.Single(email.Sent);
        var rows = await db.DripCampaignEnrollments.AsNoTracking().ToDictionaryAsync(e => e.Id);
        Assert.Equal("", rows[mine].DocumentRequestNote);
        Assert.NotNull(rows[mine].DocumentRequestId);
        Assert.Equal(("This client has no email address on file.", (int?)null), (rows[none].DocumentRequestNote, rows[none].DocumentRequestId));
        Assert.Equal(CampaignDocumentRequests.AlreadyOpen, rows[open].DocumentRequestNote);
        Assert.NotNull(rows[open].DocumentRequestId);   // the open one that stood in its way
        Assert.Equal(1, await db.ClientDocumentRequests.CountAsync(r => r.ClientId == hasOne));

        // A client added more than three days ago is past it: the campaign's first emails are long gone.
        var late = await OtherClientAsync(db, agentId, "late");
        await EnrolAsync(db, campaign, late, Now797.AddDays(-CampaignDocumentRequests.ForDays).AddMinutes(-1), since: Now797.AddDays(-9));
        db.ChangeTracker.Clear();
        await Requests(db, email).RunAsync(Now797.AddMinutes(10));
        Assert.Single(email.Sent);

        // An email that is refused: the request stays, and both it and the campaign's page say so.
        var refused = await OtherClientAsync(db, agentId, "refused");
        var bad = await EnrolAsync(db, campaign, refused, Now797.AddMinutes(9));
        db.ChangeTracker.Clear();
        await Requests(db, new TestEmailRecorder { Answer = EmailSendResult.Failed("The address was refused.") }).RunAsync(Now797.AddMinutes(10));
        var kept = await db.ClientDocumentRequests.AsNoTracking().SingleAsync(r => r.ClientId == refused);
        Assert.Equal(((DateTime?)null, "The address was refused."), (kept.LastEmailedAt, kept.EmailError));
        Assert.Equal(CampaignDocumentRequests.EmailFailed, (await db.DripCampaignEnrollments.AsNoTracking().SingleAsync(e => e.Id == bad)).DocumentRequestNote);
    }

    [Fact]
    public async Task The_adviser_fills_in_a_list_and_switches_the_request_on_from_the_campaigns_page()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (agentId, _) = await SeedAsync(testDb, "c797c");
        var campaign = await CampaignAsync(db, agentId, on: false, since: null, title: "", items: null);
        db.ChangeTracker.Clear();

        // On with nothing to send is refused.
        Assert.IsType<RedirectToActionResult>(await Campaigns(db, agentId).SetDocumentRequest(campaign, "", "", on: true));
        Assert.False((await db.DripCampaigns.AsNoTracking().SingleAsync(c => c.Id == campaign)).DocumentRequestOn);

        // Fill in copies the chosen list and leaves the switch alone.
        await Campaigns(db, agentId).SetDocumentRequest(campaign, null, null, list: "ready:corporate-year-end", fill: true);
        var filled = await db.DripCampaigns.AsNoTracking().SingleAsync(c => c.Id == campaign);
        Assert.Equal(("Corporate year-end", false), (filled.DocumentRequestTitle, filled.DocumentRequestOn));
        Assert.Contains("Bank statements for the full year", filled.DocumentRequestItems);
        Assert.Null(filled.DocumentRequestOnSince);

        // Saved with the switch on: the moment is kept, so only clients added from now on are written to.
        var at = DateTime.UtcNow.AddSeconds(-2);
        await Campaigns(db, agentId).SetDocumentRequest(campaign, " My year-end ", "Bank statements\r\n\r\nBank statements\r\nLoan statements", on: true);
        var on = await db.DripCampaigns.AsNoTracking().SingleAsync(c => c.Id == campaign);
        Assert.Equal(("My year-end", "Bank statements\nLoan statements", true), (on.DocumentRequestTitle, on.DocumentRequestItems, on.DocumentRequestOn));
        Assert.True(on.DocumentRequestOnSince >= at);

        // Saving again while on does not move the moment; off and on again does.
        var kept = on.DocumentRequestOnSince;
        await Campaigns(db, agentId).SetDocumentRequest(campaign, "My year-end", "Bank statements", on: true);
        Assert.Equal(kept, (await db.DripCampaigns.AsNoTracking().SingleAsync(c => c.Id == campaign)).DocumentRequestOnSince);

        // Without the client portal nothing is saved.
        await Campaigns(db, agentId, portal: false).SetDocumentRequest(campaign, "Other", "Other", on: false);
        Assert.Equal("My year-end", (await db.DripCampaigns.AsNoTracking().SingleAsync(c => c.Id == campaign)).DocumentRequestTitle);

        // Another adviser's campaign is not found.
        var (otherId, _) = await SeedAsync(testDb, "c797d");
        Assert.IsType<NotFoundResult>(await Campaigns(db, otherId).SetDocumentRequest(campaign, "Theirs", "Theirs", on: true));
    }

    [Fact]
    public void A_series_that_promises_a_document_request_arrives_with_its_list_and_the_parts_are_in_place()
    {
        Assert.Equal("Personal tax return", CampaignsController.DocumentListForSeries("tax-season-documents")!.Name);
        Assert.Equal("Corporate year-end", CampaignsController.DocumentListForSeries("year-end-incorporated")!.Name);
        Assert.Null(CampaignsController.DocumentListForSeries("welcome-new-client"));
        // Both keys are real series: a renamed one would leave its list behind without a word.
        Assert.NotNull(CampaignLibrary.Find("tax-season-documents"));
        Assert.NotNull(CampaignLibrary.Find("year-end-incorporated"));

        var root = Path.Combine(Accessibility.PublicSitePages.RepoRoot(), "src");
        var controller = File.ReadAllText(Path.Combine(root, "IPRO.Web", "Controllers", "CampaignsController.cs"));
        Assert.Contains("if (clientPortal && DocumentListForSeries(series.Key) is { } fitting)", controller);

        var job = File.ReadAllText(Path.Combine(root, "IPRO.Web", "Infrastructure", "DocumentRequestReminderJob.cs"));
        Assert.Contains("await new CampaignDocumentRequests(_db, _entitlements, _email, _configuration, _logger).RunAsync(now);", job);

        var page = File.ReadAllText(Path.Combine(root, "IPRO.Web", "Views", "Campaigns", "Details.cshtml"));
        Assert.Contains("Send a document request when a client is added</h5>", page);
        Assert.Contains("asp-action=\"SetDocumentRequest\"", page);
        Assert.Contains("Clients already in the campaign when you switch this on are not sent one.", page);

        var repair = File.ReadAllText(Path.Combine(root, "IPRO.DataAccess", "StartupSchemaRepair.cs"));
        foreach (var column in new[]
                 {
                     "`DocumentRequestOn` tinyint(1) NOT NULL DEFAULT FALSE", "`DocumentRequestTitle` varchar(160) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''",
                     "`DocumentRequestItems` longtext CHARACTER SET utf8mb4 NULL", "`DocumentRequestOnSince` datetime(6) NULL",
                     "`DocumentRequestCheckedAt` datetime(6) NULL", "`DocumentRequestId` int NULL",
                     "`DocumentRequestNote` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''"
                 })
            Assert.Contains("ADD COLUMN " + column, repair);
    }

    [Fact]
    public async Task A_txt_or_csv_upload_must_be_text()
    {
        async Task<bool> Passes(string name, byte[] bytes)
        {
            await using var stream = new MemoryStream(bytes);
            return (await PortalDocumentValidator.ValidateAsync(name, stream)).IsValid;
        }

        Assert.True(await Passes("list.csv", Encoding.UTF8.GetBytes("Name,Amount\nAnn,-12.50\n")));
        Assert.True(await Passes("notes.txt", Encoding.UTF8.GetBytes("Receipts for 2026")));
        Assert.True(await Passes("empty.txt", Array.Empty<byte>()));
        // "Unicode text" from a spreadsheet program: two-byte text, zero bytes of its own, opening with its mark.
        Assert.True(await Passes("unicode.txt", Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("Name\tAmount")).ToArray()));
        // Something else under a text name.
        Assert.False(await Passes("program.txt", new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00 }));
        Assert.False(await Passes("sheet.csv", Encoding.UTF8.GetBytes("Name,Amount\n").Concat(new byte[] { 0 }).ToArray()));
        // Past the part that is read, nothing is looked at: the check stays cheap for a 20 MB file.
        var big = Enumerable.Repeat((byte)'a', PortalDocumentValidator.TextCheckBytes).Concat(new byte[] { 0 }).ToArray();
        Assert.True(await Passes("long.txt", big));

        var clientPage = File.ReadAllText(Path.Combine(Accessibility.PublicSitePages.RepoRoot(), "src", "IPRO.Web", "Views", "Clients", "Details.cshtml"));
        Assert.Contains("A .csv file can hold formulas. If your spreadsheet program asks whether to run or update them, answer no.", clientPage);
    }

    // ------------------------------------------------------------------------------------------- plumbing

    private static CampaignDocumentRequests Requests(IPRODbContext db, IEmailService email, bool portal = true) =>
        new(db, new Plan(portal), email, PortalBatch598Tests.Config(), NullLogger.Instance);

    private static CampaignsController Campaigns(IPRODbContext db, int agentId, bool portal = true)
    {
        var controller = PortalBatch598Tests.AsClient(new CampaignsController(db, new Plan(portal), null!, null!), agentId, agentId);
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"));
        return controller;
    }

    private static async Task<int> OtherClientAsync(IPRODbContext db, int agentId, string name, string? email = null)
    {
        var client = new Client { AgentUserId = agentId, FirstName = "Bo", LastName = name, Email = email ?? $"{name}.797@example.test" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
    }

    private static async Task<int> CampaignAsync(IPRODbContext db, int agentId, bool on, DateTime? since, bool active = true,
        string title = "Personal tax return", string? items = "T4 slips (employment income)\nRRSP contribution receipts")
    {
        var campaign = new DripCampaign
        {
            AgentUserId = agentId, Name = "Tax season", IsActive = active,
            DocumentRequestOn = on, DocumentRequestOnSince = since, DocumentRequestTitle = title, DocumentRequestItems = items,
            Steps = { new DripCampaignStep { Subject = "Hello", HtmlBody = "<p>Hello</p>", SortOrder = 10 } }
        };
        db.DripCampaigns.Add(campaign);
        await db.SaveChangesAsync();
        return campaign.Id;
    }

    private static async Task<int> EnrolAsync(IPRODbContext db, int campaignId, int clientId, DateTime startedAt, DateTime? since = null)
    {
        var campaign = await db.DripCampaigns.SingleAsync(c => c.Id == campaignId);
        if (since != null) campaign.DocumentRequestOnSince = since;
        var enrollment = new DripCampaignEnrollment
        {
            AgentUserId = campaign.AgentUserId, DripCampaignId = campaignId, ClientId = clientId, StartedAt = startedAt,
            NextSendAt = startedAt, UnsubscribeToken = Guid.NewGuid().ToString("N")
        };
        db.DripCampaignEnrollments.Add(enrollment);
        await db.SaveChangesAsync();
        return enrollment.Id;
    }
}
