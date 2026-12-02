using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.DataAccess;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26, D03-02): every test database is built from the EF model (TestDatabase, EnsureCreatedAsync),
// while production builds its schema with MigrateAsync plus the start-up schema steps in both Program.cs files. The
// two are not the same, so a test can pass on a column, a key or an index production does not have. This class
// builds one database each way, reads both from information_schema (tables; columns with their type, length,
// precision, scale and nullability; indexes by their columns; foreign keys) and fails on any difference that is not
// in KnownDifferences below. It also fails when a listed difference has gone, so the list stays true.
//
// Built the production way: the calls Program.cs makes at start-up, in its order, on a new empty database of this
// test's own. Left out on purpose: StartupGuard.EnterAsync (a server-wide named lock, "ipro_startup", that a local
// app may hold; tests may lock only their own databases), StartupGuard.ArmRepairTimeoutsAsync (15-second limits that
// a test run's parallel load could trip), the seeders, blob storage and SchemaIntegrityReporter (they write or read
// data, not schema), and IPRO.Admin's own EnsureAdminUserSchemaAsync (a local function in its Program.cs that no test
// can call; its two tables are listed below). A step that fails here fails the test: on an empty database every step
// must succeed, because that is what a new environment's first start does.
//
// Expect about a minute on the work PC (all migrations and about sixty steps on an empty database, then two drops).
public class SchemaParity683Tests
{
    private readonly ITestOutputHelper _output;

    public SchemaParity683Tests(ITestOutputHelper output) => _output = output;

    // The schema steps of src/IPRO.Web/Program.cs's start-up block, after MigrateAsync, in its order. The last test
    // below keeps this list equal to both Program.cs files.
    private static readonly (string Name, Func<IPRODbContext, Task> Run)[] StartupSchemaSteps =
    {
        ("FinancialLedgerSchemaGuard.EnsureAsync", db => FinancialLedgerSchemaGuard.EnsureAsync(db)),
        ("StartupSchemaRepair.EnsureWebsiteTemplateSchemaAsync", db => StartupSchemaRepair.EnsureWebsiteTemplateSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureSignInLockoutSchemaAsync", db => StartupSchemaRepair.EnsureSignInLockoutSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureAccountSuspensionSchemaAsync", db => StartupSchemaRepair.EnsureAccountSuspensionSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureTwoStepSignInSchemaAsync", db => StartupSchemaRepair.EnsureTwoStepSignInSchemaAsync(db)),
        ("WebsiteContentSchema.EnsureAsync", db => WebsiteContentSchema.EnsureAsync(db)),
        ("StartupSchemaRepair.EnsureWebsiteLeadSchemaAsync", db => StartupSchemaRepair.EnsureWebsiteLeadSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureWebsiteContentBlockSchemaAsync", db => StartupSchemaRepair.EnsureWebsiteContentBlockSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureDripCampaignEnrollmentSchemaAsync", db => StartupSchemaRepair.EnsureDripCampaignEnrollmentSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureArticleSchemaAsync", db => StartupSchemaRepair.EnsureArticleSchemaAsync(db)),
        ("StartupSchemaRepair.EnsurePrepaidValueSchemaAsync", db => StartupSchemaRepair.EnsurePrepaidValueSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureRefundCreditNoteSchemaAsync", db => StartupSchemaRepair.EnsureRefundCreditNoteSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureNewsLetterTemplateSchemaAsync", db => StartupSchemaRepair.EnsureNewsLetterTemplateSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureECardDesignSchemaAsync", db => StartupSchemaRepair.EnsureECardDesignSchemaAsync(db)),
        ("EmailDeliverySchema.EnsureAsync", db => EmailDeliverySchema.EnsureAsync(db)),
        ("StartupSchemaRepair.EnsureWebsiteStarterArticleSchemaAsync", db => StartupSchemaRepair.EnsureWebsiteStarterArticleSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureWebsiteStarterFormSchemaAsync", db => StartupSchemaRepair.EnsureWebsiteStarterFormSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureDripCampaignStepSendSchemaAsync", db => StartupSchemaRepair.EnsureDripCampaignStepSendSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureDidYouKnowEmailQueueSchemaAsync", db => StartupSchemaRepair.EnsureDidYouKnowEmailQueueSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureBillingCancellationClaimSchemaAsync", db => StartupSchemaRepair.EnsureBillingCancellationClaimSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureNewsLetterClickTrackingSchemaAsync", db => StartupSchemaRepair.EnsureNewsLetterClickTrackingSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureSupportTicketSchemaAsync", db => StartupSchemaRepair.EnsureSupportTicketSchemaAsync(db)),
        ("StartupSchemaRepair.EnsurePromotionCodeSchemaAsync", db => StartupSchemaRepair.EnsurePromotionCodeSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureClientInvoiceSchemaAsync", db => StartupSchemaRepair.EnsureClientInvoiceSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureClientPortalSchemaAsync", db => StartupSchemaRepair.EnsureClientPortalSchemaAsync(db)),
        ("StartupSchemaRepair.HashStoredAccountLinkTokensAsync", db => StartupSchemaRepair.HashStoredAccountLinkTokensAsync(db)),
        ("StartupSchemaRepair.EnsureClientLifeEventSchemaAsync", db => StartupSchemaRepair.EnsureClientLifeEventSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureAgentDocumentSchemaAsync", db => StartupSchemaRepair.EnsureAgentDocumentSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureSocialPostSchemaAsync", db => StartupSchemaRepair.EnsureSocialPostSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureTestimonialSubmissionSchemaAsync", db => StartupSchemaRepair.EnsureTestimonialSubmissionSchemaAsync(db)),
        ("StartupSchemaRepair.EnsurePollSchemaAsync", db => StartupSchemaRepair.EnsurePollSchemaAsync(db)),
        ("StartupSchemaRepair.EnsurePollWebsiteVoteSchemaAsync", db => StartupSchemaRepair.EnsurePollWebsiteVoteSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureNumberSequenceSchemaAsync", db => StartupSchemaRepair.EnsureNumberSequenceSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureClientRecycleBinSchemaAsync", db => StartupSchemaRepair.EnsureClientRecycleBinSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureRevocationAndOptOutSchemaAsync", db => StartupSchemaRepair.EnsureRevocationAndOptOutSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureWebsiteFormSchemaAsync", db => StartupSchemaRepair.EnsureWebsiteFormSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureWebsiteBuilderImportSchemaAsync", db => StartupSchemaRepair.EnsureWebsiteBuilderImportSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureAgentDailyInsightSchemaAsync", db => StartupSchemaRepair.EnsureAgentDailyInsightSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureAiUsageSchemaAsync", db => StartupSchemaRepair.EnsureAiUsageSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureTrialFeatureSchemaAsync", db => StartupSchemaRepair.EnsureTrialFeatureSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureECardSchemaAsync", db => StartupSchemaRepair.EnsureECardSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureELetterSchemaAsync", db => StartupSchemaRepair.EnsureELetterSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureFollowUpReminderSchemaAsync", db => StartupSchemaRepair.EnsureFollowUpReminderSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureGoogleReviewSchemaAsync", db => StartupSchemaRepair.EnsureGoogleReviewSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureOwnWebsiteSchemaAsync", db => StartupSchemaRepair.EnsureOwnWebsiteSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureEmailSignupConfirmationSchemaAsync", db => StartupSchemaRepair.EnsureEmailSignupConfirmationSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureAiAdviserDailyUsageSchemaAsync", db => StartupSchemaRepair.EnsureAiAdviserDailyUsageSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureAdviserSendAllowanceSchemaAsync", db => StartupSchemaRepair.EnsureAdviserSendAllowanceSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureResourcesProvisionedOnceAsync", db => StartupSchemaRepair.EnsureResourcesProvisionedOnceAsync(db)),
        ("StartupSchemaRepair.EnsurePendingSignupWelcomeSchemaAsync", db => StartupSchemaRepair.EnsurePendingSignupWelcomeSchemaAsync(db)),
        ("StartupSchemaRepair.EnsurePromotionCodePeriodLimitSchemaAsync", db => StartupSchemaRepair.EnsurePromotionCodePeriodLimitSchemaAsync(db)),
        ("StartupSchemaRepair.EnsurePlatformVisitorSchemaAsync", db => StartupSchemaRepair.EnsurePlatformVisitorSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureBillingCompanyProfileSchemaAsync", db => StartupSchemaRepair.EnsureBillingCompanyProfileSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureClientInvoiceReminderSchemaAsync", db => StartupSchemaRepair.EnsureClientInvoiceReminderSchemaAsync(db)),
        ("StartupSchemaRepair.EnsurePaymentConnectionSchemaAsync", db => StartupSchemaRepair.EnsurePaymentConnectionSchemaAsync(db)),
        ("StartupSchemaRepair.EnsureReferralSchemaAsync", db => StartupSchemaRepair.EnsureReferralSchemaAsync(db)),
        ("StartupSchemaRepair.CorrectClientCountriesThatMeanCanadaAsync", db => StartupSchemaRepair.CorrectClientCountriesThatMeanCanadaAsync(db)),
        ("StartupSchemaRepair.RepairRecipientsStrandedUnderFinishedSendsAsync", db => StartupSchemaRepair.RepairRecipientsStrandedUnderFinishedSendsAsync(db)),
        ("EmailDeliverySchema.EnsureAsync", db => EmailDeliverySchema.EnsureAsync(db)),
        ("FinancialLedgerSchemaGuard.EnsureAsync", db => FinancialLedgerSchemaGuard.EnsureAsync(db)),
    };

    // Data corrections the portal runs and SuperAdmin does not (they change rows, not the schema).
    private static readonly HashSet<string> PortalOnlySteps = new(StringComparer.Ordinal)
    {
        "StartupSchemaRepair.HashStoredAccountLinkTokensAsync",
        "StartupSchemaRepair.CorrectClientCountriesThatMeanCanadaAsync",
    };

    // Every difference between the two databases that is known, each with why. Identifiers are lower case (MySQL on
    // Windows reports table names that way). The failure message prints any new difference in this exact form.
    private static readonly (string Difference, string Reason)[] KnownDifferences =
    {
        ("table __efmigrationshistory: production only",
            "MigrateAsync records the migrations it ran; a database built from the model keeps no such table."),
        ("table adminusers: tests only",
            "Made only by IPRO.Admin's EnsureAdminUserSchemaAsync, a local function in its Program.cs that no test can call (its migration is empty)."),
        ("table adminauditlogentries: tests only",
            "Made only by IPRO.Admin's EnsureAdminUserSchemaAsync, a local function in its Program.cs that no test can call (its migration is empty)."),
        ("foreign key billings(agentuserid) -> agentusers(id) on delete cascade: tests only",
            "FinancialLedgerSchemaGuard drops every cascade into the financial ledger in production; tests that need that pass applyLedgerGuard: true."),
        ("foreign key invoices(billingid) -> billings(id) on delete cascade: tests only",
            "FinancialLedgerSchemaGuard drops every cascade into the financial ledger in production; tests that need that pass applyLedgerGuard: true."),
        ("foreign key subscriptionchanges(agentuserid) -> agentusers(id) on delete cascade: tests only",
            "FinancialLedgerSchemaGuard drops every cascade into the financial ledger in production; tests that need that pass applyLedgerGuard: true."),
        ("column ecards.subject: production varchar(200) not null, tests longtext not null",
            "EnsureECardSchemaAsync gives the column a length; the model gives none."),
        ("column ecards.message: production varchar(2000) not null, tests longtext not null",
            "EnsureECardSchemaAsync gives the column a length; the model gives none."),
        ("column ecards.status: production varchar(20) not null, tests longtext not null",
            "EnsureECardSchemaAsync gives the column a length; the model gives none."),
        ("column ecardrecipients.email: production varchar(255) not null, tests longtext not null",
            "EnsureECardSchemaAsync gives the column a length; the model gives none."),
        ("column ecardrecipients.recipientname: production varchar(160) not null, tests longtext not null",
            "EnsureECardSchemaAsync gives the column a length; the model gives none."),
        ("column ecardrecipients.status: production varchar(20) not null, tests longtext not null",
            "EnsureECardSchemaAsync gives the column a length; the model gives none."),
        ("column ecardrecipients.failurereason: production varchar(1000) not null, tests longtext not null",
            "EnsureECardSchemaAsync gives the column a length; the model gives none."),
        ("column ecardrecipients.lastevent: production varchar(40) not null, tests longtext not null",
            "EmailDeliverySchema gives the column a length; the model gives none."),
        ("foreign key ecards(agentuserid) -> agentusers(id) on delete cascade: tests only",
            "EnsureECardSchemaAsync declares no foreign keys (SchemaIntegrityReporter's known list); AgentDataEraser removes the rows."),
        ("foreign key ecardrecipients(ecardid) -> ecards(id) on delete cascade: tests only",
            "EnsureECardSchemaAsync declares no foreign keys (SchemaIntegrityReporter's known list); AgentDataEraser removes the rows."),
        ("foreign key ecardrecipients(clientid) -> clients(id) on delete cascade: tests only",
            "EnsureECardSchemaAsync declares no foreign keys (SchemaIntegrityReporter's known list); ClientDataEraser removes the rows."),
        ("column agentdailyinsights.suggestedactionreason: production varchar(1000) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentdailyinsights.suggestedactiontext: production varchar(300) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentdailyinsights.suggestedactiontype: production varchar(30) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentdailyinsights.suggestedactionurl: production varchar(300) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentdocuments.bloburl: production varchar(1000) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentdocuments.category: production varchar(100) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentdocuments.contenttype: production varchar(150) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentdocuments.filename: production varchar(255) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentdomains.rootdnsstatus: production varchar(40) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentdomains.rootlasterror: production varchar(1000) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentusers.defaultpaymentlink: production varchar(500) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentusers.photourl: production varchar(500) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentusers.portalaccentcolor: production varchar(20) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column agentwebsites.backgroundcoloroverride: production longtext null, tests longtext not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("column agentwebsites.buttonstyleoverride: production longtext null, tests longtext not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("column agentwebsites.fontfamilyoverride: production longtext null, tests longtext not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("column agentwebsites.footersettingsjson: production longtext null, tests longtext not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("column agentwebsites.headersettingsjson: production longtext null, tests longtext not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("column agentwebsites.herostyleoverride: production longtext null, tests longtext not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("column agentwebsites.sectionspacingoverride: production longtext null, tests longtext not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("column agentwebsites.sidebarpositionoverride: production longtext null, tests longtext not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("column aibillingsettings.totalfundedusd: production decimal(10,4) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column aiusagedailylogs.date: production date not null, tests datetime(6) not null",
            "The start-up step made it DATE; the model maps the DateTime property to datetime(6) (TODO 723)."),
        ("column aiusagedailylogs.estimatedcostusd: production decimal(10,4) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column billingrules.paypalannualplanprice: production decimal(10,2) null, tests decimal(65,30) null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column billingrules.paypalmonthlyplanprice: production decimal(10,2) null, tests decimal(65,30) null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column billingrules.trialreminderdayoffsets: production varchar(120) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column clientfollowups.googleeventid: production varchar(255) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column clientinvoicelineitems.amount: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column clientinvoicelineitems.description: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column clientinvoicelineitems.discountamount: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column clientinvoicelineitems.discountvalue: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column clientinvoicelineitems.quantity: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column clientinvoicelineitems.unitprice: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column clientinvoices.currency: production varchar(10) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column clientinvoices.discountamount: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column clientinvoices.discountvalue: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column clientinvoices.notes: production varchar(2000) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column clientinvoices.subtotal: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column clientinvoices.taxamount: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column clientinvoices.taxregion: production varchar(100) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column clientinvoices.total: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column clientlifeevents.label: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column clients.address: production longtext not null, tests varchar(200) not null",
            "The model gives a length; production's column has none: the tests are the stricter."),
        ("column clients.city: production longtext not null, tests varchar(80) not null",
            "The model gives a length; production's column has none: the tests are the stricter."),
        ("column clients.country: production longtext not null, tests varchar(80) not null",
            "The model gives a length; production's column has none: the tests are the stricter."),
        ("column clients.email: production longtext not null, tests varchar(200) not null",
            "The model gives a length; production's column has none: the tests are the stricter."),
        ("column clients.emailpreferencestoken: production varchar(80) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column clients.firstname: production longtext not null, tests varchar(80) not null",
            "The model gives a length; production's column has none: the tests are the stricter."),
        ("column clients.lastname: production longtext not null, tests varchar(80) not null",
            "The model gives a length; production's column has none: the tests are the stricter."),
        ("column clients.phone: production longtext not null, tests varchar(40) not null",
            "The model gives a length; production's column has none: the tests are the stricter."),
        ("column clients.portalpasswordhash: production varchar(500) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column clients.postalcode: production longtext not null, tests varchar(20) not null",
            "The model gives a length; production's column has none: the tests are the stricter."),
        ("column clients.province: production longtext not null, tests varchar(80) not null",
            "The model gives a length; production's column has none: the tests are the stricter."),
        ("column didyouknowemailqueueitems.failurereason: production varchar(1000) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column didyouknowemailqueueitems.lastevent: production varchar(40) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column didyouknowemailqueueitems.status: production varchar(20) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column dripcampaignenrollments.unsubscribetoken: production varchar(80) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column dripcampaignstepsends.email: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column dripcampaignstepsends.failurereason: production varchar(1000) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column dripcampaignstepsends.recipientname: production varchar(160) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column ecarddesigns.accent: production varchar(20) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column ecarddesigns.defaultheadertext: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column ecarddesigns.defaultmessage: production varchar(600) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column ecarddesigns.emoji: production varchar(20) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column ecarddesigns.greetingstyle: production varchar(20) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column ecarddesigns.imageurl: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column ecarddesigns.key: production varchar(80) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column ecarddesigns.kind: production varchar(20) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column ecarddesigns.name: production varchar(120) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column ecarddesigns.occasion: production varchar(80) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column eletterrecipients.email: production varchar(255) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column eletterrecipients.failurereason: production varchar(1000) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column eletterrecipients.lastevent: production varchar(40) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column eletterrecipients.recipientname: production varchar(160) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column eletterrecipients.status: production varchar(20) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column eletters.status: production varchar(20) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column eletters.subject: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column elettertemplates.description: production varchar(400) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column elettertemplates.key: production varchar(80) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column elettertemplates.name: production varchar(120) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column elettertemplates.subject: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column googlecalendarconnections.googleaccountemail: production varchar(255) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column googlecalendarconnections.googlecalendarid: production varchar(255) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column newsletters.bannerurl: production varchar(500) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column newsletters.edition: production varchar(200) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column newslettertemplates.description: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column newslettertemplates.name: production varchar(160) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column newslettertemplates.subject: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column polloptions.text: production varchar(300) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column pollquestions.text: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column pollrecipients.email: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column pollrecipients.failurereason: production varchar(1000) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column pollrecipients.lastevent: production varchar(40) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column pollrecipients.recipientname: production varchar(160) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column pollrecipients.votetoken: production varchar(80) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column pollsends.audiencelabel: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column pollsurveys.introtext: production varchar(2000) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column pollsurveys.subject: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column pollsurveys.title: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column portalappointmentrequests.notes: production varchar(2000) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column portaldocuments.bloburl: production varchar(1000) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column portaldocuments.contenttype: production varchar(150) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column portaldocuments.filename: production varchar(255) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column portalmessages.authorname: production varchar(160) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column promotioncoderedemptions.discountedrecurringamount: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column promotioncoderedemptions.discountedsetupfee: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column promotioncoderedemptions.originalrecurringamount: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column promotioncoderedemptions.originalsetupfee: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column promotioncodes.code: production varchar(60) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column promotioncodes.description: production varchar(300) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column promotioncodes.paypalpromoplanidannual: production varchar(80) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column promotioncodes.paypalpromoplanidmonthly: production varchar(80) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column promotioncodes.recurringdiscountvalue: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column promotioncodes.setupfeediscountvalue: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column recurringinvoicelineitems.description: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column recurringinvoicelineitems.discountvalue: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column recurringinvoicelineitems.quantity: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column recurringinvoicelineitems.unitprice: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column recurringinvoiceschedules.discountvalue: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column recurringinvoiceschedules.notes: production varchar(2000) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column socialpostdrafts.topic: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column subscriptionchanges.refundgrossamount: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column subscriptionchanges.refundnetamount: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column subscriptionchanges.refundpaypaltransactionid: production varchar(64) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column subscriptionchanges.refundresolutionnote: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column subscriptionchanges.refundtaxamount: production decimal(10,2) not null, tests decimal(65,30) not null",
            "The start-up step gives the column a precision; the model gives none (Pomelo's default decimal(65,30))."),
        ("column supportticketmessages.authorname: production varchar(160) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column supporttickets.subject: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column testimonialsubmissions.email: production varchar(255) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column testimonialsubmissions.firstname: production varchar(100) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column testimonialsubmissions.lastname: production varchar(100) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column testimonialsubmissions.requesttoken: production varchar(80) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column trialinvitecodes.code: production varchar(60) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column trialinvitecodes.description: production varchar(300) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitecontentblocks.layoutvariant: production varchar(30) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteformfieldoptions.text: production varchar(300) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteformfields.fieldtype: production varchar(50) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteformfields.helptext: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteformfields.label: production varchar(300) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteformfields.placeholder: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteforms.description: production varchar(2000) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteforms.submitbuttontext: production varchar(100) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteforms.successmessage: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteforms.title: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteformsubmissionanswers.fieldlabel: production varchar(300) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteformsubmissionanswers.fieldtype: production varchar(50) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteformsubmissionanswers.value: production varchar(4000) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websiteleads.notificationerror: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitespamattempts.ipaddress: production varchar(64) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitespamattempts.reason: production varchar(30) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitespamattempts.sourcedomain: production varchar(255) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitespamattempts.sourcepage: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitestarterarticles.category: production varchar(120) null, tests longtext null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitestarterarticles.content: production longtext null, tests longtext not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("column websitestarterarticles.imageurl: production varchar(1000) null, tests varchar(1000) not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("column websitestarterarticles.summary: production varchar(500) null, tests varchar(500) not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("column websitestarterformfieldoptions.text: production varchar(300) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitestarterformfields.fieldtype: production varchar(50) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitestarterformfields.helptext: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitestarterformfields.label: production varchar(300) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitestarterformfields.placeholder: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitestarterforms.businesstype: production varchar(80) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitestarterforms.description: production varchar(2000) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitestarterforms.submitbuttontext: production varchar(100) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitestarterforms.successmessage: production varchar(500) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitestarterforms.title: production varchar(200) not null, tests longtext not null",
            "The start-up step gives the column a length; the model gives none, so a longer value fails only in production (TODO 723)."),
        ("column websitetemplates.businesstype: production longtext null, tests varchar(80) not null",
            "The model gives a length; production's column has none: the tests are the stricter; the model makes it required while production allows NULL: the tests are the stricter."),
        ("column websitetemplates.description: production longtext not null, tests varchar(500) not null",
            "The model gives a length; production's column has none: the tests are the stricter."),
        ("column websitetemplates.name: production longtext not null, tests varchar(120) not null",
            "The model gives a length; production's column has none: the tests are the stricter."),
        ("column websitetemplates.previewimageurl: production longtext not null, tests varchar(500) null",
            "The model gives a length; production's column has none: the tests are the stricter; production refuses NULL while the model allows it; every write gives a value (TODO 723 checks)."),
        ("column websitetemplates.templatekey: production varchar(80) null, tests varchar(80) not null",
            "The model makes it required while production allows NULL: the tests are the stricter."),
        ("foreign key agentdomains(agentuserid) -> agentusers(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key agentdomains(agentwebsiteid) -> agentwebsites(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key clientinvoicelineitems(clientinvoiceid) -> clientinvoices(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key clientinvoices(agentuserid) -> agentusers(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key clientinvoices(clientid) -> clients(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key clientlifeevents(clientid) -> clients(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key dripcampaignstepsends(dripcampaignenrollmentid) -> dripcampaignenrollments(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key dripcampaignstepsends(dripcampaignstepid) -> dripcampaignsteps(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key eletterrecipients(clientid) -> clients(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key eletterrecipients(eletterid) -> eletters(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key eletters(agentuserid) -> agentusers(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key portalappointmentrequests(clientid) -> clients(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key portaldocuments(clientid) -> clients(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key portalmessages(clientid) -> clients(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key promotioncoderedemptions(agentuserid) -> agentusers(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key promotioncoderedemptions(billingruleid) -> billingrules(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key promotioncoderedemptions(promotioncodeid) -> promotioncodes(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key promotioncodes(restrictedbillingruleid) -> billingrules(id) on delete no action: tests only",
            "Production's table has no foreign key: deleting a package would be refused in tests and allowed in production, leaving the id behind; no code deletes packages today."),
        ("foreign key recurringinvoicelineitems(recurringinvoicescheduleid) -> recurringinvoiceschedules(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key recurringinvoiceschedules(agentuserid) -> agentusers(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key recurringinvoiceschedules(clientid) -> clients(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key supportticketmessages(supportticketid) -> supporttickets(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key supporttickets(agentuserid) -> agentusers(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key teammembers(agentuserid) -> agentusers(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key trialinvitecoderedemptions(agentuserid) -> agentusers(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key trialinvitecoderedemptions(trialinvitecodeid) -> trialinvitecodes(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("foreign key trialinvitecodes(billingruleid) -> billingrules(id) on delete cascade: tests only",
            "Production made the table without foreign keys (raw SQL; SchemaIntegrityReporter's known list) and the erasers delete these rows themselves; the tests cascade where production does not (TODO 723)."),
        ("index agentdomains(agentwebsiteid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index agentusers(passwordresettoken): tests only",
            "The model declares this index itself (IPRODbContext); production's AgentUsers table never got it: token look-ups scan a small table (TODO 723)."),
        ("index clientinvoices(agentuserid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index clients(emailoptoutnoticeowedat): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index clients(emailpreferencestoken): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index didyouknowemailqueueitems(sentatutc,scheduledforutc): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index didyouknowemailqueueitems(trackingtoken): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index dripcampaignstepsends(dripcampaignenrollmentid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index dripcampaignstepsends(trackingtoken): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index ecardrecipients(clientid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index ecardrecipients(trackingtoken): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index ecards(status,claimedat): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index eletterrecipients(clientid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index eletterrecipients(trackingtoken): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index eletters(status,claimedat): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index newsletterrecipients(trackingtoken): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index newslettersends(status,claimedat): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index pollanswers(polloptionid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index polloptions(pollquestionid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index pollquestions(pollsurveyid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index pollrecipients(pollsendid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index pollrecipients(pollsurveyid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index pollrecipients(trackingtoken): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index pollrecipients(votetoken): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index pollsends(agentuserid,scheduledat): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index pollsends(pollsurveyid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index pollsends(status,claimedat): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index pollsends(status,scheduledat): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index pollsurveys(agentuserid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index promotioncoderedemptions(billingruleid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index promotioncoderedemptions(promotioncodeid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index promotioncodes(restrictedbillingruleid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index recurringinvoiceschedules(clientid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index trialinvitecoderedemptions(trialinvitecodeid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index trialinvitecodes(billingruleid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index websiteformfieldoptions(websiteformfieldid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index websiteformfields(websiteformid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index websiteforms(agentuserid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index websiteformsubmissionanswers(websiteformid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index websiteformsubmissionanswers(websiteleadid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index websitespamattempts(agentuserid): tests only",
            "The model declares it (EF adds one per foreign key); production's raw-SQL table has none."),
        ("index websitespamattempts(agentuserid,createdat): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index websitestarterformfieldoptions(websitestarterformfieldid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index websitestarterformfields(websitestarterformid): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index websitestarterforms(businesstype): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("index websitestarterpages(businesstype): production only",
            "A start-up step adds the index for speed; the model does not declare it."),
        ("unique index agentdailyinsights(agentuserid): production only",
            "A start-up step adds the uniqueness the model does not declare: a duplicate the tests accept is refused in production (TODO 723)."),
        ("unique index aiusagedailylogs(date): production only",
            "A start-up step adds the uniqueness the model does not declare: a duplicate the tests accept is refused in production (TODO 723)."),
        ("unique index billingrules(packagename(191)): production only",
            "A start-up step adds the uniqueness the model does not declare: a duplicate the tests accept is refused in production (TODO 723)."),
        ("unique index clientinvoices(agentuserid,documentnumber): production only",
            "A start-up step adds the uniqueness the model does not declare: a duplicate the tests accept is refused in production (TODO 723)."),
        ("unique index clientinvoices(viewtoken): production only",
            "A start-up step adds the uniqueness the model does not declare: a duplicate the tests accept is refused in production (TODO 723)."),
        ("unique index ecarddesigns(key): production only",
            "A start-up step adds the uniqueness the model does not declare: a duplicate the tests accept is refused in production (TODO 723)."),
        ("unique index elettertemplates(key): production only",
            "A start-up step adds the uniqueness the model does not declare: a duplicate the tests accept is refused in production (TODO 723)."),
        ("unique index pollanswers(pollrecipientid,pollquestionid): production only",
            "A start-up step adds the uniqueness the model does not declare: a duplicate the tests accept is refused in production (TODO 723)."),
        ("unique index promotioncodes(code): production only",
            "A start-up step adds the uniqueness the model does not declare: a duplicate the tests accept is refused in production (TODO 723)."),
        ("unique index trialinvitecodes(code): production only",
            "A start-up step adds the uniqueness the model does not declare: a duplicate the tests accept is refused in production (TODO 723)."),
        ("unique index websitestarterpages(businesstype,billingruleid,slug): tests only",
            "The model declares the uniqueness; production's table lacks it, so a duplicate is possible in production (TODO 723)."),
    };

    [Fact]
    public void Every_known_schema_difference_is_listed_once_with_a_reason()
    {
        Assert.Empty(KnownDifferences.GroupBy(k => k.Difference, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key));
        Assert.Empty(KnownDifferences.Where(k => string.IsNullOrWhiteSpace(k.Reason)).Select(k => k.Difference));
        Assert.Empty(KnownDifferences.Where(k => k.Difference != k.Difference.ToLowerInvariant()).Select(k => k.Difference));
    }

    [Fact]
    public void The_production_way_here_runs_every_schema_step_both_Program_cs_files_run_in_their_order()
    {
        var ours = StartupSchemaSteps.Select(s => s.Name).ToList();
        Assert.Equal(ours, SchemaStepsIn(@"src\IPRO.Web\Program.cs"));
        Assert.Equal(ours.Where(n => !PortalOnlySteps.Contains(n)).ToList(), SchemaStepsIn(@"src\IPRO.Admin\Program.cs"));
        // The one SuperAdmin step a test cannot call; its tables are in KnownDifferences.
        Assert.Contains("EnsureAdminUserSchemaAsync(db, app.Configuration)", Lock583.Read(@"src\IPRO.Admin\Program.cs"));
    }

    [Fact]
    public async Task A_test_database_differs_from_one_built_the_way_production_starts_only_in_the_listed_ways()
    {
        var clock = Stopwatch.StartNew();

        // The same infrastructure retry TestDatabase.CreateAsync has (2026-08-29): under the full run's parallel load a
        // connection or creation timeout fails whichever build is under way, and a failed run on GitHub holds up a release
        // (decision 27). A step that FAILS for its own reason still fails the test: only MySqlException is retried, on a
        // fresh database each time.
        Schema production = null!;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                production = await BuildTheProductionWayAsync();
                break;
            }
            catch (MySqlConnector.MySqlException) when (attempt < 3)
            {
                await Task.Delay(1500 * attempt);
            }
        }
        var productionSeconds = clock.Elapsed.TotalSeconds;
        await AssertTheTestWayMatchesAsync(production, productionSeconds, clock);
    }

    private static async Task<Schema> BuildTheProductionWayAsync()
    {
        Schema production;
        var options = new DbContextOptionsBuilder<IPRODbContext>()
            .UseMySql(WithUserVariables(TestDatabase.ConnectionStringForNewDatabase()), MySqlVersions.Assumed)
            .Options;
        await using (var db = new IPRODbContext(options))
        {
            try
            {
                await db.Database.MigrateAsync();
                foreach (var (name, run) in StartupSchemaSteps)
                {
                    try
                    {
                        await run(db);
                    }
                    catch (Exception ex) when (ex is not MySqlConnector.MySqlException || !IsInfrastructure((MySqlConnector.MySqlException)ex))
                    {
                        throw new InvalidOperationException(
                            $"Production's start-up step {name} failed on a new, empty database: {ex.Message}", ex);
                    }
                }
                production = await ReadSchemaAsync(db);
            }
            finally
            {
                await db.Database.EnsureDeletedAsync();
            }
        }
        return production;
    }

    // Connection and timeout failures, not an error in a step's own SQL.
    private static bool IsInfrastructure(MySqlConnector.MySqlException ex) =>
        ex.ErrorCode is MySqlConnector.MySqlErrorCode.UnableToConnectToHost or MySqlConnector.MySqlErrorCode.CommandTimeoutExpired
            or MySqlConnector.MySqlErrorCode.ConnectionCountError or MySqlConnector.MySqlErrorCode.LockWaitTimeout
        || ex.InnerException is TimeoutException;

    private async Task AssertTheTestWayMatchesAsync(Schema production, double productionSeconds, Stopwatch clock)
    {
        Schema tests;
        await using (var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false))
        {
            await using var db = testDb.CreateContext();
            tests = await ReadSchemaAsync(db);
        }
        _output.WriteLine($"Production way {productionSeconds:0} s, both {clock.Elapsed.TotalSeconds:0} s; " +
                          $"{production.Tables.Count} and {tests.Tables.Count} tables.");

        var differences = Compare(production, tests);
        var unexpected = differences.Where(d => !KnownDifferences.Any(k => k.Difference == d)).ToList();
        var gone = KnownDifferences.Where(k => !differences.Contains(k.Difference)).Select(k => k.Difference).ToList();

        var message = new StringBuilder();
        message.Append(CultureInfo.InvariantCulture,
            $"The test database (built from the EF model) and one built the way production starts differ in {unexpected.Count} way(s) not in KnownDifferences.");
        message.Append(" Fix the model or the start-up step, or add the line to KnownDifferences with a one-line reason:\n");
        foreach (var d in unexpected) message.Append("        (").Append(Quote(d)).Append(", \"WHY\"),\n");
        message.Append(CultureInfo.InvariantCulture, $"{gone.Count} listed difference(s) no longer exist; take them out of KnownDifferences:\n");
        foreach (var d in gone) message.Append("        ").Append(Quote(d)).Append('\n');
        Assert.True(unexpected.Count == 0 && gone.Count == 0, message.ToString());
    }

    private static List<string> SchemaStepsIn(string programFile)
    {
        var source = Lock583.Read(programFile);
        var start = source.IndexOf("await db.Database.MigrateAsync();", StringComparison.Ordinal);
        var end = source.IndexOf("SchemaIntegrityReporter.ReportAsync(db", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, programFile + ": the start-up block was not found");
        return Regex.Matches(source[start..end],
                @"\b(StartupSchemaRepair|WebsiteContentSchema|EmailDeliverySchema|FinancialLedgerSchemaGuard|BillingRuleSchema)\.(\w+)\(db\)")
            .Select(m => m.Groups[1].Value + "." + m.Groups[2].Value)
            // A check of whether the two-step tables exist, made only when their step failed; not a step.
            .Where(name => name != "StartupSchemaRepair.TwoStepSignInTablesExistAsync")
            .ToList();
    }

    private static string WithUserVariables(string connectionString) =>
        connectionString.Contains("Allow User Variables", StringComparison.OrdinalIgnoreCase)
            ? connectionString
            : connectionString.TrimEnd(';') + ";Allow User Variables=True";

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static List<string> Compare(Schema production, Schema tests)
    {
        var differences = new List<string>();
        differences.AddRange(production.Tables.Where(t => !tests.Tables.Contains(t)).Select(t => $"table {t}: production only"));
        differences.AddRange(tests.Tables.Where(t => !production.Tables.Contains(t)).Select(t => $"table {t}: tests only"));
        var both = production.Tables.Where(tests.Tables.Contains).ToHashSet(StringComparer.Ordinal);

        foreach (var key in production.Columns.Keys.Union(tests.Columns.Keys).Where(k => both.Contains(k.Table)))
        {
            var name = $"column {key.Table}.{key.Column}";
            var inProduction = production.Columns.TryGetValue(key, out var p);
            var inTests = tests.Columns.TryGetValue(key, out var t);
            if (inProduction && !inTests) differences.Add($"{name}: production only, {p}");
            else if (!inProduction && inTests) differences.Add($"{name}: tests only, {t}");
            else if (p != t) differences.Add($"{name}: production {p}, tests {t}");
        }

        foreach (var (a, b, side) in new[] { (production, tests, "production only"), (tests, production, "tests only") })
        {
            differences.AddRange(a.Indexes.Where(i => both.Contains(i.Table) && !b.Indexes.Contains(i)).Select(i => $"{i.Text}: {side}"));
            differences.AddRange(a.ForeignKeys.Where(f => both.Contains(f.Table) && !b.ForeignKeys.Contains(f)).Select(f => $"{f.Text}: {side}"));
        }

        return differences.OrderBy(d => d, StringComparer.Ordinal).ToList();
    }

    private sealed class Schema
    {
        public HashSet<string> Tables { get; } = new(StringComparer.Ordinal);
        // "varchar(200) not null": COLUMN_TYPE carries the type with its length, or precision and scale.
        public Dictionary<(string Table, string Column), string> Columns { get; } = new();
        // Indexes by their columns, not their names; a second index on the same columns is counted as a copy.
        public HashSet<(string Table, string Text)> Indexes { get; } = new();
        public HashSet<(string Table, string Text)> ForeignKeys { get; } = new();
    }

    private static async Task<Schema> ReadSchemaAsync(IPRODbContext db)
    {
        var schema = new Schema();
        await db.Database.OpenConnectionAsync();
        try
        {
            var connection = db.Database.GetDbConnection();

            foreach (var row in await QueryAsync(connection,
                         "SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'BASE TABLE'"))
                schema.Tables.Add(row[0]);

            foreach (var row in await QueryAsync(connection,
                         "SELECT TABLE_NAME, COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE()"))
                schema.Columns[(row[0], row[1])] = row[2] + (row[3] == "yes" ? " null" : " not null");

            var indexes = (await QueryAsync(connection,
                    "SELECT TABLE_NAME, INDEX_NAME, NON_UNIQUE, COLUMN_NAME, SUB_PART, INDEX_TYPE FROM information_schema.STATISTICS " +
                    "WHERE TABLE_SCHEMA = DATABASE() ORDER BY TABLE_NAME, INDEX_NAME, SEQ_IN_INDEX"))
                .GroupBy(r => (Table: r[0], Index: r[1]));
            var seen = new Dictionary<(string, string), int>();
            foreach (var index in indexes)
            {
                var first = index.First();
                var columns = string.Join(",", index.Select(r => (r[3].Length == 0 ? "(expression)" : r[3]) + (r[4].Length == 0 ? "" : $"({r[4]})")));
                var kind = index.Key.Index == "primary" ? "primary key" : first[2] == "0" ? "unique index" : "index";
                var type = first[5] == "btree" ? "" : " " + first[5];
                var text = $"{kind}{type} {index.Key.Table}({columns})";
                var copy = seen[(index.Key.Table, text)] = seen.GetValueOrDefault((index.Key.Table, text)) + 1;
                schema.Indexes.Add((index.Key.Table, copy == 1 ? text : $"{text} copy {copy}"));
            }

            var foreignKeys = (await QueryAsync(connection,
                    "SELECT k.TABLE_NAME, k.CONSTRAINT_NAME, k.COLUMN_NAME, k.REFERENCED_TABLE_NAME, k.REFERENCED_COLUMN_NAME, r.DELETE_RULE " +
                    "FROM information_schema.KEY_COLUMN_USAGE k JOIN information_schema.REFERENTIAL_CONSTRAINTS r " +
                    "ON r.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME AND r.TABLE_NAME = k.TABLE_NAME " +
                    "WHERE k.TABLE_SCHEMA = DATABASE() AND k.REFERENCED_TABLE_NAME IS NOT NULL " +
                    "ORDER BY k.TABLE_NAME, k.CONSTRAINT_NAME, k.ORDINAL_POSITION"))
                .GroupBy(r => (Table: r[0], Constraint: r[1]));
            var seenKeys = new Dictionary<(string, string), int>();
            foreach (var key in foreignKeys)
            {
                var first = key.First();
                var text = $"foreign key {key.Key.Table}({string.Join(",", key.Select(r => r[2]))}) -> " +
                           $"{first[3]}({string.Join(",", key.Select(r => r[4]))}) on delete {first[5]}";
                var copy = seenKeys[(key.Key.Table, text)] = seenKeys.GetValueOrDefault((key.Key.Table, text)) + 1;
                schema.ForeignKeys.Add((key.Key.Table, copy == 1 ? text : $"{text} copy {copy}"));
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        return schema;
    }

    // Every value as lower-case text ("" for NULL): MySQL on Windows reports table names in lower case, and
    // information_schema can hand some text columns back as bytes.
    private static async Task<List<string[]>> QueryAsync(DbConnection connection, string sql)
    {
        var rows = new List<string[]>();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new string[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                var value = reader.IsDBNull(i) ? null : reader.GetValue(i);
                var text = value switch
                {
                    null => "",
                    byte[] bytes => Encoding.UTF8.GetString(bytes),
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
                };
                row[i] = text.ToLowerInvariant();
            }
            rows.Add(row);
        }
        return rows;
    }
}
