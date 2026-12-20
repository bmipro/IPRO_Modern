using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace IPRO.DataAccess;

// Complete removal of one agent's data.
//
// Why raw SQL rather than EF: deleting an AgentUser through EF only cascades entities it has loaded,
// so a declarative table map that deletes by predicate is the only way to guarantee nothing is
// orphaned. A 2026-08-04 note here claimed the schema had NO foreign keys -- that was WRONG: both
// apps run MigrateAsync at startup and the EF migrations create ~48 FK constraints, several with
// ON DELETE CASCADE. On 2026-08-14 that false assumption destroyed a retained invoice: deleting the
// AgentUsers row cascaded Billings -> Invoices -> InvoiceLineItems at the DATABASE level, behind
// this class's back, after it had carefully skipped those tables (see the Bob2Mot post-mortem in
// DOCS/TODO.md). FinancialLedgerSchemaGuard now drops every CASCADE path into the financial ledger
// at startup, and RunAsync below counts retained rows BEFORE deleting and re-counts after, so any
// future cascade shows up as a loud RetentionShortfall instead of a silent "0 retained".
//
// The same map drives PreviewAsync, so "what would be deleted" and "what was deleted" can never drift
// apart: they are the same list of predicates, counted instead of executed.
//
// ADDING A NEW AGENT-OWNED TABLE? Add it here. tests/IPRO.IntegrationTests/AgentDataEraserCoverageTests
// fails the build if you don't: it compares CoveredTables against every table in the live schema that
// has an AgentUserId column. Until 2026-08-15 that test was only ever promised by this comment, and in
// its absence two tables went missing from the map and one entry named a table that never existed.
//
// MEMBERSHIP IS NOT REACHABILITY. The coverage tests assert a table is IN this map. They cannot
// assert the predicate still MATCHES anything, and that is a different failure with the same
// appearance of safety: WebsiteFormSubmissionAnswers was in the map, the preview reported 0, the
// erase deleted 0, and the rows survived every audit -- because the agent's own Delete button had
// already removed the parent the predicate selected through (fixed 2026-08-17, see the note on that
// entry below).
//
// So: a parent-scoped predicate is only safe if NOTHING outside this class can delete that parent
// first. Before writing one, name the delete action for the parent and say why it cannot run before
// an erasure. Prefer anchoring on the agent id directly, or on a table only the erasers delete.
//
// Audited 2026-08-17. Safe today ONLY because no delete action exists for the parent -- if you add
// one, come back here first: NewsLetterArticles/NewsLetterRecipients (no newsletter delete),
// ECardRecipients, ELetterRecipients, SupportTicketMessages, ClientInvoiceLineItems,
// InvoiceLineItems. Safe for a stronger reason -- a real ON DELETE CASCADE, or the agent UI refuses
// to delete a parent that has children: WebsiteContentBlocks, WebsiteMediaAssets, WebsitePageViews,
// and the whole Polls family.
public static class AgentDataEraser
{
    // Child rows first. Ordering is not required for correctness (no FKs exist) but keeps the report
    // readable and stays correct if constraints are ever added.
    private static readonly (string Table, string Where)[] Map =
    {
        // -- Client-owned children (scoped through the agent's own client list) --
        ("ClientComments",              "ClientId IN (SELECT Id FROM Clients WHERE AgentUserId = @agentId)"),
        ("ClientFollowUps",             "ClientId IN (SELECT Id FROM Clients WHERE AgentUserId = @agentId)"),
        ("ClientLifeEvents",            "ClientId IN (SELECT Id FROM Clients WHERE AgentUserId = @agentId)"),
        ("PortalMessages",              "ClientId IN (SELECT Id FROM Clients WHERE AgentUserId = @agentId)"),
        ("PortalDocuments",             "ClientId IN (SELECT Id FROM Clients WHERE AgentUserId = @agentId)"),
        ("ClientDocumentRequestItems",  "ClientDocumentRequestId IN (SELECT Id FROM ClientDocumentRequests WHERE ClientId IN (SELECT Id FROM Clients WHERE AgentUserId = @agentId))"),   // 660
        ("ClientDocumentRequests",      "ClientId IN (SELECT Id FROM Clients WHERE AgentUserId = @agentId)"),
        ("DocumentRequestTemplates",    "AgentUserId = @agentId"),
        ("Bookings",                    "AgentUserId = @agentId"),   // 658
        ("MeetingTypes",                "AgentUserId = @agentId"),
        ("BookingSettings",             "AgentUserId = @agentId"),
        ("CalendarLinks",               "AgentUserId = @agentId"),   // 774
        ("FirstPagesDrafts",            "AgentUserId = @agentId"),   // 730: the answers and the proposed wording
        ("PortalAppointmentRequests",   "ClientId IN (SELECT Id FROM Clients WHERE AgentUserId = @agentId)"),
        // Queued but unsent "Did You Know" article emails -- scheduled mail that must not outlive the agent.
        ("DidYouKnowEmailQueueItems",   "ClientId IN (SELECT Id FROM Clients WHERE AgentUserId = @agentId)"),
        // The client<->category join. EF names it with no Id column of its own, so it is scoped through
        // the client side. Cascades from Clients today, but listing it keeps the count honest and keeps
        // the erasure correct if that constraint is ever dropped -- which is exactly what the ledger
        // guard now does to the financial tables.
        ("ClientClientCategory",        "ClientsId IN (SELECT Id FROM Clients WHERE AgentUserId = @agentId)"),

        // -- Newsletters --
        ("NewsLetterArticles",          "NewsLetterId IN (SELECT Id FROM NewsLetters WHERE AgentUserId = @agentId)"),
        ("NewsLetterRecipients",        "NewsLetterId IN (SELECT Id FROM NewsLetters WHERE AgentUserId = @agentId)"),
        ("NewsLetterSends",             "AgentUserId = @agentId"),
        ("NewsLetters",                 "AgentUserId = @agentId"),

        // -- Drip campaigns --
        ("DripCampaignStepSends",       "DripCampaignEnrollmentId IN (SELECT Id FROM DripCampaignEnrollments WHERE AgentUserId = @agentId)"),
        ("DripCampaignEnrollments",     "AgentUserId = @agentId"),
        ("DripCampaignSteps",           "DripCampaignId IN (SELECT Id FROM DripCampaigns WHERE AgentUserId = @agentId)"),
        ("DripCampaigns",               "AgentUserId = @agentId"),

        // -- Polls and surveys --
        ("PollAnswers",                 "PollRecipientId IN (SELECT Id FROM PollRecipients WHERE PollSurveyId IN (SELECT Id FROM PollSurveys WHERE AgentUserId = @agentId))"),
        ("PollRecipients",              "PollSurveyId IN (SELECT Id FROM PollSurveys WHERE AgentUserId = @agentId)"),
        ("PollOptions",                 "PollQuestionId IN (SELECT Id FROM PollQuestions WHERE PollSurveyId IN (SELECT Id FROM PollSurveys WHERE AgentUserId = @agentId))"),
        ("PollQuestions",               "PollSurveyId IN (SELECT Id FROM PollSurveys WHERE AgentUserId = @agentId)"),
        ("PollSends",                   "AgentUserId = @agentId"),
        ("PollSurveys",                 "AgentUserId = @agentId"),

        // -- Custom forms --
        //
        // Anchored on the LEAD first, and that ordering is the whole point. Submission answers are
        // DESIGNED to outlive the form: WebsiteFormSubmissionAnswer snapshots FieldLabel/FieldType at
        // submission time, DOCS/17_FORMS.md promises the agent their past submissions survive a form
        // delete, and WebsiteLeadsController.Details renders them off WebsiteLeadId. So deleting them
        // when the form goes is not an option -- but anchoring the ERASER on the form meant that the
        // moment an agent used FormsController.Delete, this predicate matched nothing and every
        // answer row became permanently unerasable. There is no FK to catch it either; the form
        // family is created by raw DDL with no FOREIGN KEY clause.
        //
        // WebsiteLeads is the durable anchor: it carries AgentUserId directly, it is in this map
        // below and deleted AFTER this row, no answer can exist without one (the write path saves the
        // lead first and back-fills WebsiteLeadId), and nothing outside this class deletes a lead.
        // The form-side clause is kept as an OR for the reverse orphan and to document both routes.
        //
        // Rejected: a denormalised AgentUserId column (silently 0 on every existing row) and a real
        // FK (ADD CONSTRAINT fails at boot on exactly the databases that already have orphans).
        // Predicates must contain no literal { or } -- ExecuteSqlRawAsync runs them through
        // string.Format. @agentId may repeat; the Replace at the bottom of this file is replace-all.
        ("WebsiteFormSubmissionAnswers","(WebsiteLeadId IN (SELECT Id FROM WebsiteLeads WHERE AgentUserId = @agentId)) OR (WebsiteFormId IN (SELECT Id FROM WebsiteForms WHERE AgentUserId = @agentId))"),
        ("WebsiteFormFieldOptions",     "WebsiteFormFieldId IN (SELECT Id FROM WebsiteFormFields WHERE WebsiteFormId IN (SELECT Id FROM WebsiteForms WHERE AgentUserId = @agentId))"),
        ("WebsiteFormFields",           "WebsiteFormId IN (SELECT Id FROM WebsiteForms WHERE AgentUserId = @agentId)"),
        ("WebsiteForms",                "AgentUserId = @agentId"),

        // -- Website --
        ("ContactEmailSuppressions",    "AgentUserId = @agentId"), // 624: the opt-outs of contacts they deleted
        ("WebsiteBuilderImports",       "AgentUserId = @agentId"), // 571: the record of a builder import goes with the adviser
        ("WebsiteBuilderHandovers",     "AgentUserId = @agentId"), // 572: and so does the record of a site handed to the builder
        ("WebsiteBuilderSessions",      "AgentUserId = @agentId"), // 585: the passes and sessions iPro gave the builder for them
        ("AgentBuilderBeta",            "AgentUserId = @agentId"), // 585: their Beta switch (the builder is told to erase their draft: see RunAsync)
        ("WebsiteContentBlocks",        "WebsitePageId IN (SELECT Id FROM WebsitePages WHERE AgentWebsiteId IN (SELECT Id FROM AgentWebsites WHERE AgentUserId = @agentId))"),
        ("WebsitePages",                "AgentWebsiteId IN (SELECT Id FROM AgentWebsites WHERE AgentUserId = @agentId)"),
        ("WebsiteMediaAssets",          "AgentWebsiteId IN (SELECT Id FROM AgentWebsites WHERE AgentUserId = @agentId)"),
        ("WebsitePageViews",            "AgentWebsiteId IN (SELECT Id FROM AgentWebsites WHERE AgentUserId = @agentId)"),
        ("WebsiteLeads",                "AgentUserId = @agentId"),
        ("WebsiteSpamAttempts",         "AgentUserId = @agentId"),
        ("AgentWebsites",               "AgentUserId = @agentId"),
        ("AgentDomains",                "AgentUserId = @agentId"),
        ("DomainClaimTokens",           "AgentUserId = @agentId"), // 592: the adviser's proof values

        // -- Agent billing housekeeping (the financial LEDGER lives in FinancialMap below) --
        ("PromotionCodeRedemptions",    "AgentUserId = @agentId"),
        ("TrialInviteCodeRedemptions",  "AgentUserId = @agentId"),

        // -- Client invoicing (the agent charging their own clients) --
        ("ClientInvoiceEmails",         "ClientInvoiceId IN (SELECT Id FROM ClientInvoices WHERE AgentUserId = @agentId)"),
        ("ClientInvoiceLineItems",      "ClientInvoiceId IN (SELECT Id FROM ClientInvoices WHERE AgentUserId = @agentId)"),
        ("ClientInvoices",              "AgentUserId = @agentId"),
        ("RecurringInvoiceLineItems",   "RecurringInvoiceScheduleId IN (SELECT Id FROM RecurringInvoiceSchedules WHERE AgentUserId = @agentId)"),
        ("RecurringInvoiceSchedules",   "AgentUserId = @agentId"),

        // -- E-Cards and E-Letters (recipients carry scheduled sends) --
        ("ECardRecipients",             "ECardId IN (SELECT Id FROM ECards WHERE AgentUserId = @agentId)"),
        ("ECards",                      "AgentUserId = @agentId"),
        ("ELetterRecipients",           "ELetterId IN (SELECT Id FROM ELetters WHERE AgentUserId = @agentId)"),
        ("ELetters",                    "AgentUserId = @agentId"),

        // -- Support --
        ("SupportTicketMessages",       "SupportTicketId IN (SELECT Id FROM SupportTickets WHERE AgentUserId = @agentId)"),
        ("SupportTickets",              "AgentUserId = @agentId"),

        // -- Everything else keyed directly on the agent --
        // 593: two-step sign-in, the adviser's and their team members' (both carry the adviser's id).
        ("TwoStepRecoveryCodes",        "AgentUserId = @agentId"),
        ("TwoStepSignIns",              "AgentUserId = @agentId"),
        ("TwoStepRequirements",         "AgentUserId = @agentId"),
        ("TwoStepSetupCodes",           "AgentUserId = @agentId"),
        ("TeamMembers",                 "AgentUserId = @agentId"),
        ("ClientRecycleBinItems",       "AgentUserId = @agentId"), // 472: the bin goes with the agent
        ("Clients",                     "AgentUserId = @agentId"),
        ("ClientCategories",            "AgentUserId = @agentId"),
        ("Articles",                    "AgentUserId = @agentId"),
        // BannerSlides was listed here until 2026-08-15. No such table has ever existed -- TableExistsAsync
        // skipped it silently, so it read as coverage that was never real. Do not re-add it.
        // 683 (D03-15, batch 28): Schedulers, Coupons, CalendarEvents and Testimonials were listed here until
        // 2026-12-08. No code used the four tables, production's were empty (counted 2026-12-07), and
        // StartupSchemaRepair.DropUnusedEmptyTablesAsync drops them. Do not re-add them.
        ("ExternalCalendarEvents",      "AgentUserId = @agentId"),
        ("GoogleCalendarConnections",   "AgentUserId = @agentId"),
        // 632: which Google account the follow-ups were written to (a hash, kept past Disconnect).
        ("AgentGoogleCalendarAccounts", "AgentUserId = @agentId"),
        // TODO 748 (X05-06): events iPro still owed Google a delete for; with the connection gone nothing can try them.
        ("GoogleCalendarPendingDeletes", "AgentUserId = @agentId"),
        ("TestimonialSubmissions",      "AgentUserId = @agentId"),
        ("SocialPostDrafts",            "AgentUserId = @agentId"),
        ("AgentDailyInsights",          "AgentUserId = @agentId"),
        ("AgentDocuments",              "AgentUserId = @agentId"),
        // 498: the morning follow-ups email's switch and day-claim. Its foreign key cascades, but the map
        // is what the SuperAdmin erasure preview counts and what still works if a cascade is ever dropped
        // (AgentDataEraserCoverageTests caught its absence in the 498 gate, which is what it is for).
        ("AgentFollowUpReminders",      "AgentUserId = @agentId"),
        // 661: the Google review link and switch, and the requests clients were sent.
        ("AgentGoogleReviewSettings",   "AgentUserId = @agentId"),
        ("ClientGoogleReviewRequests",  "AgentUserId = @agentId"),
        // 678 (audit D-4): website sign-ups waiting for, or confirmed by, the person's click.
        ("EmailSignupConfirmations",    "AgentUserId = @agentId"),
        // 678 (audit F-4): their AI drafting per day.
        ("AiAdviserDailyUsages",        "AgentUserId = @agentId"),
        // 683 (W01-02, W03-01): the emails of one kind their account was sent lately.
        ("AdviserSendAllowances",       "AgentUserId = @agentId"),
        // 683 (W01-03): the welcome email their sign-up is still owed.
        ("PendingSignupWelcomes",       "AgentUserId = @agentId"),
        // 646: keep my own website.
        ("AgentOwnWebsites",            "AgentUserId = @agentId"),
        // 523 (slice 3): the adviser's invoice-reminder schedule and the stages sent per invoice.
        ("ClientInvoiceReminderSettings", "AgentUserId = @agentId"),
        ("ClientInvoiceReminderSends",  "AgentUserId = @agentId"),
        // 527: the adviser's payment processors and the payments they reported.
        ("AgentPaymentConnections",     "AgentUserId = @agentId"),
        ("ClientInvoicePayments",       "AgentUserId = @agentId"),
        ("AgentPaymentMethods",         "AgentUserId = @agentId"),
        ("PlatformSignupOrigins",       "AgentUserId = @agentId"),
        // 532: the adviser's Refer a Friend code goes with them (the ledger is in FinancialMap).
        ("ReferralCodes",               "AgentUserId = @agentId"),
        ("OperateLogs",                 "AgentUserId = @agentId"),

        // The agent row itself, last, and by raw SQL like everything else. Deleting it through EF
        // instead (_uow.AgentUsers.Remove) throws DbUpdateConcurrencyException "expected to affect 1
        // row(s), but actually affected 0": loading the agent also tracks its related entities, whose
        // rows the statements above have already removed, so EF then issues DELETEs for children that
        // are already gone. Never mix a tracking Remove with raw-SQL deletes over the same data.
        ("AgentUsers",                  "Id = @agentId")
    };

    // The financial ledger: what IPRO charged this agent and what they paid. Retained by default when
    // an agent is deleted (2026-08-12, owner decision): the business practice is to delete an agent
    // about a month after they cancel, but CRA expects sales and tax records kept for six years, a
    // returning ex-customer may ask for invoice copies, and the Revenue Report reads these very rows --
    // deleting them was silently rewriting the books (bob3test3's $335 vanished from the August bar
    // the moment the agent was deleted). Privacy law permits retaining financial records through an
    // erasure request; the bill-to snapshot ON the invoice keeps them printable with no AgentUser row.
    // eraseFinancialRecords: true is for QA/test agents only, where full shredding is the point.
    private static readonly (string Table, string Where)[] FinancialMap =
    {
        // Batch 23 (decision 44): PayPal refunds, reversals and disputes recorded against an invoice are money records: kept with it.
        ("PayPalSaleReversals",         "AgentUserId = @agentId"),
        ("InvoiceLineItems",            "InvoiceId IN (SELECT Id FROM Invoices WHERE AgentUserId = @agentId)"),
        ("Invoices",                    "AgentUserId = @agentId"),
        ("Billings",                    "AgentUserId = @agentId"),
        ("SubscriptionChanges",         "AgentUserId = @agentId"),
        // 532: the Refer a Friend ledger is a money record (rewards refunded, credit notes): kept with the invoices.
        // Keyed on the REFERRER; a deleted friend leaves the referrer's row as it is, the friend's name copied onto it.
        ("Referrals",                   "AgentUserId = @agentId")
    };

    // Every table either map touches. Exposed solely so AgentDataEraserCoverageTests can compare it
    // against the live schema and fail when a new agent-owned table lands without an entry above.
    // That test is the mechanism the header has always pointed at; before 2026-08-15 it did not exist,
    // and two tables (WebsiteSpamAttempts, ClientClientCategory) had in fact gone missing.
    public static IReadOnlyList<string> CoveredTables { get; } =
        Map.Concat(FinancialMap).Select(m => m.Table).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // Blobs the agent genuinely uploaded. Deliberately sourced from ownership records rather than from
    // every column that happens to hold an image URL: starter provisioning copies shared library URLs
    // (WebsiteStarterArticle.ImageUrl) straight into the agent's own Article.ImageUrl, so deleting by
    // "any ImageUrl on an agent row" would destroy shared starter artwork for every future agent.
    // SharedAssetUrlsAsync re-checks that invariant at run time instead of trusting this comment.
    private static readonly (string Table, string Column, string Where)[] BlobSources =
    {
        ("AgentUsers",        "PhotoUrl", "Id = @agentId"),
        ("AgentWebsites",     "LogoUrl",  "AgentUserId = @agentId"),
        ("WebsiteMediaAssets","BlobUrl",  "AgentWebsiteId IN (SELECT Id FROM AgentWebsites WHERE AgentUserId = @agentId)"),
        ("AgentDocuments",    "BlobUrl",  "AgentUserId = @agentId"),
        ("PortalDocuments",   "BlobUrl",  "ClientId IN (SELECT Id FROM Clients WHERE AgentUserId = @agentId)"),
        // Article images are the mixed case this whole shared-asset mechanism exists for: an agent can
        // upload their own (ArticlesController -> the article-media container), but starter
        // provisioning also copies WebsiteStarterArticle.ImageUrl verbatim into Article.ImageUrl. Both
        // land in the same column, so the URL alone doesn't say who owns it -- SharedAssetUrlsAsync
        // decides, keeping starter artwork and deleting only what this agent actually uploaded.
        ("Articles",          "ImageUrl", "AgentUserId = @agentId")
    };

    // URLs that belong to the shared library and must survive any single agent's deletion.
    private static readonly (string Table, string Column)[] SharedAssetSources =
    {
        ("WebsiteStarterArticles", "ImageUrl"),
        ("WebsiteStarterBlocks",   "ImageUrl"),
        ("ECardDesigns",           "ImageUrl")
    };

    public static Task<AgentErasureReport> PreviewAsync(IPRODbContext db, int agentId, bool eraseFinancialRecords = false, CancellationToken ct = default) =>
        RunAsync(db, agentId, execute: false, eraseFinancialRecords, ct);

    // referenceCheck: "is this file still named by a row?", BlobReferences.IsReferencedAsync unless a test gives its own.
    public static Task<AgentErasureReport> EraseAsync(IPRODbContext db, int agentId, bool eraseFinancialRecords = false, CancellationToken ct = default,
        Func<IPRODbContext, string, CancellationToken, Task<bool>>? referenceCheck = null) =>
        RunAsync(db, agentId, execute: true, eraseFinancialRecords, ct, referenceCheck);

    private static async Task<AgentErasureReport> RunAsync(IPRODbContext db, int agentId, bool execute, bool eraseFinancialRecords, CancellationToken ct,
        Func<IPRODbContext, string, CancellationToken, Task<bool>>? referenceCheck = null)
    {
        var lines = new List<AgentErasureLine>();
        var retained = new List<AgentErasureLine>();

        // Blob URLs must be collected BEFORE the rows are deleted -- afterwards there is nothing left
        // to read them from, and the files would be stranded in blob storage forever.
        var (blobs, skipped) = await CollectBlobsAsync(db, agentId, ct);

        // Retained financial rows are counted BEFORE any deletion, deliberately. On 2026-08-14 an FK
        // cascade (Billings ON DELETE CASCADE from AgentUsers) destroyed the rows this class had
        // skipped, and the after-the-fact count reported "0 retained" as if nothing had ever existed.
        // Counting first means the report states what SHOULD survive; the re-count after deletion
        // (below) turns any discrepancy into an explicit shortfall instead of silence.
        if (!eraseFinancialRecords)
        {
            foreach (var (table, where) in FinancialMap)
            {
                if (!await TableExistsAsync(db, table, ct)) continue;
                var rows = await ScalarAsync(db, $"SELECT COUNT(*) FROM `{table}` WHERE {where}", agentId, ct);
                if (rows > 0) retained.Add(new AgentErasureLine(table, rows));
            }
        }

        // A5-M-ERASEATOMIC + audit findings C1/H9/H10 (2026-08-20). The ordering IS the design:
        //
        // 1. LOCKOUT FIRST. The account is deactivated before anything is destroyed --
        //    FindForSignInAsync refuses inactive agents -- so a partial failure can no longer leave
        //    a working login to an account whose files are already gone.
        // 2. ONE TRANSACTION, ROWS ONLY. The shred commits together or not at all. Nothing slow
        //    happens inside it: the shared-file re-check used to run here, holding write locks
        //    across ~66 tables while it issued ~30 queries per file, several of them unindexed
        //    LIKE scans over every agent's longtext (H9).
        // 3. RETENTION IS A VETO. If retained financial rows vanished during the shred -- the FK
        //    cascade that ate invoice IPRO-2026-000008 on 2026-08-14 -- the transaction is ROLLED
        //    BACK rather than committed with a warning after the fact (H10). Nothing is deleted,
        //    and the caller is told to delete nothing.
        // 4. THE SHARED-FILE CHECK RUNS AFTER COMMIT, and the CALLER deletes files only from the
        //    list this method returns (C1). The check needs the agent's own rows gone to tell
        //    "shared" from "mine", which is why it cannot happen before the shred.
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? shredTx = null;
        if (execute)
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE `AgentUsers` SET `IsActive` = 0 WHERE `Id` = {0}", new object[] { agentId }, ct);
            shredTx = await db.Database.BeginTransactionAsync(ct);
        }

        try
        {

        // 592: every address the agent's domain rows hold in Azure is written down for removal there, inside
        // the shred's transaction: it commits with the rows or not at all. The caller asks Azure after the
        // commit; whatever does not get through is asked again by the domain job (DomainCleanupQueue) instead
        // of being left bound with nothing on record -- how www.411trades.com could be taken over.
        // Without the table nothing would be removed from Azure and nothing would say so, so the shred stops
        // instead (rolled back below, the adviser locked out but intact; start-up creates the table).
        if (execute && !await TableExistsAsync(db, "DomainCleanups", ct))
        {
            throw new InvalidOperationException("The DomainCleanups table is missing, so the adviser's domains could not be recorded for removal from Azure. Nothing was deleted; restart the app (its start-up creates the table) and try again.");
        }
        if (execute)
        {
            var domainRows = await db.AgentDomains.AsNoTracking().Where(d => d.AgentUserId == agentId).ToListAsync(ct);
            foreach (var host in domainRows.SelectMany(AgentDomainHosts.HostsOf).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                await db.Database.ExecuteSqlRawAsync(
                    "INSERT INTO `DomainCleanups` (`HostName`, `FormerAgentUserId`, `Reason`, `CreatedAt`, `Attempts`, `LastError`, `Outcome`) VALUES ({0}, {1}, {2}, {3}, 0, '', '')",
                    new object[] { host, agentId, IPRO.Entities.DomainCleanupReasons.AgentDeleted, DateTime.UtcNow }, ct);
            }
        }

        var toDelete = eraseFinancialRecords ? Map.Concat(FinancialMap) : Map.AsEnumerable();

        // 585: the builder (Beta) may hold a draft of this adviser's site, under the name iPro gave them
        // (AgentBuilderBeta.Tenant). It is asked to erase it by a job that keeps asking until it has
        // (BuilderTenantErasures), and the request is written here, with the shred, before the
        // switch's row that holds the name is deleted.
        if (execute && await TableExistsAsync(db, "AgentBuilderBeta", ct) && await TableExistsAsync(db, "BuilderTenantErasures", ct))
        {
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO `BuilderTenantErasures` (`Tenant`, `CreatedAt`, `Attempts`, `LastError`) " +
                "SELECT `Tenant`, UTC_TIMESTAMP(6), 0, '' FROM `AgentBuilderBeta` WHERE `AgentUserId` = {0}",
                new object[] { agentId }, ct);
        }

        // 623: closing an account withdraws iPro's access at Google, as Disconnect does (the privacy policy
        // says so). Only the web app can read the token, so its Google Calendar job makes the call
        // (GoogleRevocations); the request is written here, before the connection's row is deleted.
        if (execute && await TableExistsAsync(db, "GoogleCalendarConnections", ct) && await TableExistsAsync(db, "GoogleRevocations", ct))
        {
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO `GoogleRevocations` (`EncryptedRefreshToken`, `CreatedAt`, `Attempts`) " +
                "SELECT `EncryptedRefreshToken`, UTC_TIMESTAMP(6), 0 FROM `GoogleCalendarConnections` " +
                "WHERE `AgentUserId` = {0} AND `EncryptedRefreshToken` <> ''",
                new object[] { agentId }, ct);
        }

        // 683 (audit 2026-11-26, D01-02; the owner's decision of 2026-12-01): deleting an adviser removed iPro's
        // record of their Stripe connection and left iPro authorised on their Stripe account, with nothing left
        // that knew the account's id. Each active Stripe connection's account id is written down here, with the
        // shred, before the connection's row is deleted; the web app (which has the Stripe keys) asks Stripe to
        // disconnect until Stripe confirms (StripeDeauthorizations, StripeDeauthorizationJob). Whether another
        // adviser still uses the same Stripe account is asked there, at the moment of the call.
        if (execute && await TableExistsAsync(db, "AgentPaymentConnections", ct) && await TableExistsAsync(db, "StripeDeauthorizations", ct))
        {
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO `StripeDeauthorizations` (`ExternalAccountId`, `CreatedAt`, `Attempts`) " +
                "SELECT `ExternalAccountId`, UTC_TIMESTAMP(6), 0 FROM `AgentPaymentConnections` " +
                "WHERE `AgentUserId` = {0} AND `Provider` = 'stripe' AND `IsActive` = 1 AND `ExternalAccountId` <> ''",
                new object[] { agentId }, ct);
        }

        foreach (var (table, where) in toDelete)
        {
            if (!await TableExistsAsync(db, table, ct)) continue;

            // ExecuteSqlRawAsync takes positional {0} placeholders, not named ones; the predicate uses
            // @agentId (repeated across subqueries), so swap every occurrence onto the same parameter.
            //
            // EF1002 suppressed deliberately: `table` and `where` are compile-time constants from Map
            // above and never reachable from a request. The one runtime value, agentId, goes through
            // the {0} placeholder as a real parameter -- it is not interpolated into the SQL text.
#pragma warning disable EF1002
            var rows = execute
                ? await db.Database.ExecuteSqlRawAsync(
                    $"DELETE FROM `{table}` WHERE {where.Replace("@agentId", "{0}")}",
                    new object[] { agentId }, ct)
                : await ScalarAsync(db, $"SELECT COUNT(*) FROM `{table}` WHERE {where}", agentId, ct);
#pragma warning restore EF1002

            if (rows > 0) lines.Add(new AgentErasureLine(table, rows));
        }

        // Re-count what should have been retained. If the numbers no longer match the pre-delete
        // counts, something outside this class (an FK cascade, a trigger, anything) destroyed
        // retained rows during the deletion -- exactly the failure mode that silently ate invoice
        // IPRO-2026-000008 on 2026-08-14. Surface it; never let it read as "there was nothing".
        var shortfall = 0;
        if (execute && !eraseFinancialRecords)
        {
            foreach (var line in retained)
            {
                var where = FinancialMap.First(f => f.Table == line.Table).Where;
                var now = await ScalarAsync(db, $"SELECT COUNT(*) FROM `{line.Table}` WHERE {where}", agentId, ct);
                if (now < line.Rows) shortfall += line.Rows - now;
            }
        }

        // H10: a detected retention violation is a VETO, not a footnote. Rolling back costs
        // nothing now that the shred is transactional, and committing a known loss of the
        // financial ledger is the one outcome this class exists to prevent. The caller sees an
        // empty blob list, so it deletes no files either -- the agent is left locked out and
        // otherwise whole, which is recoverable (Admin -> Activate).
        if (execute && shortfall > 0 && shredTx != null)
        {
            await shredTx.RollbackAsync(ct);
            return new AgentErasureReport(
                agentId, new List<AgentErasureLine>(), new List<string>(), skipped, retained, shortfall);
        }

        if (shredTx != null)
        {
            await shredTx.CommitAsync(ct);
            shredTx = null;   // committed: the finally-block dispose must not try to roll it back
        }

        // C1 + A5-H12: the "is this shared?" decision used to consult only the three library
        // tables, so erasing one agent could destroy a file OTHER agents still point at (broken
        // images on their pages and in already-delivered mail, no undo). With this agent's rows
        // now gone, any reference BlobReferences still finds belongs to someone else -- those
        // files move to the kept list.
        //
        // AFTER THE COMMIT on purpose (H9): it needs the rows gone, but it does not need the
        // locks, and it is by far the slowest part of an erasure.
        //
        // The list returned here is the ONLY list a caller may delete from. Until 2026-08-24 the
        // Admin controller deleted the unfiltered PREVIEW list before calling this method at all,
        // so this filter -- shipped and tested on 2026-08-18 -- never once protected production.
        //
        // 683 (D01-03): nothing here may throw. The rows are already gone for good, and an exception from one of
        // these checks (each is many queries; a time-out is plausible) used to leave this method as a failure: the
        // caller then wrote "nothing was deleted, rows intact, use Activate to restore" over an adviser who no
        // longer existed, deleted no file, and lost the list of files. A check that fails KEEPS its file and the
        // file is named in the report.
        var notChecked = new List<string>();
        if (execute && blobs.Count > 0)
        {
            var stillReferenced = new List<string>();
            if (referenceCheck != null)
            {
                // A check given by the caller (the tests' seam): asked file by file.
                foreach (var url in blobs)
                {
                    try
                    {
                        if (await referenceCheck(db, url, ct)) stillReferenced.Add(url);
                    }
                    catch (Exception)
                    {
                        notChecked.Add(url);
                    }
                }
            }
            else
            {
                // 683 (audit 2026-11-26, D01-10): fifty files a question. Asked one file at a time this was about
                // twenty queries a file, nine of them reading every adviser's stored text: an adviser with 300 files
                // was 6,000 queries inside SuperAdmin's Delete request. A batch whose question fails keeps all its
                // files and names them (the D01-03 rule), so one failure now leaves up to fifty "not checked"; it is
                // not asked again file by file, which against a database that is timing out would be a thousand more.
                foreach (var chunk in blobs.Chunk(BlobReferences.UrlsPerQuery))
                {
                    try
                    {
                        var counts = await BlobReferences.CountReferencesAsync(db, chunk, ct);
                        stillReferenced.AddRange(chunk.Where(u => counts.TryGetValue(u.Trim(), out var uses) && uses > 0));
                    }
                    catch (Exception)
                    {
                        notChecked.AddRange(chunk);
                    }
                }
            }
            if (stillReferenced.Count > 0)
            {
                blobs = blobs.Where(u => !stillReferenced.Contains(u, StringComparer.OrdinalIgnoreCase)).ToList();
                skipped = skipped.Concat(stillReferenced).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            if (notChecked.Count > 0)
            {
                blobs = blobs.Where(u => !notChecked.Contains(u, StringComparer.OrdinalIgnoreCase)).ToList();
            }
        }

        return new AgentErasureReport(agentId, lines, blobs, skipped, retained, shortfall) { BlobsNotChecked = notChecked };

        }
        finally
        {
            if (shredTx != null)
            {
                await shredTx.DisposeAsync();
            }
        }
    }

    private static async Task<(List<string> Blobs, List<string> Skipped)> CollectBlobsAsync(
        IPRODbContext db, int agentId, CancellationToken ct)
    {
        var shared = await SharedAssetUrlsAsync(db, ct);
        var found = new List<string>();

        foreach (var (table, column, where) in BlobSources)
        {
            if (!await TableExistsAsync(db, table, ct)) continue;
            found.AddRange(await StringsAsync(db,
                $"SELECT `{column}` FROM `{table}` WHERE ({where}) AND `{column}` IS NOT NULL AND `{column}` <> ''",
                agentId, ct));
        }

        // Gallery photos live inside a block's SettingsJson rather than a column of their own, so they
        // are the one source that needs parsing rather than selecting.
        found.AddRange(await GalleryUrlsAsync(db, agentId, ct));

        // 574: a logo that a Template Builder package replaced is named nowhere but in the kept copy
        // of the site (WebsiteBuilderImports.SnapshotJson). It is the agent's own upload: it goes too.
        found.AddRange(await KeptLogoUrlsAsync(db, agentId, ct));

        // 576: nor is a gallery's photo that only a Template Builder record still names: a gallery
        // that went out as a locked box and was deleted in iPro since (the hand-over's record), or one
        // on a page a package replaced (the kept copy of the site). The rows go with the agent; these
        // are the files they were holding.
        found.AddRange(await KeptGalleryUrlsAsync(db, agentId, ct));

        // 683 (audit 2026-11-26, D01-01): two more places where a row of the adviser's is the ONLY thing that still
        // names a file. A client in Recently Deleted has no document rows any more: its files are listed on the bin
        // item, kept for the 30 days a restore is possible. And a Template Builder look that is open holds pictures
        // named only in its own file map. The erasure deletes both kinds of row, and with them the last record of
        // those files: they stayed in storage for good, named by nothing, and the audit line said every file was
        // removed. They are the adviser's own (their clients' documents, their own uploads) and go with the rest,
        // through the same "does anything else still use it?" check as every other file.
        found.AddRange(await BinFileUrlsAsync(db, agentId, ct));
        found.AddRange(await LookFileUrlsAsync(db, agentId, ct));

        var distinct = found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (distinct.Where(u => !shared.Contains(u)).ToList(),
                distinct.Where(u => shared.Contains(u)).ToList());
    }

    // The files of the adviser's clients that are in Recently Deleted (ClientRecycleBinItems.BlobUrlsJson, a list of
    // addresses). Only files of the portal-documents container: the list holds whatever the client's rows held.
    private static async Task<List<string>> BinFileUrlsAsync(IPRODbContext db, int agentId, CancellationToken ct)
    {
        var urls = new List<string>();
        if (!await TableExistsAsync(db, "ClientRecycleBinItems", ct) || !await ColumnExistsAsync(db, "ClientRecycleBinItems", "BlobUrlsJson", ct)) return urls;
        foreach (var json in await StringsAsync(db,
                     "SELECT `BlobUrlsJson` FROM `ClientRecycleBinItems` WHERE (AgentUserId = @agentId) AND `BlobUrlsJson` IS NOT NULL AND `BlobUrlsJson` <> ''",
                     agentId, ct))
        {
            try
            {
                var listed = System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
                urls.AddRange(listed.Where(u => !string.IsNullOrWhiteSpace(u) && u.Contains("/portal-documents/", StringComparison.Ordinal)));
            }
            catch (System.Text.Json.JsonException) { }
        }
        return urls;
    }

    // The pictures a Template Builder look made for itself (WebsiteBuilderImports.AssetMapJson of a row in Preview:
    // entries it created, with no media-library row of their own). Only files of the website-media container.
    private static async Task<List<string>> LookFileUrlsAsync(IPRODbContext db, int agentId, CancellationToken ct)
    {
        var urls = new List<string>();
        if (!await TableExistsAsync(db, "WebsiteBuilderImports", ct) || !await ColumnExistsAsync(db, "WebsiteBuilderImports", "AssetMapJson", ct)) return urls;
        foreach (var json in await StringsAsync(db,
                     "SELECT `AssetMapJson` FROM `WebsiteBuilderImports` WHERE (AgentUserId = @agentId) AND `Status` = 'Preview' AND `AssetMapJson` IS NOT NULL AND `AssetMapJson` <> ''",
                     agentId, ct))
        {
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
                foreach (var image in document.RootElement.EnumerateArray())
                {
                    if (image.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                    var created = image.TryGetProperty("Created", out var made) && made.ValueKind == System.Text.Json.JsonValueKind.True;
                    var inLibrary = image.TryGetProperty("MediaAssetId", out var asset) && asset.ValueKind == System.Text.Json.JsonValueKind.Number
                                    && asset.TryGetInt32(out var assetId) && assetId != 0;
                    if (!created || inLibrary) continue;
                    if (image.TryGetProperty("Url", out var address) && address.ValueKind == System.Text.Json.JsonValueKind.String
                        && address.GetString() is { Length: > 0 } url && url.Contains("/website-media/", StringComparison.Ordinal))
                    {
                        urls.Add(url);
                    }
                }
            }
            catch (System.Text.Json.JsonException) { }
        }
        return urls;
    }

    private static async Task<List<string>> KeptLogoUrlsAsync(IPRODbContext db, int agentId, CancellationToken ct)
    {
        var urls = new List<string>();
        if (!await TableExistsAsync(db, "WebsiteBuilderImports", ct)) return urls;
        foreach (var json in await StringsAsync(db,
                     "SELECT `SnapshotJson` FROM `WebsiteBuilderImports` WHERE (AgentUserId = @agentId) AND `SnapshotJson` IS NOT NULL AND `SnapshotJson` <> ''",
                     agentId, ct))
        {
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(json);
                // Only a file of the logo container: the address in a kept copy is whatever the site held.
                if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                    && document.RootElement.TryGetProperty("LogoUrl", out var logo) && logo.ValueKind == System.Text.Json.JsonValueKind.String
                    && logo.GetString() is { Length: > 0 } url && url.Contains("/agent-logos/", StringComparison.Ordinal))
                {
                    urls.Add(url);
                }
            }
            catch (System.Text.Json.JsonException) { }
        }
        return urls;
    }

    private static async Task<List<string>> KeptGalleryUrlsAsync(IPRODbContext db, int agentId, CancellationToken ct)
    {
        var urls = new List<string>();
        foreach (var (table, column) in new[] { ("WebsiteBuilderHandovers", "HostSectionsJson"), ("WebsiteBuilderImports", "SnapshotJson") })
        {
            if (!await TableExistsAsync(db, table, ct) || !await ColumnExistsAsync(db, table, column, ct)) continue;
            foreach (var json in await StringsAsync(db,
                         $"SELECT `{column}` FROM `{table}` WHERE (AgentUserId = @agentId) AND `{column}` IS NOT NULL AND `{column}` <> ''", agentId, ct))
            {
                try
                {
                    using var document = System.Text.Json.JsonDocument.Parse(json);
                    var found = new List<string>();
                    CollectGallerySettings(document.RootElement, found);
                    // Only a file of the gallery container: an address in a record is whatever the site held.
                    urls.AddRange(found.Where(url => url.Contains("/website-gallery/", StringComparison.Ordinal)));
                }
                catch (System.Text.Json.JsonException) { }
            }
        }
        return urls;
    }

    // Every gallery section anywhere in a builder record ({ "BlockType": "Gallery", "SettingsJson": "..." }),
    // whatever list it sits in: its photos' addresses.
    private static void CollectGallerySettings(System.Text.Json.JsonElement element, List<string> urls)
    {
        if (element.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) CollectGallerySettings(item, urls);
            return;
        }
        if (element.ValueKind != System.Text.Json.JsonValueKind.Object) return;
        if (element.TryGetProperty("BlockType", out var type) && type.ValueKind == System.Text.Json.JsonValueKind.String && type.GetString() == "Gallery"
            && element.TryGetProperty("SettingsJson", out var settings) && settings.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            try { GalleryUrlsIn(settings.GetString() ?? string.Empty, urls); }
            catch (System.Text.Json.JsonException) { }
            return;
        }
        foreach (var property in element.EnumerateObject()) CollectGallerySettings(property.Value, urls);
    }

    private static async Task<bool> ColumnExistsAsync(IPRODbContext db, string table, string column, CancellationToken ct) =>
        await ScalarAsync(db,
            "SELECT COUNT(*) FROM information_schema.COLUMNS " +
            $"WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{table}' AND COLUMN_NAME = '{column}'", agentId: null, ct) > 0;

    private static async Task<HashSet<string>> SharedAssetUrlsAsync(IPRODbContext db, CancellationToken ct)
    {
        var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (table, column) in SharedAssetSources)
        {
            if (!await TableExistsAsync(db, table, ct)) continue;
            foreach (var url in await StringsAsync(db,
                         $"SELECT `{column}` FROM `{table}` WHERE `{column}` IS NOT NULL AND `{column}` <> ''",
                         agentId: null, ct))
            {
                shared.Add(url);
            }
        }
        return shared;
    }

    private static async Task<List<string>> GalleryUrlsAsync(IPRODbContext db, int agentId, CancellationToken ct)
    {
        var urls = new List<string>();
        if (!await TableExistsAsync(db, "WebsiteContentBlocks", ct)) return urls;

        var settings = await StringsAsync(db,
            "SELECT SettingsJson FROM `WebsiteContentBlocks` " +
            "WHERE BlockType = 'Gallery' AND SettingsJson IS NOT NULL AND SettingsJson <> '' " +
            "AND WebsitePageId IN (SELECT Id FROM WebsitePages WHERE AgentWebsiteId IN " +
            "(SELECT Id FROM AgentWebsites WHERE AgentUserId = @agentId))",
            agentId, ct);

        foreach (var json in settings)
        {
            try
            {
                GalleryUrlsIn(json, urls);
            }
            catch (System.Text.Json.JsonException)
            {
                // A malformed settings blob must not abort the whole erasure -- the row is being
                // deleted regardless; worst case a gallery file is left behind and reported as such.
            }
        }
        return urls;
    }

    // The photos one gallery's settings name.
    private static void GalleryUrlsIn(string settingsJson, List<string> urls)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(settingsJson);
        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object || !doc.RootElement.TryGetProperty("Images", out var images)
            || images.ValueKind != System.Text.Json.JsonValueKind.Array) return;
        foreach (var image in images.EnumerateArray())
        {
            if (image.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
            // 535: each photo is a full view (Url) and, usually, a small copy for the tiles (ThumbUrl).
            foreach (var property in new[] { "Url", "ThumbUrl" })
            {
                if (image.TryGetProperty(property, out var url) && url.ValueKind == System.Text.Json.JsonValueKind.String
                    && url.GetString() is { Length: > 0 } value)
                {
                    urls.Add(value);
                }
            }
        }
    }

    // The two apps' schema-repair routines run independently, so a table this map knows about may not
    // exist yet on a freshly migrated database. Skipping is correct: no table means no rows to orphan.
    private static async Task<bool> TableExistsAsync(IPRODbContext db, string table, CancellationToken ct) =>
        await ScalarAsync(db,
            "SELECT COUNT(*) FROM information_schema.TABLES " +
            $"WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{table}'", agentId: null, ct) > 0;

    private static async Task<int> ScalarAsync(IPRODbContext db, string sql, int? agentId, CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        // The shred runs inside a transaction (A5-M-ERASEATOMIC); a raw command on the same
        // connection must join it or MySqlConnector refuses to execute.
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        if (agentId.HasValue) command.Parameters.Add(AgentParam(agentId.Value, command));
        await EnsureOpenAsync(db, ct);
        var result = await command.ExecuteScalarAsync(ct);
        return result is null or DBNull ? 0 : Convert.ToInt32(result);
    }

    private static async Task<List<string>> StringsAsync(IPRODbContext db, string sql, int? agentId, CancellationToken ct)
    {
        var values = new List<string>();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = sql;
        if (agentId.HasValue) command.Parameters.Add(AgentParam(agentId.Value, command));
        await EnsureOpenAsync(db, ct);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0)) values.Add(reader.GetString(0));
        }
        return values;
    }

    // Opening the connection explicitly rather than relying on EF to do it: this has bitten the project
    // three times as "Connection must be Open" (see DOCS/09_TROUBLESHOOTING.md) whenever raw ADO
    // commands are mixed with EF on the same context.
    private static async Task EnsureOpenAsync(IPRODbContext db, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        await ConnectionReopen.OpenAsync(connection, ct);   // 683 (DRV-1): a broken connection is closed first
    }

    private static System.Data.Common.DbParameter AgentParam(int agentId, System.Data.Common.DbCommand command)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@agentId";
        parameter.Value = agentId;
        return parameter;
    }
}

public sealed record AgentErasureLine(string Table, int Rows);

public sealed record AgentErasureReport(
    int AgentId,
    List<AgentErasureLine> Tables,
    List<string> Blobs,
    List<string> SharedBlobsKept,
    List<AgentErasureLine> RetainedFinancial,
    int RetentionShortfallRows = 0)
{
    // 683 (D01-03): files whose "is this still used?" check failed after the rows were gone. They are NOT in Blobs
    // (nothing deletes them) and not known to be shared either: left in storage, to be looked at by hand.
    public List<string> BlobsNotChecked { get; init; } = new();

    public int TotalRows => Tables.Sum(line => line.Rows);
    public int TableCount => Tables.Count;
    public int RetainedRows => RetainedFinancial.Sum(line => line.Rows);
    public int RetainedInvoices => RetainedFinancial.FirstOrDefault(l => l.Table == "Invoices")?.Rows ?? 0;
    // > 0 means retained financial rows vanished DURING the deletion (e.g. an FK cascade). This is
    // always a bug worth an immediate investigation; the banner and audit log surface it loudly.
    public bool RetentionViolated => RetentionShortfallRows > 0;
}
