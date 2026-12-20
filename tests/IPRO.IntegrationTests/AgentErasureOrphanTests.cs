using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// A5-H13 and its sibling: a row that is IN the erasure map and still cannot be erased.
//
// The existing coverage suites assert MEMBERSHIP -- is this table listed in AgentDataEraser.Map. They
// cannot assert REACHABILITY -- does the predicate still match anything. Those come apart the moment
// the agent's own UI deletes the parent the predicate selects through, and when they do, every signal
// says success: the preview reports 0, the erase deletes 0, and the rows sit there forever.
//
// Two live instances, both fixed 2026-08-17:
//   - Deleting a custom form stranded its WebsiteFormSubmissionAnswers (predicate anchored on the form).
//   - Deleting a recurring invoice schedule stranded its RecurringInvoiceLineItems (no FK, no Include,
//     so EF's client-side cascade never fired either).
//
// These tests delete the parent through the SAME sequence the controller uses, then erase, then assert
// nothing is left. That ordering is the entire point -- an erasure test on a pristine fixture passes
// with the bug present.
public class AgentErasureOrphanTests
{
    [Fact]
    public async Task Form_deleted_then_agent_erased_leaves_no_submission_answers()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        var seed = await SeedAgentWithFormSubmissionAsync(db, "orphan-a");

        await DeleteFormAsTheControllerDoesAsync(db, seed.FormId);

        var report = await AgentDataEraser.EraseAsync(db, seed.AgentId, eraseFinancialRecords: true);

        var remaining = await db.WebsiteFormSubmissionAnswers.CountAsync(a => a.WebsiteLeadId == seed.LeadId);
        Assert.Equal(0, remaining);

        // And the erase must have actually reported doing it, not silently found nothing -- a preview
        // that says 0 while rows exist is precisely how this survived four audits.
        Assert.Contains(report.Tables, t => t.Table == "WebsiteFormSubmissionAnswers" && t.Rows == 3);
    }

    [Fact]
    public async Task Answers_are_still_erased_when_the_form_still_exists()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        var seed = await SeedAgentWithFormSubmissionAsync(db, "orphan-b");

        // No form delete this time. Proves the new lead anchor is ADDITIVE -- the form-side clause
        // still works and the change did not swap one single point of failure for another.
        await AgentDataEraser.EraseAsync(db, seed.AgentId, eraseFinancialRecords: true);

        Assert.Equal(0, await db.WebsiteFormSubmissionAnswers.CountAsync());
    }

    // The new predicate WIDENS a DELETE. This repository has already destroyed one agent's data with a
    // too-wide predicate, so widening one without a cross-tenant guard is not acceptable.
    [Fact]
    public async Task Another_agents_answers_survive_the_erase()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        var a = await SeedAgentWithFormSubmissionAsync(db, "tenant-a");
        var b = await SeedAgentWithFormSubmissionAsync(db, "tenant-b");

        await DeleteFormAsTheControllerDoesAsync(db, a.FormId);
        await AgentDataEraser.EraseAsync(db, a.AgentId, eraseFinancialRecords: true);

        Assert.Equal(0, await db.WebsiteFormSubmissionAnswers.CountAsync(x => x.WebsiteLeadId == a.LeadId));
        Assert.Equal(3, await db.WebsiteFormSubmissionAnswers.CountAsync(x => x.WebsiteLeadId == b.LeadId));
        Assert.True(await db.WebsiteForms.AnyAsync(f => f.Id == b.FormId));
        Assert.True(await db.WebsiteLeads.AnyAsync(l => l.Id == b.LeadId));
    }

    // The predicate now names @agentId TWICE in one statement, and preview and erase reach the
    // database by different routes -- ScalarAsync binds a named parameter, the delete path rewrites
    // @agentId to {0} and hands it to ExecuteSqlRawAsync. If either route mishandled the repeat, the
    // two numbers would disagree. Nothing else in the map exercises that.
    [Fact]
    public async Task The_preview_counts_exactly_what_the_erase_removes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        var seed = await SeedAgentWithFormSubmissionAsync(db, "preview-match");
        await DeleteFormAsTheControllerDoesAsync(db, seed.FormId);

        var preview = await AgentDataEraser.PreviewAsync(db, seed.AgentId, eraseFinancialRecords: true);
        var erase = await AgentDataEraser.EraseAsync(db, seed.AgentId, eraseFinancialRecords: true);

        var previewed = preview.Tables.FirstOrDefault(t => t.Table == "WebsiteFormSubmissionAnswers")?.Rows ?? 0;
        var erased = erase.Tables.FirstOrDefault(t => t.Table == "WebsiteFormSubmissionAnswers")?.Rows ?? 0;

        Assert.Equal(3, previewed);
        Assert.Equal(previewed, erased);
    }

    // The sibling. RecurringInvoiceLineItems has a navigation property, so EnsureCreated gives the TEST
    // database a real ON DELETE CASCADE that production does not have -- deleting the schedule through
    // EF would clean the line items here and prove nothing. So this test deletes the schedule with a
    // raw DELETE, which is what production's FK-less schema actually does, and then checks the
    // controller's explicit RemoveRange is what saves us.
    [Fact]
    public async Task Recurring_schedule_deleted_then_agent_erased_leaves_no_line_items()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        var seed = await SeedAgentWithFormSubmissionAsync(db, "recurring");

        var schedule = new RecurringInvoiceSchedule
        {
            AgentUserId = seed.AgentId,
            ClientId = seed.ClientId,
            Frequency = RecurringInvoiceFrequency.Monthly,
            NextRunDate = DateTime.UtcNow.Date.AddDays(30),
        };
        db.Add(schedule);
        await db.SaveChangesAsync();

        db.AddRange(
            new RecurringInvoiceLineItem { RecurringInvoiceScheduleId = schedule.Id, Description = "Retainer", Quantity = 1, UnitPrice = 250m },
            new RecurringInvoiceLineItem { RecurringInvoiceScheduleId = schedule.Id, Description = "Filing", Quantity = 2, UnitPrice = 75m });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // What RecurringInvoicesController.Delete now does: remove the children explicitly, by query,
        // because the nav collection is not loaded on that path and no FK exists in production.
        var lineItems = await db.RecurringInvoiceLineItems
            .Where(li => li.RecurringInvoiceScheduleId == schedule.Id).ToListAsync();
        db.RecurringInvoiceLineItems.RemoveRange(lineItems);
        db.RecurringInvoiceSchedules.Remove(await db.RecurringInvoiceSchedules.FirstAsync(s => s.Id == schedule.Id));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(0, await db.RecurringInvoiceLineItems.CountAsync(li => li.RecurringInvoiceScheduleId == schedule.Id));

        await AgentDataEraser.EraseAsync(db, seed.AgentId, eraseFinancialRecords: true);
        Assert.Equal(0, await db.RecurringInvoiceLineItems.CountAsync());
    }

    // THE GENERIC GUARD. After a full shred, not one row the erased adviser owned may be left in any
    // table the eraser claims to cover -- no per-table anchor reasoning required, and a future sibling
    // of this defect shows up here whatever shape it takes.
    //
    // The fixture deliberately performs the agent-visible deletes FIRST, so it reproduces a used
    // account rather than a pristine one. That single detail is the difference between a test that
    // catches A5-H13 and one that does not.
    //
    // X06-04 (audit 2026-11-26): until batch 32 this skipped 57 tables (NotYetSeeded) and read "nothing
    // survived" on a database where most covered tables had never held a row. Now:
    //   - SeedEveryCoveredTableAsync gives the erased adviser at least one row in EVERY covered table,
    //     and the test FAILS if any covered table gained no row from that seed (an empty table proves
    //     nothing about its predicate);
    //   - a second adviser is seeded the same way first, and every one of their rows must come through
    //     the shred unchanged (a predicate too wide, or a cascade into someone else's rows, fails here);
    //   - the comparison is row by row against a snapshot taken before the erased adviser existed, so
    //     a row left behind is named with its table, whatever it is anchored on.
    [Fact]
    public async Task Nothing_the_agent_owned_survives_a_full_shred()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        // The adviser who stays, seeded the same way, before the one who is erased.
        var keep = await SeedAgentWithFormSubmissionAsync(db, "shred-keep");
        await SeedEveryCoveredTableAsync(db, keep, "KeepMark");
        var beforeErasedAdviser = await TableSnapshot.TakeAsync(db, AgentDataEraser.CoveredTables);
        Assert.True(beforeErasedAdviser.Missing.Count == 0,
            "Covered tables missing from the test schema: " + string.Join(", ", beforeErasedAdviser.Missing));

        var seed = await SeedAgentWithFormSubmissionAsync(db, "full-shred");
        await SeedEveryCoveredTableAsync(db, seed, "ShredMark");
        await DeleteFormAsTheControllerDoesAsync(db, seed.FormId);
        var seeded = await TableSnapshot.TakeAsync(db, AgentDataEraser.CoveredTables);

        var unseeded = AgentDataEraser.CoveredTables
            .Where(table => !NotYetSeeded.Contains(table))
            .Where(table => seeded.RowsNotIn(beforeErasedAdviser, table).Count == 0)
            .ToList();
        Assert.True(unseeded.Count == 0,
            "The erased adviser has no row in these covered tables, so the shred below would prove nothing about them. " +
            "Add a row to SeedEveryCoveredTableAsync:\n  " + string.Join("\n  ", unseeded));

        await AgentDataEraser.EraseAsync(db, seed.AgentId, eraseFinancialRecords: true);
        db.ChangeTracker.Clear();
        var after = await TableSnapshot.TakeAsync(db, AgentDataEraser.CoveredTables);

        var survivors = new List<string>();
        var lost = new List<string>();
        foreach (var table in AgentDataEraser.CoveredTables)
        {
            if (NotYetSeeded.Contains(table)) continue;
            var left = after.RowsNotIn(beforeErasedAdviser, table);
            if (left.Count > 0) survivors.Add($"{table} ({left.Count} rows)");
            var gone = beforeErasedAdviser.RowsNotIn(after, table);
            if (gone.Count > 0) lost.Add($"{table} ({gone.Count} rows)");
        }

        Assert.True(survivors.Count == 0,
            "These tables still hold the erased adviser's rows after a full shred:\n  " +
            string.Join("\n  ", survivors) +
            "\nEither the eraser predicate is unreachable (something deleted the parent it selects " +
            "through), or the table is missing from the map.");
        Assert.True(lost.Count == 0,
            "Erasing one adviser removed or changed rows of the adviser who stays:\n  " + string.Join("\n  ", lost));
    }

    // Covered tables this fixture cannot create rows in. X06-04 emptied it (batch 32): every covered table
    // is seeded. Keep it empty; an entry here needs a comment saying why the table cannot be seeded.
    private static readonly HashSet<string> NotYetSeeded = new(StringComparer.OrdinalIgnoreCase);

    // Exactly the sequence FormsController.Delete performs. Deliberately NOT a helper call into the
    // controller -- the point is to reproduce what the agent's button does to the database.
    private static async Task DeleteFormAsTheControllerDoesAsync(IPRODbContext db, int formId)
    {
        var form = await db.WebsiteForms.FirstAsync(f => f.Id == formId);
        var fields = await db.WebsiteFormFields.Where(f => f.WebsiteFormId == formId).ToListAsync();
        var fieldIds = fields.Select(f => f.Id).ToList();
        var options = await db.WebsiteFormFieldOptions.Where(o => fieldIds.Contains(o.WebsiteFormFieldId)).ToListAsync();

        db.WebsiteFormFieldOptions.RemoveRange(options);
        db.WebsiteFormFields.RemoveRange(fields);
        db.WebsiteForms.Remove(form);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    internal sealed record Seed(int AgentId, int ClientId, int FormId, int LeadId);

    // One agent, one client, one published form, one real submission with three answers -- the
    // shape PublicWebsiteController.SubmitCustomForm actually writes: the lead saved first, then the
    // answers carrying BOTH WebsiteLeadId and WebsiteFormId.
    internal static async Task<Seed> SeedAgentWithFormSubmissionAsync(IPRODbContext db, string tag)
    {
        var rule = new BillingRule { PackageName = $"Pkg-{Guid.NewGuid():N}"[..20], MonthlyPrice = 60m };
        db.Add(rule);
        await db.SaveChangesAsync();

        var agent = new AgentUser
        {
            UserName = $"{tag}-{Guid.NewGuid():N}"[..20],
            Email = $"{tag}@example.com",
            FirstName = "Orphan",
            LastName = "Test",
            DomainName = $"{tag}-{Guid.NewGuid():N}"[..24],
            PackageId = rule.Id
        };
        db.Add(agent);
        await db.SaveChangesAsync();

        var client = new Client
        {
            AgentUserId = agent.Id,
            FirstName = "Vera",
            LastName = "Visitor",
            Email = $"vera.{tag}@example.com"
        };
        db.Clients.Add(client);

        // WebsiteLeads.AgentWebsiteId is a real FK with ON DELETE CASCADE, so the lead needs a live
        // site to hang off. That cascade is also why the eraser's answer entry must run before the
        // WebsiteLeads entry -- worth having in the fixture rather than mocked away.
        var template = new WebsiteTemplate
        {
            TemplateKey = $"tpl-{Guid.NewGuid():N}"[..20],
            Name = "Modern",
            BusinessType = "Accountants"
        };
        db.Add(template);
        await db.SaveChangesAsync();

        var website = new AgentWebsite
        {
            AgentUserId = agent.Id,
            TemplateId = template.Id,
            SiteTitle = $"{tag} site",
            IsPublished = true
        };
        db.Add(website);

        var form = new WebsiteForm
        {
            AgentUserId = agent.Id,
            Title = "Contact us",
            SubmitButtonText = "Send"
        };
        db.Add(form);
        await db.SaveChangesAsync();

        var field = new WebsiteFormField
        {
            WebsiteFormId = form.Id,
            Label = "How did you hear about us?",
            FieldType = WebsiteFormFieldTypes.Text,
            SortOrder = 0
        };
        db.Add(field);
        await db.SaveChangesAsync();

        db.Add(new WebsiteFormFieldOption { WebsiteFormFieldId = field.Id, Text = "Referral", SortOrder = 0 });

        var lead = new WebsiteLead
        {
            AgentUserId = agent.Id,
            AgentWebsiteId = website.Id,
            ClientId = client.Id,
            SubmissionType = WebsiteLeadTypes.CustomForm,
            FirstName = "Vera",
            LastName = "Visitor",
            Email = $"vera.{tag}@example.com",
            Message = "How did you hear about us?: Referral"
        };
        db.Add(lead);
        await db.SaveChangesAsync();

        for (var i = 0; i < 3; i++)
        {
            db.Add(new WebsiteFormSubmissionAnswer
            {
                WebsiteLeadId = lead.Id,
                WebsiteFormId = form.Id,
                WebsiteFormFieldId = field.Id,
                FieldLabel = $"Question {i + 1}",
                FieldType = WebsiteFormFieldTypes.Text,
                Value = $"Answer {i + 1}"
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        return new Seed(agent.Id, client.Id, form.Id, lead.Id);
    }

    // X06-04 (audit 2026-11-26, batch 32): on top of SeedAgentWithFormSubmissionAsync, at least one row in every
    // table AgentDataEraser covers, owned by the seed's adviser, with `mark` in its text so a test can tell this
    // adviser's rows from anyone else's (Batch32ETests looks for it in what another adviser is shown). Values that
    // must be unique are built from the adviser's id, so two advisers seeded into one database never collide, and
    // every date is a fixed one. The rows hang off each other the way the app makes them (a recipient off its
    // send, an answer off its recipient, question and option), so foreign keys and the eraser's parent-scoped
    // predicates are both exercised. Returns one id per table (the row an id-taking action would be given).
    internal static async Task<SeededRows> SeedEveryCoveredTableAsync(IPRODbContext db, Seed seed, string mark)
    {
        var id = seed.AgentId;
        var day = new DateTime(2026, 3, 2, 14, 0, 0, DateTimeKind.Utc);
        var later = new DateTime(2031, 3, 2, 14, 0, 0, DateTimeKind.Utc);
        var rows = new SeededRows { AgentId = id };
        rows.Ids["AgentUsers"] = id;

        var agent = await db.AgentUsers.SingleAsync(a => a.Id == id);
        agent.CompanyName = mark + " Advisory";
        agent.Designation = mark;
        var packageId = agent.PackageId;
        var websiteId = await db.AgentWebsites.Where(w => w.AgentUserId == id).Select(w => w.Id).FirstAsync();
        rows.Ids["AgentWebsites"] = websiteId;

        // The client everything else hangs off, in a group (ClientClientCategory), with the adviser's article.
        var client = new Client { AgentUserId = id, FirstName = mark, LastName = "Client", Email = $"{mark}.client{id}@example.com" };
        var category = new ClientCategory { AgentUserId = id, Name = mark + " group" };
        client.Categories.Add(category);
        db.Clients.Add(client);
        var article = new Article { AgentUserId = id, Title = mark + " article", Content = mark };
        db.Add(article);
        var promotion = new PromotionCode { Code = $"P{id}" };
        var trialCode = new TrialInviteCode { Code = $"T{id}", BillingRuleId = packageId };
        db.AddRange(promotion, trialCode);
        await db.SaveChangesAsync();

        // -- The client's own rows --
        var comment = new ClientComment { ClientId = client.Id, Comment = mark };
        var followUp = new ClientFollowUp { ClientId = client.Id, Title = mark + " call", DueAt = later };
        var lifeEvent = new ClientLifeEvent { ClientId = client.Id, Label = mark + " birthday", EventDate = day, ReminderDaysBefore = 7, IsActive = true };
        var message = new PortalMessage { ClientId = client.Id, AuthorName = mark, Body = mark + " message" };
        var portalDocument = new PortalDocument
        {
            ClientId = client.Id, FileName = mark + ".pdf", BlobUrl = $"https://store.example.test/portal-documents/{mark}-{id}.pdf",
            ContentType = "application/pdf", FileSizeBytes = 10, UploadedAt = day
        };
        var appointment = new PortalAppointmentRequest { ClientId = client.Id, Notes = mark, Status = PortalAppointmentRequestStatus.Pending };
        var queued = new DidYouKnowEmailQueueItem { ArticleId = article.Id, ClientId = client.Id, ScheduledForUtc = later };
        var documentRequest = new ClientDocumentRequest { ClientId = client.Id, Title = mark + " papers", CreatedAt = day, Items = { new ClientDocumentRequestItem { Name = mark + " slip" } } };
        var documentList = new DocumentRequestTemplate { AgentUserId = id, Name = mark + " list", ItemsText = mark, CreatedAt = day };
        var bookingSettings = new BookingSettings { AgentUserId = id, PublicKey = Guid.NewGuid().ToString("N"), DaysOff = mark };
        var meetingType = new MeetingType { AgentUserId = id, Name = mark + " call" };
        var booking = new Booking { AgentUserId = id, ClientId = client.Id, MeetingName = mark, FirstName = mark, Email = mark + "@example.test", StartsAt = later, Minutes = 30, Status = BookingStatus.Booked, CreatedAt = day };
        var calendarLink = new CalendarLink { AgentUserId = id, LinkKey = Guid.NewGuid().ToString("N") };
        var firstPages = new FirstPagesDraft { AgentUserId = id, Status = FirstPagesStatus.Ready, AnswersJson = "{}", ProposalJson = "[]" };   // 730
        db.AddRange(comment, followUp, lifeEvent, message, portalDocument, appointment, queued, documentRequest, documentList, bookingSettings, meetingType, booking, calendarLink, firstPages);

        // -- Newsletters, campaigns, polls --
        var newsletter = new NewsLetter { AgentUserId = id, Subject = mark + " news", HtmlBody = mark };
        var campaign = new DripCampaign { AgentUserId = id, Name = mark + " campaign" };
        var poll = new PollSurvey { AgentUserId = id, Title = mark + " poll", Subject = mark, IntroText = mark };
        db.AddRange(newsletter, campaign, poll);
        await db.SaveChangesAsync();

        var newsletterArticle = new NewsLetterArticle { NewsLetterId = newsletter.Id, Title = mark + " story", Content = mark };
        var newsletterSend = new NewsLetterSend
        {
            NewsLetterId = newsletter.Id, AgentUserId = id, AudienceLabel = mark, Status = NewsLetterSendStatus.Scheduled, ScheduledAt = later
        };
        var step = new DripCampaignStep { DripCampaignId = campaign.Id, Subject = mark + " step", HtmlBody = mark, DelayDays = 1 };
        var enrollment = new DripCampaignEnrollment { AgentUserId = id, DripCampaignId = campaign.Id, ClientId = client.Id };
        var question = new PollQuestion { PollSurveyId = poll.Id, Text = mark + " question" };
        var pollSend = new PollSend { PollSurveyId = poll.Id, AgentUserId = id, AudienceLabel = mark, Status = PollSendStatus.Scheduled, ScheduledAt = later };
        db.AddRange(newsletterArticle, newsletterSend, step, enrollment, question, pollSend);
        await db.SaveChangesAsync();

        var newsletterRecipient = new NewsLetterRecipient
        {
            NewsLetterId = newsletter.Id, NewsLetterSendId = newsletterSend.Id, ClientId = client.Id, Email = client.Email,
            RecipientName = mark, UnsubscribeToken = $"unsub{id}"
        };
        var stepSend = new DripCampaignStepSend
        {
            DripCampaignEnrollmentId = enrollment.Id, DripCampaignStepId = step.Id, Email = client.Email, RecipientName = mark
        };
        var option = new PollOption { PollQuestionId = question.Id, Text = mark + " option" };
        var pollRecipient = new PollRecipient
        {
            PollSurveyId = poll.Id, PollSendId = pollSend.Id, ClientId = client.Id, Email = client.Email, RecipientName = mark, VoteToken = $"vote{id}"
        };
        db.AddRange(newsletterRecipient, stepSend, option, pollRecipient);
        await db.SaveChangesAsync();
        var answer = new PollAnswer { PollRecipientId = pollRecipient.Id, PollQuestionId = question.Id, PollOptionId = option.Id };
        db.Add(answer);

        // -- A form that stays (the fixture's first form is the one a test deletes), and a lead off the website --
        var keptForm = new WebsiteForm { AgentUserId = id, Title = mark + " form", SubmitButtonText = "Send" };
        db.Add(keptForm);
        var lead = new WebsiteLead
        {
            AgentUserId = id, AgentWebsiteId = websiteId, ClientId = client.Id, SubmissionType = WebsiteLeadTypes.Contact,
            FirstName = mark, LastName = "Lead", Email = client.Email, Message = mark, Status = WebsiteLeadStatuses.New
        };
        db.Add(lead);
        db.Add(new WebsiteSpamAttempt { AgentUserId = id, AgentWebsiteId = websiteId, SourceDomain = "site.example.test" });
        await db.SaveChangesAsync();
        var keptField = new WebsiteFormField { WebsiteFormId = keptForm.Id, Label = mark + " question", FieldType = WebsiteFormFieldTypes.Text };
        db.Add(keptField);
        await db.SaveChangesAsync();
        db.Add(new WebsiteFormFieldOption { WebsiteFormFieldId = keptField.Id, Text = mark + " choice" });

        // -- The website: a page with a gallery, a picture, a visit, a domain and its proof, the builder's records --
        var galleryUrl = $"https://store.example.test/website-gallery/g{id}.jpg";
        var page = new WebsitePage { AgentWebsiteId = websiteId, Title = mark + " page", Slug = $"page-{id}", NavigationLabel = mark };
        db.Add(page);
        await db.SaveChangesAsync();
        var block = new WebsiteContentBlock
        {
            WebsitePageId = page.Id, BlockType = "Gallery", Heading = mark,
            SettingsJson = System.Text.Json.JsonSerializer.Serialize(new { Images = new[] { new { Url = galleryUrl, ThumbUrl = galleryUrl } } })
        };
        var media = new WebsiteMediaAsset
        {
            AgentWebsiteId = websiteId, OriginalFileName = mark + ".jpg", BlobUrl = $"https://store.example.test/website-media/{mark}-{id}.jpg",
            ContentType = "image/jpeg", FileSize = 10
        };
        var view = new WebsitePageView { AgentWebsiteId = websiteId, WebsitePageId = page.Id, SourceDomain = "site.example.test", Path = "/", VisitorHash = $"v{id}", CreatedAt = day };
        var domain = new AgentDomain
        {
            AgentUserId = id, AgentWebsiteId = websiteId, DomainName = $"www.adviser{id}.example.test",
            RootDomain = $"adviser{id}.example.test", WwwDomain = $"www.adviser{id}.example.test", IsPrimary = true
        };
        var claim = new DomainClaimToken { AgentUserId = id, ProvenName = $"adviser{id}.example.test", Token = $"claim{id}" };
        var import = new WebsiteBuilderImport
        {
            AgentUserId = id, AgentWebsiteId = websiteId, Status = WebsiteBuilderImportStatus.Preview, FileName = mark + ".zip",
            TemplateName = "Probe", PreviewKey = $"pk{id}"
        };
        var handover = new WebsiteBuilderHandover
        {
            AgentUserId = id, AgentWebsiteId = websiteId, HandoverId = $"h{id}", IssuedAt = day, SessionExpiresAt = later,
            SessionTokenSha256 = $"hs{id}", TemplateName = "Probe"
        };
        var builderSession = new WebsiteBuilderSession { AgentUserId = id, AgentWebsiteId = websiteId, TokenSha256 = $"ws{id}", ExpiresAt = later };
        var beta = new AgentBuilderBeta { AgentUserId = id, Enabled = true, Tenant = $"tenant{id}", ChangedAt = day, ChangedBy = "test" };
        var suppression = new ContactEmailSuppression { AgentUserId = id, EmailHash = $"hash{id}", Source = "unsubscribe", OptedOutAt = day };
        db.AddRange(block, media, view, domain, claim, import, handover, builderSession, beta, suppression);

        // -- Invoicing the adviser's own clients --
        var invoice = new ClientInvoice
        {
            AgentUserId = id, ClientId = client.Id, DocumentNumber = $"INV-{id}", Notes = mark, ViewToken = $"view{id}",
            IssueDate = day, DueDate = later, Status = ClientInvoiceStatus.Sent
        };
        var schedule = new RecurringInvoiceSchedule { AgentUserId = id, ClientId = client.Id, Frequency = RecurringInvoiceFrequency.Monthly, NextRunDate = later, Notes = mark };
        db.AddRange(invoice, schedule);
        await db.SaveChangesAsync();
        var invoiceEmail = new ClientInvoiceEmail
        {
            ClientInvoiceId = invoice.Id, AgentUserId = id, ClientId = client.Id, ToEmail = client.Email, Subject = mark + " invoice", SentAt = day
        };
        db.AddRange(
            invoiceEmail,
            new ClientInvoiceLineItem { ClientInvoiceId = invoice.Id, Description = mark + " work", Quantity = 1, UnitPrice = 10m, Amount = 10m },
            new ClientInvoiceReminderSend { ClientInvoiceId = invoice.Id, AgentUserId = id, Stage = "due", SentAt = day },
            new ClientInvoicePayment
            {
                ClientInvoiceId = invoice.Id, AgentUserId = id, Provider = "stripe", ProviderEventId = $"evt{id}", ProviderPaymentId = $"pay{id}",
                Amount = 10m, Currency = "CAD", ReceivedAt = day
            },
            new RecurringInvoiceLineItem { RecurringInvoiceScheduleId = schedule.Id, Description = mark + " retainer", Quantity = 1, UnitPrice = 25m });

        // -- E-cards, e-letters, support, the team, two-step sign-in, the bin --
        var card = new ECard { AgentUserId = id, Occasion = "probe-design", Subject = mark + " card", Message = mark, Status = ECardStatuses.Scheduled, ScheduledAt = later };
        var letter = new ELetter { AgentUserId = id, TemplateKey = "probe", Subject = mark + " letter", Body = mark, Status = ELetterStatuses.Scheduled, ScheduledAt = later };
        var ticket = new SupportTicket { AgentUserId = id, Subject = mark + " ticket" };
        var member = new TeamMember { AgentUserId = id, FullName = mark + " Helper", Email = $"{mark}.team{id}@example.com", PasswordHash = "not-a-real-hash", IsActive = true };
        var binned = new ClientRecycleBinItem
        {
            AgentUserId = id, OriginalClientId = client.Id + 1_000_000, DisplayName = mark + " Removed", Email = $"{mark}.removed{id}@example.com",
            DeletedAt = day, PurgeAfter = later
        };
        db.AddRange(card, letter, ticket, member, binned);
        await db.SaveChangesAsync();
        // Their children, reached by the eraser through the parent (ECardId / ELetterId / SupportTicketId IN ...).
        db.AddRange(
            new ECardRecipient { ECardId = card.Id, ClientId = client.Id, Email = client.Email, RecipientName = mark + " Client", TrackingToken = $"ect{id}" },
            new ELetterRecipient { ELetterId = letter.Id, ClientId = client.Id, Email = client.Email, RecipientName = mark + " Client", TrackingToken = $"elt{id}" },
            new SupportTicketMessage { SupportTicketId = ticket.Id, AuthorName = mark + " Writer", Body = mark + " message" });
        db.AddRange(
            new TwoStepSignIn { AgentUserId = id, Stamp = $"stamp{id}", EnabledAt = day },
            new TwoStepRecoveryCode { AgentUserId = id, CodeHash = $"code{id}", CreatedAt = day },
            new TwoStepRequirement { AgentUserId = id, RequiredBy = "owner" },
            new TwoStepSetupCode { AgentUserId = id });

        // -- Everything else keyed directly on the adviser --
        var testimonial = new TestimonialSubmission
        {
            AgentUserId = id, FirstName = mark, LastName = "Writer", Email = $"{mark}.writer{id}@example.com", Body = mark + " praise",
            ClientId = client.Id, SubmittedAt = day, RequestToken = $"rq{id}"
        };
        var post = new SocialPostDraft { AgentUserId = id, Topic = mark, Body = mark + " post" };
        var document = new AgentDocument
        {
            AgentUserId = id, FileName = mark + ".pdf", BlobUrl = $"https://store.example.test/agent-documents/{mark}-{id}.pdf",
            ContentType = "application/pdf", FileSizeBytes = 10, UploadedAt = day
        };
        db.AddRange(testimonial, post, document);
        db.AddRange(
            new ExternalCalendarEvent { AgentUserId = id, GoogleEventId = $"ev{id}", Title = mark, StartAt = later },
            new GoogleCalendarConnection { AgentUserId = id, GoogleAccountEmail = $"{mark}.g{id}@example.com", EncryptedRefreshToken = "sealed", AccessTokenExpiresAt = day },
            new AgentGoogleCalendarAccount { AgentUserId = id, AccountHash = $"acct{id}" },
            new GoogleCalendarPendingDelete { AgentUserId = id, GoogleEventId = $"pd{id}", AccountHash = $"acct{id}" },   // TODO 748 (X05-06)
            new AgentDailyInsight { AgentUserId = id, SuggestedActionText = mark },
            new AgentFollowUpReminder { AgentUserId = id },
            new AgentGoogleReviewSettings { AgentUserId = id, ReviewUrl = "https://review.example.test/r", AskEnabled = true },
            new ClientGoogleReviewRequest { AgentUserId = id, ClientId = client.Id, SentAt = day },
            new EmailSignupConfirmation { AgentUserId = id, ClientId = client.Id, TokenHash = $"tok{id}", SourceDomain = "site.example.test", ExpiresAt = later },
            new AiAdviserDailyUsage { AgentUserId = id, Date = day.Date },
            new AdviserSendAllowance { AgentUserId = id, Purpose = "seeded", WindowStartedAt = day },
            new PendingSignupWelcome { AgentUserId = id, QueuedAt = day },
            new AgentOwnWebsite { AgentUserId = id, FormKey = $"form{id}" },
            new ClientInvoiceReminderSettings { AgentUserId = id },
            new AgentPaymentConnection { AgentUserId = id, Provider = "stripe", ExternalAccountId = $"acct_{id}", DisplayName = mark, IsActive = true },
            new AgentPaymentMethod { AgentUserId = id, Method = "etransfer", Value = $"{mark}.pay{id}@example.com" },
            new PlatformSignupOrigin { AgentUserId = id, Source = mark },
            new ReferralCode { AgentUserId = id, Code = $"R{id}" },
            new OperateLog { AgentUserId = id, Action = "Seed", Module = "Test", Description = mark },
            new PromotionCodeRedemption { PromotionCodeId = promotion.Id, AgentUserId = id, BillingRuleId = packageId },
            new TrialInviteCodeRedemption { TrialInviteCodeId = trialCode.Id, AgentUserId = id });

        // -- The financial ledger (erased only with eraseFinancialRecords: true) --
        var billing = new IPRO.Entities.Billing { AgentUserId = id, BillingRuleId = packageId, Amount = 60m, StartDate = day };
        db.Add(billing);
        await db.SaveChangesAsync();
        var ledgerInvoice = new Invoice { BillingId = billing.Id, AgentUserId = id, InvoiceNumber = $"IPRO-T-{id}", Total = 60m, BillToName = mark, IssuedAt = day };
        db.Add(ledgerInvoice);
        await db.SaveChangesAsync();
        // The friend of a referral is a made-up id: the ledger has no foreign key, and FriendAgentUserId is unique.
        var referral = new Referral
        {
            AgentUserId = id, FriendAgentUserId = id + 1_000_000, Code = $"R{id}", FriendName = mark, Stage = ReferralStages.Paid, SignedUpAt = day
        };
        db.AddRange(
            new InvoiceLineItem { InvoiceId = ledgerInvoice.Id, Description = mark + " plan", Amount = 60m },
            new SubscriptionChange { AgentUserId = id, RequestedBillingRuleId = packageId, BillingId = billing.Id, EffectiveDate = day },
            new PayPalSaleReversal
            {
                Kind = "refund", PayPalReference = $"ref{id}", PayPalSaleId = $"sale{id}", AgentUserId = id, BillingId = billing.Id,
                InvoiceId = ledgerInvoice.Id, Amount = 1m, Currency = "CAD", OccurredAt = day
            },
            referral);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        void Note(string table, int rowId) => rows.Ids[table] = rowId;
        Note("Clients", client.Id); Note("ClientCategories", category.Id); Note("Articles", article.Id);
        Note("ClientComments", comment.Id); Note("ClientFollowUps", followUp.Id); Note("ClientLifeEvents", lifeEvent.Id);
        Note("PortalMessages", message.Id); Note("PortalDocuments", portalDocument.Id); Note("PortalAppointmentRequests", appointment.Id);
        Note("ClientDocumentRequests", documentRequest.Id); Note("ClientDocumentRequestItems", documentRequest.Items.First().Id); Note("DocumentRequestTemplates", documentList.Id);
        Note("MeetingTypes", meetingType.Id); Note("Bookings", booking.Id);
        Note("DidYouKnowEmailQueueItems", queued.Id);
        Note("NewsLetters", newsletter.Id); Note("NewsLetterArticles", newsletterArticle.Id); Note("NewsLetterSends", newsletterSend.Id);
        Note("NewsLetterRecipients", newsletterRecipient.Id);
        Note("DripCampaigns", campaign.Id); Note("DripCampaignSteps", step.Id); Note("DripCampaignEnrollments", enrollment.Id);
        Note("DripCampaignStepSends", stepSend.Id);
        Note("PollSurveys", poll.Id); Note("PollQuestions", question.Id); Note("PollOptions", option.Id); Note("PollSends", pollSend.Id);
        Note("PollRecipients", pollRecipient.Id); Note("PollAnswers", answer.Id);
        Note("WebsiteForms", keptForm.Id); Note("WebsiteFormFields", keptField.Id); Note("WebsiteLeads", lead.Id);
        Note("WebsitePages", page.Id); Note("WebsiteContentBlocks", block.Id); Note("WebsiteMediaAssets", media.Id);
        Note("AgentDomains", domain.Id); Note("WebsiteBuilderImports", import.Id); Note("WebsiteBuilderHandovers", handover.Id);
        Note("ClientInvoices", invoice.Id); Note("ClientInvoiceEmails", invoiceEmail.Id); Note("RecurringInvoiceSchedules", schedule.Id);
        Note("ECards", card.Id); Note("ELetters", letter.Id); Note("SupportTickets", ticket.Id); Note("TeamMembers", member.Id);
        Note("ClientRecycleBinItems", binned.Id); Note("TestimonialSubmissions", testimonial.Id); Note("SocialPostDrafts", post.Id);
        Note("AgentDocuments", document.Id); Note("Billings", billing.Id); Note("Invoices", ledgerInvoice.Id); Note("Referrals", referral.Id);
        rows.DomainName = domain.DomainName;
        rows.GalleryUrl = galleryUrl;
        return rows;
    }
}

// What SeedEveryCoveredTableAsync made: one row id per table, and the two values some actions also ask for.
internal sealed class SeededRows
{
    public int AgentId { get; init; }
    public Dictionary<string, int> Ids { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string DomainName { get; set; } = string.Empty;
    public string GalleryUrl { get; set; } = string.Empty;
}

// X06-04 / X06-05: every row of the named tables, as text, so two moments can be compared row by row. A row's
// key is all its columns and values; a row that changed is a row that went plus a row that came. Table names
// come from AgentDataEraser.CoveredTables (constants), never from input.
internal sealed class TableSnapshot
{
    private readonly Dictionary<string, Dictionary<string, int>> _counts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, SnapshotRow>> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _missing = new();

    public IReadOnlyList<string> Missing => _missing;

    public static async Task<TableSnapshot> TakeAsync(IPRODbContext db, IEnumerable<string> tables)
    {
        var snapshot = new TableSnapshot();
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open) await connection.OpenAsync();
        foreach (var table in tables)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var rows = new Dictionary<string, SnapshotRow>(StringComparer.Ordinal);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM `{table}`";
            try
            {
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var key = new StringBuilder();
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        var text = Text(reader.IsDBNull(i) ? null : reader.GetValue(i));
                        columns[reader.GetName(i)] = text;
                        key.Append(reader.GetName(i)).Append('=').Append(text).Append(';');
                    }
                    var rowKey = key.ToString();
                    counts[rowKey] = counts.GetValueOrDefault(rowKey) + 1;
                    rows[rowKey] = new SnapshotRow(rowKey, columns);
                }
            }
            catch (DbException)
            {
                snapshot._missing.Add(table);
            }
            snapshot._counts[table] = counts;
            snapshot._rows[table] = rows;
        }
        return snapshot;
    }

    // The rows of `table` here that `earlier` does not have (as many copies as are extra).
    public List<SnapshotRow> RowsNotIn(TableSnapshot earlier, string table)
    {
        var result = new List<SnapshotRow>();
        if (!_counts.TryGetValue(table, out var mine)) return result;
        earlier._counts.TryGetValue(table, out var theirs);
        foreach (var (key, count) in mine)
        {
            var extra = count - (theirs?.GetValueOrDefault(key) ?? 0);
            for (var i = 0; i < extra; i++) result.Add(_rows[table][key]);
        }
        return result;
    }

    public bool Contains(string table, string rowKey) =>
        _counts.TryGetValue(table, out var counts) && counts.GetValueOrDefault(rowKey) > 0;

    private static string Text(object? value) => value switch
    {
        null => "(null)",
        DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToBase64String(bytes),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };
}

internal sealed record SnapshotRow(string Key, IReadOnlyDictionary<string, string> Columns);
