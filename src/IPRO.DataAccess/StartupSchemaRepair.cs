using System;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// THE startup schema repair, shared by both apps (A2-H8 / TODO 419).
//
// Until 2026-08-18 these ~30 functions existed as two hand-maintained copies, one per Program.cs
// (~1,200 duplicated lines). The copies had already drifted in 9 functions -- comments and one
// call ordering only, never the SQL, but nothing guaranteed that, and the whole FK-cascade
// invoice-loss incident began with exactly this kind of silent divergence. One copy, used by both
// apps, ends the class of bug.
//
// Rules that carried over unchanged:
//   - INVARIANTS rule 4 still holds, now cheaper: a new column/table is ONE call added here plus
//     one invocation in each Program.cs (or inside an existing Ensure function here).
//   - Everything is idempotent and safe under concurrent startup of both apps (H-4): ADD COLUMN
//     races resolve via the 1060 catch in EnsureTableColumnAsync, index races via 1061 in
//     EnsureUniqueIndexAsync, and missing tables are tolerated because repair functions are
//     ordered by dependency and MigrateAsync may create them later.
//   - Schema changes go through these repair functions / the sibling shared classes
//     (BillingRuleSchema, EmailDeliverySchema, WebsiteContentSchema) -- never fresh dotnet-ef
//     scaffolds; the EF snapshot is stale (28 of 85 tables).
//   - Admin-only pieces (EnsureAdminUserSchemaAsync, the recovery reset) stay in Admin's
//     Program.cs: they need IConfiguration and exist for exactly one app on purpose.
public static class StartupSchemaRepair
{

    public static async Task EnsureWebsiteTemplateSchemaAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureAgentDomainSchemaAsync(db);
            await EnsureTeamMemberSchemaAsync(db);
            // Shared with IPRO.Admin (auditor 5, F4): the BillingRules/Invoices money columns live in
            // IPRO.DataAccess.BillingRuleSchema so the two apps cannot drift -- Admin had silently
            // fallen 10 columns behind this file's local copy.
            await IPRO.DataAccess.BillingRuleSchema.EnsureAsync(db);
            await EnsureWebsiteTemplateColumnAsync(db, "BusinessType", "ALTER TABLE `WebsiteTemplates` ADD COLUMN `BusinessType` longtext CHARACTER SET utf8mb4 NULL");
            await EnsureWebsiteTemplateColumnAsync(db, "IsDefault", "ALTER TABLE `WebsiteTemplates` ADD COLUMN `IsDefault` tinyint(1) NOT NULL DEFAULT FALSE");
            await EnsureWebsiteTemplateColumnAsync(db, "TemplateKey", "ALTER TABLE `WebsiteTemplates` ADD COLUMN `TemplateKey` varchar(80) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "AgentWebsites", "HeaderSettingsJson", "ALTER TABLE `AgentWebsites` ADD COLUMN `HeaderSettingsJson` longtext CHARACTER SET utf8mb4 NULL");
            // 552: the custom domain as the adviser writes it in their emails (AgentSiteAddress).
            await EnsureTableColumnAsync(db, "AgentWebsites", "CustomDomainDisplay", "ALTER TABLE `AgentWebsites` ADD COLUMN `CustomDomainDisplay` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            // 578: the language the website is written in (WebsiteLanguages).
            await EnsureTableColumnAsync(db, "AgentWebsites", "SiteLanguage", "ALTER TABLE `AgentWebsites` ADD COLUMN `SiteLanguage` varchar(5) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'en'");
            // 683 (W12-04): when Resources was first built (EnsureResourcesProvisionedOnceAsync fills it in for
            // the websites that have the section today). Here, in the first step, because EF reads every
            // mapped column of AgentWebsites.
            await EnsureTableColumnAsync(db, "AgentWebsites", "ResourcesProvisionedAt", "ALTER TABLE `AgentWebsites` ADD COLUMN `ResourcesProvisionedAt` datetime(6) NULL");
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE `AgentWebsites` SET `HeaderSettingsJson` = {0} WHERE `HeaderSettingsJson` IS NULL OR `HeaderSettingsJson` = ''",
                "{}");
            await EnsureTableColumnAsync(db, "AgentWebsites", "FooterSettingsJson", "ALTER TABLE `AgentWebsites` ADD COLUMN `FooterSettingsJson` longtext CHARACTER SET utf8mb4 NULL");
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE `AgentWebsites` SET `FooterSettingsJson` = {0} WHERE `FooterSettingsJson` IS NULL OR `FooterSettingsJson` = ''",
                "{}");
            await EnsureTableColumnAsync(db, "AgentWebsites", "FontFamilyOverride", "ALTER TABLE `AgentWebsites` ADD COLUMN `FontFamilyOverride` longtext CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "AgentWebsites", "HeadingFontSizeOverride", "ALTER TABLE `AgentWebsites` ADD COLUMN `HeadingFontSizeOverride` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "AgentWebsites", "BodyFontSizeOverride", "ALTER TABLE `AgentWebsites` ADD COLUMN `BodyFontSizeOverride` int NOT NULL DEFAULT 0");
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE `AgentWebsites` SET `FontFamilyOverride` = {0} WHERE `FontFamilyOverride` IS NULL",
                "");
            await EnsureTableColumnAsync(db, "AgentWebsites", "BackgroundColorOverride", "ALTER TABLE `AgentWebsites` ADD COLUMN `BackgroundColorOverride` longtext CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "AgentWebsites", "ButtonStyleOverride", "ALTER TABLE `AgentWebsites` ADD COLUMN `ButtonStyleOverride` longtext CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "AgentWebsites", "SectionSpacingOverride", "ALTER TABLE `AgentWebsites` ADD COLUMN `SectionSpacingOverride` longtext CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "AgentWebsites", "HeroStyleOverride", "ALTER TABLE `AgentWebsites` ADD COLUMN `HeroStyleOverride` longtext CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "AgentWebsites", "SidebarPositionOverride", "ALTER TABLE `AgentWebsites` ADD COLUMN `SidebarPositionOverride` longtext CHARACTER SET utf8mb4 NULL");
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE `AgentWebsites` SET `BackgroundColorOverride` = {0} WHERE `BackgroundColorOverride` IS NULL",
                "");
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE `AgentWebsites` SET `ButtonStyleOverride` = {0} WHERE `ButtonStyleOverride` IS NULL",
                "");
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE `AgentWebsites` SET `SectionSpacingOverride` = {0} WHERE `SectionSpacingOverride` IS NULL",
                "");
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE `AgentWebsites` SET `HeroStyleOverride` = {0} WHERE `HeroStyleOverride` IS NULL",
                "");
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE `AgentWebsites` SET `SidebarPositionOverride` = {0} WHERE `SidebarPositionOverride` IS NULL",
                "");
            await db.Database.ExecuteSqlRawAsync("UPDATE `WebsiteTemplates` SET `BusinessType` = '' WHERE `BusinessType` IS NULL");
            await db.Database.ExecuteSqlRawAsync("UPDATE `WebsiteTemplates` SET `TemplateKey` = CONCAT('template-', `Id`) WHERE `TemplateKey` IS NULL OR `TemplateKey` = ''");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureTeamMemberSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `TeamMembers` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `FullName` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `Email` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `PasswordHash` varchar(500) CHARACTER SET utf8mb4 NOT NULL,
        `IsActive` tinyint(1) NOT NULL DEFAULT TRUE,
        `MustChangePassword` tinyint(1) NOT NULL DEFAULT TRUE,
        `CreatedAt` datetime(6) NOT NULL,
        `LastLoginAt` datetime(6) NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_TeamMembers_Email` (`Email`),
        KEY `IX_TeamMembers_AgentUserId` (`AgentUserId`)
    ) CHARACTER SET utf8mb4;");
        // 679 (audit A-3): the one-time sign-in link the owner emails from My Team.
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "TeamMembers", "SignInLinkHash", "ALTER TABLE `TeamMembers` ADD COLUMN `SignInLinkHash` varchar(64) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "TeamMembers", "SignInLinkExpiresAt", "ALTER TABLE `TeamMembers` ADD COLUMN `SignInLinkExpiresAt` datetime(6) NULL");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureAgentDomainSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AgentDomains` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `AgentWebsiteId` int NOT NULL,
        `DomainName` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `RootDomain` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `WwwDomain` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `DnsTarget` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `DnsStatus` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `AzureBindingStatus` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `SslStatus` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `IsPrimary` tinyint(1) NOT NULL,
        `LastCheckedAt` datetime(6) NULL,
        `LastError` varchar(1000) CHARACTER SET utf8mb4 NOT NULL,
        `RetryCount` int NOT NULL DEFAULT 0,
        `LastFailedAt` datetime(6) NULL,
        `NextRetryAt` datetime(6) NULL,
        `AutoRetryExhausted` tinyint(1) NOT NULL DEFAULT FALSE,
        `RootDnsStatus` varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'PendingDns',
        `RootRedirectsToWww` tinyint(1) NOT NULL DEFAULT FALSE,
        `RootLastCheckedAt` datetime(6) NULL,
        `RootLastError` varchar(1000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");
        // 592: the record of addresses still to be removed from Azure (DomainCleanup). First, before anything
        // here that could stop a start-up part-way: removing a domain, or an adviser, needs it.
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `DomainCleanups` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `HostName` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `FormerAgentUserId` int NOT NULL,
        `Reason` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `Attempts` int NOT NULL DEFAULT 0,
        `LastAttemptAt` datetime(6) NULL,
        `NextAttemptAt` datetime(6) NULL,
        `LastError` varchar(1000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `DoneAt` datetime(6) NULL,
        `Outcome` varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        PRIMARY KEY (`Id`),
        KEY `IX_DomainCleanups_DoneAt_NextAttemptAt` (`DoneAt`, `NextAttemptAt`),
        KEY `IX_DomainCleanups_FormerAgentUserId` (`FormerAgentUserId`)
    ) CHARACTER SET=utf8mb4;");

        await EnsureTableColumnAsync(db, "AgentDomains", "AgentUserId", "ALTER TABLE `AgentDomains` ADD COLUMN `AgentUserId` int NOT NULL DEFAULT 0");
        await EnsureTableColumnAsync(db, "AgentDomains", "AgentWebsiteId", "ALTER TABLE `AgentDomains` ADD COLUMN `AgentWebsiteId` int NOT NULL DEFAULT 0");
        await EnsureTableColumnAsync(db, "AgentDomains", "DomainName", "ALTER TABLE `AgentDomains` ADD COLUMN `DomainName` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        await EnsureTableColumnAsync(db, "AgentDomains", "RootDomain", "ALTER TABLE `AgentDomains` ADD COLUMN `RootDomain` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        await EnsureTableColumnAsync(db, "AgentDomains", "WwwDomain", "ALTER TABLE `AgentDomains` ADD COLUMN `WwwDomain` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        await EnsureTableColumnAsync(db, "AgentDomains", "DnsTarget", "ALTER TABLE `AgentDomains` ADD COLUMN `DnsTarget` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        await EnsureTableColumnAsync(db, "AgentDomains", "DnsStatus", "ALTER TABLE `AgentDomains` ADD COLUMN `DnsStatus` varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'PendingDns'");
        await EnsureTableColumnAsync(db, "AgentDomains", "AzureBindingStatus", "ALTER TABLE `AgentDomains` ADD COLUMN `AzureBindingStatus` varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'BindingPending'");
        await EnsureTableColumnAsync(db, "AgentDomains", "SslStatus", "ALTER TABLE `AgentDomains` ADD COLUMN `SslStatus` varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'BindingPending'");
        await EnsureTableColumnAsync(db, "AgentDomains", "IsPrimary", "ALTER TABLE `AgentDomains` ADD COLUMN `IsPrimary` tinyint(1) NOT NULL DEFAULT TRUE");
        await EnsureTableColumnAsync(db, "AgentDomains", "LastCheckedAt", "ALTER TABLE `AgentDomains` ADD COLUMN `LastCheckedAt` datetime(6) NULL");
        await EnsureTableColumnAsync(db, "AgentDomains", "LastError", "ALTER TABLE `AgentDomains` ADD COLUMN `LastError` varchar(1000) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        await EnsureTableColumnAsync(db, "AgentDomains", "CreatedAt", "ALTER TABLE `AgentDomains` ADD COLUMN `CreatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6)");
        await EnsureTableColumnAsync(db, "AgentDomains", "UpdatedAt", "ALTER TABLE `AgentDomains` ADD COLUMN `UpdatedAt` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6)");
        await EnsureTableColumnAsync(db, "AgentDomains", "RetryCount", "ALTER TABLE `AgentDomains` ADD COLUMN `RetryCount` int NOT NULL DEFAULT 0");
        await EnsureTableColumnAsync(db, "AgentDomains", "LastFailedAt", "ALTER TABLE `AgentDomains` ADD COLUMN `LastFailedAt` datetime(6) NULL");
        await EnsureTableColumnAsync(db, "AgentDomains", "NextRetryAt", "ALTER TABLE `AgentDomains` ADD COLUMN `NextRetryAt` datetime(6) NULL");
        await EnsureTableColumnAsync(db, "AgentDomains", "AutoRetryExhausted", "ALTER TABLE `AgentDomains` ADD COLUMN `AutoRetryExhausted` tinyint(1) NOT NULL DEFAULT FALSE");
        await EnsureTableColumnAsync(db, "AgentDomains", "RootDnsStatus", "ALTER TABLE `AgentDomains` ADD COLUMN `RootDnsStatus` varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'PendingDns'");
        await EnsureTableColumnAsync(db, "AgentDomains", "RootRedirectsToWww", "ALTER TABLE `AgentDomains` ADD COLUMN `RootRedirectsToWww` tinyint(1) NOT NULL DEFAULT FALSE");
        await EnsureTableColumnAsync(db, "AgentDomains", "RootLastCheckedAt", "ALTER TABLE `AgentDomains` ADD COLUMN `RootLastCheckedAt` datetime(6) NULL");
        await EnsureTableColumnAsync(db, "AgentDomains", "RootLastError", "ALTER TABLE `AgentDomains` ADD COLUMN `RootLastError` varchar(1000) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        await EnsureTableColumnAsync(db, "AgentDomains", "CertificateAlertSentAt", "ALTER TABLE `AgentDomains` ADD COLUMN `CertificateAlertSentAt` datetime(6) NULL");
        // 553: the short address bound to the platform itself (an A record) instead of forwarded.
        await EnsureTableColumnAsync(db, "AgentDomains", "RootAzureBindingStatus", "ALTER TABLE `AgentDomains` ADD COLUMN `RootAzureBindingStatus` varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'NotConfigured'");
        await EnsureTableColumnAsync(db, "AgentDomains", "RootSslStatus", "ALTER TABLE `AgentDomains` ADD COLUMN `RootSslStatus` varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'NotConfigured'");
        await EnsureTableColumnAsync(db, "AgentDomains", "RootBoundAt", "ALTER TABLE `AgentDomains` ADD COLUMN `RootBoundAt` datetime(6) NULL");
        // 595: when the www name was bound, the start of its certificate's grace period (null for rows bound before).
        await EnsureTableColumnAsync(db, "AgentDomains", "BoundAt", "ALTER TABLE `AgentDomains` ADD COLUMN `BoundAt` datetime(6) NULL");
        // 506: the name whose CAA records keep DigiCert out (empty = nothing in the way).
        await EnsureTableColumnAsync(db, "AgentDomains", "CaaBlockingName", "ALTER TABLE `AgentDomains` ADD COLUMN `CaaBlockingName` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        // 592: proof that the domain is the adviser's (a TXT record holding VerificationToken). The column arrives
        // with the time as its default, so in the very statement that creates it every row already there counts
        // as proven: whatever fails after it, no live customer's domain goes dark. FinishDomainOwnershipReleaseAsync
        // then takes the proof back from the rows that are not live customers.
        await EnsureTableColumnAsync(db, "AgentDomains", "VerificationToken", "ALTER TABLE `AgentDomains` ADD COLUMN `VerificationToken` varchar(64) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        await EnsureTableColumnAsync(db, "AgentDomains", "OwnershipVerifiedAt", "ALTER TABLE `AgentDomains` ADD COLUMN `OwnershipVerifiedAt` datetime(6) NULL DEFAULT CURRENT_TIMESTAMP(6)");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `DomainClaimTokens` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `ProvenName` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `Token` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_DomainClaimTokens_AgentUserId_ProvenName` (`AgentUserId`, `ProvenName`)
    ) CHARACTER SET=utf8mb4;");
        await FinishDomainOwnershipReleaseAsync(db);

        // 595: when the adviser was emailed that the domain is live, or that it is stuck. Each arrives with the time as
        // its default, so every row already there counts as told (nobody hears about a domain connected long ago, or one
        // abandoned months back); then the default goes back to NULL for the rows added from now on.
        foreach (var column in new[] { "LiveEmailSentAt", "StuckEmailSentAt" })
        {
            await EnsureTableColumnAsync(db, "AgentDomains", column, $"ALTER TABLE `AgentDomains` ADD COLUMN `{column}` datetime(6) NULL DEFAULT CURRENT_TIMESTAMP(6)");
            if (await ColumnHasDefaultAsync(db, "AgentDomains", column))
            {
                // Except a domain being set up at the release: added in the last week it still hears when it is live, and
                // added in the last day it still hears if it is stuck (595's review, L11).
                var since = DateTime.UtcNow - (column == "LiveEmailSentAt" ? TimeSpan.FromDays(7) : TimeSpan.FromDays(1));
                await db.Database.ExecuteSqlRawAsync(
                    $"UPDATE `AgentDomains` SET `{column}` = NULL WHERE `CreatedAt` > {{0}} " +
                    "AND NOT (`AzureBindingStatus` = 'Bound' AND `SslStatus` IN ('Bound', 'SslBound'))", since);
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE `AgentDomains` ALTER COLUMN `{column}` SET DEFAULT NULL");
            }
        }
    }

    // 592: the release of proof of ownership, finished. The column arrived with the time as its default, so every
    // row that was there counts as proven (the live customers keep working whatever happens next). This takes the
    // proof back from the rows that are not live customers: a row made on or after the cut-off, or one whose www
    // name was never bound nor secured ("SslBound" is the legacy value some rows still carry, as ClientPortalUrls
    // allows). The cut-off is the day the takeover was used on a real domain: the owner's own test attached
    // www.411trades.com to another account on 2026-10-15 at 19:07 UTC, and no domain was added or saved between 13
    // and 15 October (the app's request log). A row with a value of its own was proven by its record and is never
    // touched. Then the default goes back to NULL, and that is the mark that this was done: a start that stopped
    // in between does it again (same rows, same result), and once it is done it never runs again -- a live
    // customer whose statuses read pending later on keeps the proof it was given.
    //
    // At every start after that, a row that is still unproven loses whatever "connected" the code before 592 gave
    // it (bound while one app still ran the old version during the release, or after a rollback): the domain check
    // would undo it at its next pass, and until then the portal's own address checks would trust it.
    public static readonly DateTime DomainOwnershipCutoffUtc = new(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc);

    public static async Task FinishDomainOwnershipReleaseAsync(IPRODbContext db)
    {
        if (await ColumnHasDefaultAsync(db, "AgentDomains", "OwnershipVerifiedAt"))
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync(
                    "UPDATE `AgentDomains` SET `OwnershipVerifiedAt` = NULL " +
                    "WHERE `OwnershipVerifiedAt` IS NOT NULL AND `VerificationToken` = '' " +
                    "AND NOT (`CreatedAt` < {0} AND (`AzureBindingStatus` = 'Bound' OR `SslStatus` IN ('Bound', 'SslBound')))",
                    DomainOwnershipCutoffUtc);
                // SET DEFAULT NULL, not DROP DEFAULT: a column with no default at all makes MySQL refuse every INSERT
                // that leaves it out.
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE `AgentDomains` ALTER COLUMN `OwnershipVerifiedAt` SET DEFAULT NULL");
            }
            catch (Exception ex)
            {
                // Loud on stderr as well as in the step's log line: until a start finishes this, domain rows that are
                // no live customer's (added from 15 October on, or never connected) count as proven.
                Console.Error.WriteLine($"[SchemaRepair] 592 NOT FINISHED: unproven domain rows still count as proven until a start-up finishes this step. {ex.Message}");
                throw new InvalidOperationException("592: the release of domain ownership proof is not finished; rows that are no live customer's still count as proven. Restart the app to finish it.", ex);
            }
        }

        await db.Database.ExecuteSqlRawAsync(
            "UPDATE `AgentDomains` SET `DnsStatus` = 'PendingDns', `AzureBindingStatus` = 'BindingPending', `SslStatus` = 'BindingPending', `RootRedirectsToWww` = 0 " +
            "WHERE `OwnershipVerifiedAt` IS NULL AND (`DnsStatus` = 'Bound' OR `AzureBindingStatus` = 'Bound' OR `SslStatus` IN ('Bound', 'SslBound'))");
    }

    private static async Task<bool> ColumnHasDefaultAsync(IPRODbContext db, string tableName, string columnName)
    {
        var ownsConnection = db.Database.GetDbConnection().State != System.Data.ConnectionState.Open;
        if (ownsConnection) await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = @"
    SELECT COUNT(1)
    FROM INFORMATION_SCHEMA.COLUMNS
    WHERE TABLE_SCHEMA = DATABASE()
      AND TABLE_NAME = @tableName
      AND COLUMN_NAME = @columnName
      AND COLUMN_DEFAULT IS NOT NULL";
            var tableParameter = command.CreateParameter();
            tableParameter.ParameterName = "@tableName";
            tableParameter.Value = tableName;
            command.Parameters.Add(tableParameter);
            var columnParameter = command.CreateParameter();
            columnParameter.ParameterName = "@columnName";
            columnParameter.Value = columnName;
            command.Parameters.Add(columnParameter);
            return Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
        }
        finally
        {
            if (ownsConnection) await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureWebsiteTemplateColumnAsync(IPRODbContext db, string columnName, string alterSql)
    {
        await EnsureTableColumnAsync(db, "WebsiteTemplates", columnName, alterSql);
    }

    // 683 (L01-23): the name EF gives the model's index on these three columns, so a test database (built from the
    // model) and production (built here) have the same one.
    public const string WebsiteLeadNotificationIndex = "IX_WebsiteLeads_NotificationSent_NotificationSentAt_CreatedAt";

    public static async Task EnsureWebsiteLeadSchemaAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "WebsiteLeads", "NotificationSent", "ALTER TABLE `WebsiteLeads` ADD COLUMN `NotificationSent` tinyint(1) NOT NULL DEFAULT TRUE");
            await EnsureTableColumnAsync(db, "WebsiteLeads", "NotificationError", "ALTER TABLE `WebsiteLeads` ADD COLUMN `NotificationError` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            // 632 H-2 (2026-11-24): when the notification went, so one sent later counts in the hour it was sent.
            await EnsureTableColumnAsync(db, "WebsiteLeads", "NotificationSentAt", "ALTER TABLE `WebsiteLeads` ADD COLUMN `NotificationSentAt` datetime(6) NULL");
            // 683 (audit 2026-11-26, L01-23): the hourly counts every public lead form asks for
            // (WebsiteLeadNotifications.SentSince) read this index instead of the whole table.
            await EnsureUniqueIndexAsync(db, "WebsiteLeads", WebsiteLeadNotificationIndex,
                $"ALTER TABLE `WebsiteLeads` ADD INDEX `{WebsiteLeadNotificationIndex}` (`NotificationSent`, `NotificationSentAt`, `CreatedAt`)");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureWebsiteContentBlockSchemaAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "WebsiteContentBlocks", "LayoutVariant", "ALTER TABLE `WebsiteContentBlocks` ADD COLUMN `LayoutVariant` varchar(30) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            // 553: the addresses a page had on the adviser's previous website (OldAddresses). Here, not with
            // the AgentWebsites columns: this step runs right after WebsiteContentSchema creates the table.
            await EnsureTableColumnAsync(db, "WebsitePages", "OldAddresses", "ALTER TABLE `WebsitePages` ADD COLUMN `OldAddresses` varchar(2000) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            // 578: a page's own language; empty = the website's.
            await EnsureTableColumnAsync(db, "WebsitePages", "Language", "ALTER TABLE `WebsitePages` ADD COLUMN `Language` varchar(5) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureDripCampaignEnrollmentSchemaAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "DripCampaignEnrollments", "UnsubscribeToken", "ALTER TABLE `DripCampaignEnrollments` ADD COLUMN `UnsubscribeToken` varchar(80) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            await EnsureTableColumnAsync(db, "DripCampaignEnrollments", "SendAttempts", "ALTER TABLE `DripCampaignEnrollments` ADD COLUMN `SendAttempts` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "DripCampaignEnrollments", "ClaimedAt", "ALTER TABLE `DripCampaignEnrollments` ADD COLUMN `ClaimedAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "DripCampaignEnrollments", "ClaimAttempts", "ALTER TABLE `DripCampaignEnrollments` ADD COLUMN `ClaimAttempts` int NOT NULL DEFAULT 0");
            // 764 + 784: the ready-made series a campaign came from, its start from a client's date, and the date an
            // enrolment started from.
            await EnsureTableColumnAsync(db, "DripCampaigns", "LibraryKey", "ALTER TABLE `DripCampaigns` ADD COLUMN `LibraryKey` varchar(60) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            await EnsureTableColumnAsync(db, "DripCampaigns", "AutoStartEventType", "ALTER TABLE `DripCampaigns` ADD COLUMN `AutoStartEventType` int NULL");
            await EnsureTableColumnAsync(db, "DripCampaigns", "AutoStartDaysBefore", "ALTER TABLE `DripCampaigns` ADD COLUMN `AutoStartDaysBefore` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "DripCampaigns", "AutoStartOn", "ALTER TABLE `DripCampaigns` ADD COLUMN `AutoStartOn` tinyint(1) NOT NULL DEFAULT FALSE");
            await EnsureTableColumnAsync(db, "DripCampaignEnrollments", "ClientLifeEventId", "ALTER TABLE `DripCampaignEnrollments` ADD COLUMN `ClientLifeEventId` int NULL");
            await EnsureTableColumnAsync(db, "DripCampaignEnrollments", "EventDate", "ALTER TABLE `DripCampaignEnrollments` ADD COLUMN `EventDate` datetime(6) NULL");
            // 797: a campaign's own document request, and what became of it for each enrolment.
            await EnsureTableColumnAsync(db, "DripCampaigns", "DocumentRequestOn", "ALTER TABLE `DripCampaigns` ADD COLUMN `DocumentRequestOn` tinyint(1) NOT NULL DEFAULT FALSE");
            await EnsureTableColumnAsync(db, "DripCampaigns", "DocumentRequestTitle", "ALTER TABLE `DripCampaigns` ADD COLUMN `DocumentRequestTitle` varchar(160) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            await EnsureTableColumnAsync(db, "DripCampaigns", "DocumentRequestItems", "ALTER TABLE `DripCampaigns` ADD COLUMN `DocumentRequestItems` longtext CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "DripCampaigns", "DocumentRequestOnSince", "ALTER TABLE `DripCampaigns` ADD COLUMN `DocumentRequestOnSince` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "DripCampaignEnrollments", "DocumentRequestCheckedAt", "ALTER TABLE `DripCampaignEnrollments` ADD COLUMN `DocumentRequestCheckedAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "DripCampaignEnrollments", "DocumentRequestId", "ALTER TABLE `DripCampaignEnrollments` ADD COLUMN `DocumentRequestId` int NULL");
            await EnsureTableColumnAsync(db, "DripCampaignEnrollments", "DocumentRequestNote", "ALTER TABLE `DripCampaignEnrollments` ADD COLUMN `DocumentRequestNote` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            // 683 (audit 2026-11-26, W05-20): an unsubscribe token that is not a newsletter recipient's is looked up here.
            await EnsureUniqueIndexAsync(db, "DripCampaignEnrollments", "IX_DripCampaignEnrollments_UnsubscribeToken",
                "ALTER TABLE `DripCampaignEnrollments` ADD INDEX `IX_DripCampaignEnrollments_UnsubscribeToken` (`UnsubscribeToken`)");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    // 663 (audit 08-20 L4): the Articles columns used to ride inside the drip-enrollment step above, so a failure
    // there was reported under the wrong name. Their own step now, run right after it.
    public static async Task EnsureArticleSchemaAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "Articles", "ImageSizeBytes", "ALTER TABLE `Articles` ADD COLUMN `ImageSizeBytes` bigint NOT NULL DEFAULT 0");
            // 578: what the article's picture shows (its alt text).
            await EnsureTableColumnAsync(db, "Articles", "ImageDescription", "ALTER TABLE `Articles` ADD COLUMN `ImageDescription` varchar(300) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    // DOCS/22 (prepaid-value honesty, 2026-08-20): cancelled-but-paid-through on Billings, and
    // refund bookkeeping on SubscriptionChanges for the SuperAdmin manual-refund queue.
    public static async Task EnsurePrepaidValueSchemaAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "Billings", "PaidThroughAt", "ALTER TABLE `Billings` ADD COLUMN `PaidThroughAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "RefundNetAmount", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `RefundNetAmount` decimal(10,2) NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "RefundTaxAmount", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `RefundTaxAmount` decimal(10,2) NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "RefundGrossAmount", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `RefundGrossAmount` decimal(10,2) NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "RefundStatus", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `RefundStatus` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "RefundPayPalTransactionId", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `RefundPayPalTransactionId` varchar(64) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "RefundWindowEndsAt", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `RefundWindowEndsAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "RefundResolvedAt", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `RefundResolvedAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "RefundResolutionNote", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `RefundResolutionNote` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    // 600 (2026-10-24): a refund marked Refunded in SuperAdmin -> Refunds is a credit note (CreditNotes in
    // IPRO.Billing): its number from the shared CN-YYYY-NNNN sequence, the day it was issued, the invoice it
    // credits with that invoice's tax region and rate, PayPal's refund id, and when the adviser was emailed.
    public static async Task EnsureRefundCreditNoteSchemaAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "CreditNoteNumber", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `CreditNoteNumber` varchar(30) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "CreditNoteIssuedAt", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `CreditNoteIssuedAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "CreditNoteInvoiceNumber", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `CreditNoteInvoiceNumber` varchar(64) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "CreditNoteTaxRate", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `CreditNoteTaxRate` decimal(7,5) NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "CreditNoteTaxRegion", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `CreditNoteTaxRegion` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "PayPalRefundId", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `PayPalRefundId` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "CreditNoteEmailSentAt", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `CreditNoteEmailSentAt` datetime(6) NULL");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureNewsLetterTemplateSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `NewsLetterTemplates` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `Name` varchar(160) CHARACTER SET utf8mb4 NOT NULL,
        `Description` varchar(500) CHARACTER SET utf8mb4 NOT NULL,
        `Subject` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `HtmlBody` longtext CHARACTER SET utf8mb4 NOT NULL,
        `TextBody` longtext CHARACTER SET utf8mb4 NOT NULL,
        `IsActive` tinyint(1) NOT NULL DEFAULT TRUE,
        `SortOrder` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

    }

    public static async Task EnsureDripCampaignStepSendSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `DripCampaignStepSends` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `DripCampaignEnrollmentId` int NOT NULL,
        `DripCampaignStepId` int NOT NULL,
        `StepIndex` int NOT NULL,
        `Email` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `RecipientName` varchar(160) CHARACTER SET utf8mb4 NOT NULL,
        `Status` int NOT NULL,
        `SendGridMessageId` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `FailureReason` varchar(1000) CHARACTER SET utf8mb4 NOT NULL,
        `SentAt` datetime(6) NULL,
        `DeliveredAt` datetime(6) NULL,
        `OpenedAt` datetime(6) NULL,
        `ClickedAt` datetime(6) NULL,
        `BouncedAt` datetime(6) NULL,
        `FailedAt` datetime(6) NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        // 652: a campaign's page and Email Activity count a step's sends; without this every count read the
        // whole table. Named as EF names it, so a database EF created already has it.
        await EnsureUniqueIndexAsync(db, "DripCampaignStepSends", "IX_DripCampaignStepSends_DripCampaignStepId",
            "ALTER TABLE `DripCampaignStepSends` ADD INDEX `IX_DripCampaignStepSends_DripCampaignStepId` (`DripCampaignStepId`)");
    }

    public static async Task EnsureDidYouKnowEmailQueueSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `DidYouKnowEmailQueueItems` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ArticleId` int NOT NULL,
        `ClientId` int NOT NULL,
        `ScheduledForUtc` datetime(6) NOT NULL,
        `ClaimedAtUtc` datetime(6) NULL,
        `SentAtUtc` datetime(6) NULL,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_DidYouKnowEmailQueueItems_Dispatch` (`SentAtUtc`, `ScheduledForUtc`)
    ) CHARACTER SET=utf8mb4;");

        // Existing installs already have the table, so CREATE TABLE IF NOT EXISTS is a no-op for them --
        // the column has to be added separately. ClaimedAtUtc separates "a run owns this" from "this was
        // delivered", so an item claimed by a process that then died is recoverable instead of silently
        // lost. See DidYouKnowEmailDispatchJob.
        await EnsureTableColumnAsync(db, "DidYouKnowEmailQueueItems", "ClaimedAtUtc",
            "ALTER TABLE `DidYouKnowEmailQueueItems` ADD COLUMN `ClaimedAtUtc` datetime(6) NULL");

        // 683 (W06-08): Email Activity finds an adviser's items through their clients, and one article's
        // recipients by the article; with neither column indexed both read the queue of every adviser.
        await EnsureUniqueIndexAsync(db, "DidYouKnowEmailQueueItems", "IX_DidYouKnowEmailQueueItems_ClientId",
            "ALTER TABLE `DidYouKnowEmailQueueItems` ADD INDEX `IX_DidYouKnowEmailQueueItems_ClientId` (`ClientId`)");
        await EnsureUniqueIndexAsync(db, "DidYouKnowEmailQueueItems", "IX_DidYouKnowEmailQueueItems_ArticleId",
            "ALTER TABLE `DidYouKnowEmailQueueItems` ADD INDEX `IX_DidYouKnowEmailQueueItems_ArticleId` (`ArticleId`)");

        // H14 (billing wave 2026-08-25): the attempt counter that bounds the stale-claim retry loop.
        await EnsureTableColumnAsync(db, "DidYouKnowEmailQueueItems", "SendAttempts",
            "ALTER TABLE `DidYouKnowEmailQueueItems` ADD COLUMN `SendAttempts` int NOT NULL DEFAULT 0");
    }

    // Wave-2 D (billing audit 2026-08-25): the cancellation-outcome fence -- see
    // BillingCancellationClaim. One row per billing, inserted in the same transaction as the
    // outcome it protects; the PRIMARY KEY is the mutual exclusion.
    public static async Task EnsureBillingCancellationClaimSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `BillingCancellationClaims` (
        `BillingId` int NOT NULL,
        `ClaimedAt` datetime(6) NOT NULL,
        `Trigger` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        PRIMARY KEY (`BillingId`)
    ) CHARACTER SET=utf8mb4;");
    }

    public static async Task EnsureNewsLetterClickTrackingSchemaAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "NewsLetterSends", "TotalClicked", "ALTER TABLE `NewsLetterSends` ADD COLUMN `TotalClicked` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "NewsLetters", "TotalClicked", "ALTER TABLE `NewsLetters` ADD COLUMN `TotalClicked` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "NewsLetters", "BannerUrl", "ALTER TABLE `NewsLetters` ADD COLUMN `BannerUrl` varchar(500) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "NewsLetters", "Edition", "ALTER TABLE `NewsLetters` ADD COLUMN `Edition` varchar(200) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "NewsLetters", "SidebarCtasJson", "ALTER TABLE `NewsLetters` ADD COLUMN `SidebarCtasJson` longtext CHARACTER SET utf8mb4 NULL");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureSupportTicketSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `SupportTickets` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `Subject` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `Status` int NOT NULL,
        `HasUnreadForAgent` tinyint(1) NOT NULL DEFAULT FALSE,
        `HasUnreadForAdmin` tinyint(1) NOT NULL DEFAULT TRUE,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        `LastMessageAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `SupportTicketMessages` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `SupportTicketId` int NOT NULL,
        `IsFromAdmin` tinyint(1) NOT NULL DEFAULT FALSE,
        `AuthorName` varchar(160) CHARACTER SET utf8mb4 NOT NULL,
        `Body` longtext CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        // 683 (D03-06): a ticket's thread is read by its ticket.
        await EnsureUniqueIndexAsync(db, "SupportTicketMessages", "IX_SupportTicketMessages_SupportTicketId",
            "ALTER TABLE `SupportTicketMessages` ADD INDEX `IX_SupportTicketMessages_SupportTicketId` (`SupportTicketId`)");
    }

    // 683 (audit 2026-11-26, D02-11): the three PromotionCodes text columns made nullable ONLY while one of them is
    // still NOT NULL. The ALTER ran at every start of both apps, taking an exclusive lock on the table each time (a
    // checkout reading promotion codes during a restart waited behind it). True when it ran.
    public static async Task<bool> MakePromotionCodeTextsNullableAsync(IPRODbContext db)
    {
        long notNull;
        var ownsConnection = db.Database.GetDbConnection().State != System.Data.ConnectionState.Open;
        if (ownsConnection) await db.Database.OpenConnectionAsync();
        try
        {
            await using var check = db.Database.GetDbConnection().CreateCommand();
            check.CommandText =
                "SELECT COUNT(1) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'PromotionCodes' " +
                "AND COLUMN_NAME IN ('Description', 'PayPalPromoPlanIdMonthly', 'PayPalPromoPlanIdAnnual') AND IS_NULLABLE = 'NO';";
            notNull = Convert.ToInt64(await check.ExecuteScalarAsync());
        }
        finally
        {
            if (ownsConnection) await db.Database.CloseConnectionAsync();
        }
        if (notNull == 0) return false;

        await db.Database.ExecuteSqlRawAsync(@"
    ALTER TABLE `PromotionCodes`
        MODIFY COLUMN `Description` varchar(300) CHARACTER SET utf8mb4 NULL,
        MODIFY COLUMN `PayPalPromoPlanIdMonthly` varchar(80) CHARACTER SET utf8mb4 NULL,
        MODIFY COLUMN `PayPalPromoPlanIdAnnual` varchar(80) CHARACTER SET utf8mb4 NULL;");
        return true;
    }

    public static async Task EnsurePromotionCodeSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PromotionCodes` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `Code` varchar(60) CHARACTER SET utf8mb4 NOT NULL,
        `Description` varchar(300) CHARACTER SET utf8mb4 NULL,
        `IsActive` tinyint(1) NOT NULL DEFAULT TRUE,
        `ExpiresAt` datetime(6) NULL,
        `MaxRedemptions` int NULL,
        `RedemptionCount` int NOT NULL DEFAULT 0,
        `RestrictedBillingRuleId` int NULL,
        `RecurringDiscountType` int NOT NULL DEFAULT 0,
        `RecurringDiscountValue` decimal(10,2) NOT NULL DEFAULT 0,
        `RecurringDurationCycles` int NULL,
        `SetupFeeDiscountType` int NOT NULL DEFAULT 0,
        `SetupFeeDiscountValue` decimal(10,2) NOT NULL DEFAULT 0,
        `PayPalPromoPlanIdMonthly` varchar(80) CHARACTER SET utf8mb4 NULL,
        `PayPalPromoPlanIdAnnual` varchar(80) CHARACTER SET utf8mb4 NULL,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_PromotionCodes_Code` (`Code`)
    ) CHARACTER SET=utf8mb4;");

        await MakePromotionCodeTextsNullableAsync(db);

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PromotionCodeRedemptions` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `PromotionCodeId` int NOT NULL,
        `AgentUserId` int NOT NULL,
        `BillingRuleId` int NOT NULL,
        `Period` int NOT NULL,
        `OriginalRecurringAmount` decimal(10,2) NOT NULL DEFAULT 0,
        `DiscountedRecurringAmount` decimal(10,2) NOT NULL DEFAULT 0,
        `OriginalSetupFee` decimal(10,2) NOT NULL DEFAULT 0,
        `DiscountedSetupFee` decimal(10,2) NOT NULL DEFAULT 0,
        `RedeemedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "SubscriptionChanges", "PromotionCodeId", "ALTER TABLE `SubscriptionChanges` ADD COLUMN `PromotionCodeId` int NULL");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureClientInvoiceSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ClientInvoices` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `ClientId` int NOT NULL,
        `DocumentType` int NOT NULL,
        `Status` int NOT NULL,
        `DocumentNumber` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `IssueDate` datetime(6) NOT NULL,
        `DueDate` datetime(6) NULL,
        `Currency` varchar(10) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'CAD',
        `SubTotal` decimal(10,2) NOT NULL DEFAULT 0,
        `TaxRegion` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `TaxRate` decimal(7,5) NOT NULL DEFAULT 0,
        `TaxAmount` decimal(10,2) NOT NULL DEFAULT 0,
        `Total` decimal(10,2) NOT NULL DEFAULT 0,
        `Notes` varchar(2000) CHARACTER SET utf8mb4 NULL,
        `PaidAt` datetime(6) NULL,
        `PaidMethod` int NULL,
        `ViewToken` varchar(80) CHARACTER SET utf8mb4 NOT NULL,
        `SentAt` datetime(6) NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_ClientInvoices_ViewToken` (`ViewToken`)
    ) CHARACTER SET=utf8mb4;");

        // LOW-3 (wave 5): the Quebec precision fix (2026-08-10) covered `Invoices` only --
        // decimal(6,4) rounds 0.14975 to 0.1498 and the CLIENT-facing invoice printed
        // "14.980 %". Same MODIFY-is-idempotent reasoning as EnsureTaxRateScaleAsync.
        await using (var scaleCheck = db.Database.GetDbConnection().CreateCommand())
        {
            scaleCheck.CommandText =
                "SELECT COALESCE(MAX(NUMERIC_SCALE), -1) FROM INFORMATION_SCHEMA.COLUMNS " +
                "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ClientInvoices' AND COLUMN_NAME = 'TaxRate';";
            await db.Database.OpenConnectionAsync();
            try
            {
                var scale = Convert.ToInt32(await scaleCheck.ExecuteScalarAsync());
                if (scale >= 0 && scale < 5)
                {
                    await db.Database.ExecuteSqlRawAsync(
                        "ALTER TABLE `ClientInvoices` MODIFY COLUMN `TaxRate` decimal(7,5) NOT NULL DEFAULT 0");
                }
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ClientInvoiceLineItems` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ClientInvoiceId` int NOT NULL,
        `Description` varchar(500) CHARACTER SET utf8mb4 NOT NULL,
        `Quantity` decimal(10,2) NOT NULL DEFAULT 1,
        `UnitPrice` decimal(10,2) NOT NULL DEFAULT 0,
        `Amount` decimal(10,2) NOT NULL DEFAULT 0,
        `IsTaxable` tinyint(1) NOT NULL DEFAULT 1,
        `SortOrder` int NOT NULL DEFAULT 0,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `RecurringInvoiceSchedules` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `ClientId` int NOT NULL,
        `Frequency` int NOT NULL,
        `NextRunDate` datetime(6) NOT NULL,
        `DueInDays` int NOT NULL DEFAULT 15,
        `IsActive` tinyint(1) NOT NULL DEFAULT TRUE,
        `Notes` varchar(2000) CHARACTER SET utf8mb4 NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `RecurringInvoiceLineItems` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `RecurringInvoiceScheduleId` int NOT NULL,
        `Description` varchar(500) CHARACTER SET utf8mb4 NOT NULL,
        `Quantity` decimal(10,2) NOT NULL DEFAULT 1,
        `UnitPrice` decimal(10,2) NOT NULL DEFAULT 0,
        `IsTaxable` tinyint(1) NOT NULL DEFAULT 1,
        `SortOrder` int NOT NULL DEFAULT 0,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        // 452 (2026-09-02): the invoice email log. Mirrors the EF model in IPRODbContext exactly
        // (lengths, indexes, the cascading FK) so a model-built test database and production agree.
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ClientInvoiceEmails` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ClientInvoiceId` int NOT NULL,
        `AgentUserId` int NOT NULL,
        `ClientId` int NOT NULL,
        `Kind` int NOT NULL,
        `Status` int NOT NULL,
        `ToEmail` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Subject` varchar(300) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `ProviderMessageId` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `LastEvent` varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `FailureReason` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SentAt` datetime(6) NULL,
        `DeliveredAt` datetime(6) NULL,
        `OpenedAt` datetime(6) NULL,
        `ClickedAt` datetime(6) NULL,
        `BouncedAt` datetime(6) NULL,
        `FailedAt` datetime(6) NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_ClientInvoiceEmails_ProviderMessageId` (`ProviderMessageId`),
        KEY `IX_ClientInvoiceEmails_ClientInvoiceId` (`ClientInvoiceId`),
        CONSTRAINT `FK_ClientInvoiceEmails_ClientInvoices_ClientInvoiceId` FOREIGN KEY (`ClientInvoiceId`) REFERENCES `ClientInvoices` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");

        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "AgentUsers", "DefaultPaymentLink", "ALTER TABLE `AgentUsers` ADD COLUMN `DefaultPaymentLink` varchar(500) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "AgentUsers", "PortalAccentColor", "ALTER TABLE `AgentUsers` ADD COLUMN `PortalAccentColor` varchar(20) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "AgentUsers", "PhotoUrl", "ALTER TABLE `AgentUsers` ADD COLUMN `PhotoUrl` varchar(500) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "AgentUsers", "PasswordResetToken", "ALTER TABLE `AgentUsers` ADD COLUMN `PasswordResetToken` varchar(80) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "AgentUsers", "PasswordResetTokenExpiresAt", "ALTER TABLE `AgentUsers` ADD COLUMN `PasswordResetTokenExpiresAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "AgentUsers", "TrialEndsAt", "ALTER TABLE `AgentUsers` ADD COLUMN `TrialEndsAt` datetime(6) NULL");
            // 570: the business's GST/HST registration number, printed on its invoices to clients. Both apps
            // read AgentUsers and both run this method at start-up, so whichever comes up first adds it.
            await EnsureTableColumnAsync(db, "AgentUsers", "TaxRegistrationNumber", "ALTER TABLE `AgentUsers` ADD COLUMN `TaxRegistrationNumber` varchar(60) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
            // 452: view stamps on the invoice itself.
            await EnsureTableColumnAsync(db, "ClientInvoices", "FirstViewedAt", "ALTER TABLE `ClientInvoices` ADD COLUMN `FirstViewedAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "ClientInvoices", "LastViewedAt", "ALTER TABLE `ClientInvoices` ADD COLUMN `LastViewedAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "ClientInvoices", "ViewCount", "ALTER TABLE `ClientInvoices` ADD COLUMN `ViewCount` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "AgentUsers", "TrialRemindersSentCount", "ALTER TABLE `AgentUsers` ADD COLUMN `TrialRemindersSentCount` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "ClientInvoices", "LastReminderSentAt", "ALTER TABLE `ClientInvoices` ADD COLUMN `LastReminderSentAt` datetime(6) NULL");
            // 563: tax is a choice on each line. DEFAULT 1 because every line written before this
            // was taxed whenever its invoice was.
            await EnsureTableColumnAsync(db, "ClientInvoiceLineItems", "IsTaxable", "ALTER TABLE `ClientInvoiceLineItems` ADD COLUMN `IsTaxable` tinyint(1) NOT NULL DEFAULT 1");
            await EnsureTableColumnAsync(db, "RecurringInvoiceLineItems", "IsTaxable", "ALTER TABLE `RecurringInvoiceLineItems` ADD COLUMN `IsTaxable` tinyint(1) NOT NULL DEFAULT 1");
            // 566: a discount on the whole invoice or on each item (InvoiceDiscountType: 0 none, 1 percent,
            // 2 dollars). DEFAULT 0 everywhere: nothing written before this carries a discount.
            await EnsureTableColumnAsync(db, "ClientInvoices", "DiscountType", "ALTER TABLE `ClientInvoices` ADD COLUMN `DiscountType` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "ClientInvoices", "DiscountValue", "ALTER TABLE `ClientInvoices` ADD COLUMN `DiscountValue` decimal(10,2) NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "ClientInvoices", "DiscountAmount", "ALTER TABLE `ClientInvoices` ADD COLUMN `DiscountAmount` decimal(10,2) NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "ClientInvoiceLineItems", "DiscountType", "ALTER TABLE `ClientInvoiceLineItems` ADD COLUMN `DiscountType` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "ClientInvoiceLineItems", "DiscountValue", "ALTER TABLE `ClientInvoiceLineItems` ADD COLUMN `DiscountValue` decimal(10,2) NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "ClientInvoiceLineItems", "DiscountAmount", "ALTER TABLE `ClientInvoiceLineItems` ADD COLUMN `DiscountAmount` decimal(10,2) NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "RecurringInvoiceSchedules", "DiscountType", "ALTER TABLE `RecurringInvoiceSchedules` ADD COLUMN `DiscountType` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "RecurringInvoiceSchedules", "DiscountValue", "ALTER TABLE `RecurringInvoiceSchedules` ADD COLUMN `DiscountValue` decimal(10,2) NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "RecurringInvoiceLineItems", "DiscountType", "ALTER TABLE `RecurringInvoiceLineItems` ADD COLUMN `DiscountType` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "RecurringInvoiceLineItems", "DiscountValue", "ALTER TABLE `RecurringInvoiceLineItems` ADD COLUMN `DiscountValue` decimal(10,2) NOT NULL DEFAULT 0");
            // 670: the day of the month a recurring schedule keeps. NULL on the schedules already there: the
            // job gives each one the day it is on at its next run.
            await EnsureTableColumnAsync(db, "RecurringInvoiceSchedules", "AnchorDay", "ALTER TABLE `RecurringInvoiceSchedules` ADD COLUMN `AnchorDay` int NULL");
            await EnsureUniqueIndexAsync(db, "ClientInvoices", "UX_ClientInvoices_Agent_DocumentNumber",
                "ALTER TABLE `ClientInvoices` ADD UNIQUE INDEX `UX_ClientInvoices_Agent_DocumentNumber` (`AgentUserId`, `DocumentNumber`)");
            // 683 (D03-06): these tables are made by the CREATE TABLE texts above, with a primary key and nothing
            // else, so every read of an invoice's lines, a schedule's lines or a client's invoices read the whole
            // table (every adviser's rows). Named as EF names them, so a database EF created already has them.
            await EnsureUniqueIndexAsync(db, "ClientInvoiceLineItems", "IX_ClientInvoiceLineItems_ClientInvoiceId",
                "ALTER TABLE `ClientInvoiceLineItems` ADD INDEX `IX_ClientInvoiceLineItems_ClientInvoiceId` (`ClientInvoiceId`)");
            await EnsureUniqueIndexAsync(db, "RecurringInvoiceLineItems", "IX_RecurringInvoiceLineItems_RecurringInvoiceScheduleId",
                "ALTER TABLE `RecurringInvoiceLineItems` ADD INDEX `IX_RecurringInvoiceLineItems_RecurringInvoiceScheduleId` (`RecurringInvoiceScheduleId`)");
            await EnsureUniqueIndexAsync(db, "ClientInvoices", "IX_ClientInvoices_ClientId",
                "ALTER TABLE `ClientInvoices` ADD INDEX `IX_ClientInvoices_ClientId` (`ClientId`)");
            await EnsureAdviserIndexesAsync(db);
            // Backstop for the 2026-08-05 domain-takeover fix. DescribeDomainClaimAsync is a read followed
            // by a write, so two simultaneous requests can both pass it; this makes the database the final
            // arbiter of who owns a hostname. EnsureUniqueIndexAsync tolerates pre-existing duplicate data
            // (it catches 1062 and leaves the index uncreated), so a dirty table cannot block startup.
            await EnsureUniqueIndexAsync(db, "AgentDomains", "UX_AgentDomains_DomainName",
                "ALTER TABLE `AgentDomains` ADD UNIQUE INDEX `UX_AgentDomains_DomainName` (`DomainName`)");
            // Auditor 5, F9: the model declares TemplateKey unique (IPRODbContext) but the two migrations
            // that create the index are among the 28 EF cannot see (TODO 425), and nothing else created
            // it. TemplateKey is the natural key template resolution joins on; a duplicate makes the
            // template an agent gets non-deterministic.
            await EnsureUniqueIndexAsync(db, "WebsiteTemplates", "IX_WebsiteTemplates_TemplateKey",
                "ALTER TABLE `WebsiteTemplates` ADD UNIQUE INDEX `IX_WebsiteTemplates_TemplateKey` (`TemplateKey`)");
            // Auditor 5, F10: PackageName is resolved by SEVEN call sites -- including
            // PackageEntitlementSeeder, which runs at every startup of both apps, and the legacy
            // package-number mapping in PackageEntitlementService. A second "IPro Gold" means agents
            // resolve to whichever row MySQL returns first: wrong features, wrong price, wrong PayPal
            // plan. PackagesController.Create also refuses duplicates now; this is the backstop.
            // (191) because PackageName is longtext (the migration-created type) and MySQL requires a
            // key length to index BLOB/TEXT -- found when the un-prefixed ALTER crashed a local boot.
            // 191 utf8mb4 chars fits the 767-byte index limit and is effectively full uniqueness here.
            await EnsureUniqueIndexAsync(db, "BillingRules", "UX_BillingRules_PackageName",
                "ALTER TABLE `BillingRules` ADD UNIQUE INDEX `UX_BillingRules_PackageName` (`PackageName`(191))");
            // 683 (audit 2026-11-26, W12-05): one website per adviser. Two overlapping first publishes each made an
            // AgentWebsites row, and every FirstOrDefault(w => w.AgentUserId == id) could pick either one.
            // WebsiteProvisioning re-reads on the duplicate-key error. Duplicates already there are not touched (each
            // has its own pages): they are named on stderr and the index waits until they are resolved.
            await EnsureAgentWebsitePerAdviserAsync(db);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    // 780: the stock-picture library. The table, then the pictures that ship with the portal that the table does not
    // have yet. A row that is there is never touched: a SuperAdmin may have renamed, regrouped or hidden it.
    public static async Task EnsureStockPictureSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `StockPictures` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `Url` varchar(500) CHARACTER SET utf8mb4 NOT NULL,
        `BannerUrl` varchar(500) CHARACTER SET utf8mb4 NOT NULL,
        `Name` varchar(120) CHARACTER SET utf8mb4 NOT NULL,
        `Category` varchar(60) CHARACTER SET utf8mb4 NOT NULL,
        `Source` varchar(500) CHARACTER SET utf8mb4 NOT NULL,
        `IsHidden` tinyint(1) NOT NULL DEFAULT FALSE,
        `CreatedAt` datetime(6) NOT NULL,
        `AddedBy` varchar(100) CHARACTER SET utf8mb4 NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_StockPictures_Url` (`Url`)
    ) CHARACTER SET=utf8mb4;");
        await StockPictures.AddMissingStartingPicturesAsync(db);
    }

    // 730 (decision 74): the profession an account names, and the AI's held first-pages draft, one an account.
    public static async Task EnsureFirstPagesSchemaAsync(IPRODbContext db)
    {
        await EnsureTableColumnAsync(db, "AgentUsers", "Profession", "ALTER TABLE `AgentUsers` ADD COLUMN `Profession` varchar(80) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `FirstPagesDrafts` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `Status` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `AnswersJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        `ProposalJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_FirstPagesDrafts_AgentUserId` (`AgentUserId`)
    ) CHARACTER SET=utf8mb4;");
    }

    public static async Task EnsureClientPortalSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PortalMessages` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ClientId` int NOT NULL,
        `IsFromClient` tinyint(1) NOT NULL DEFAULT FALSE,
        `AuthorName` varchar(160) CHARACTER SET utf8mb4 NOT NULL,
        `Body` longtext CHARACTER SET utf8mb4 NOT NULL,
        `IsReadByAgent` tinyint(1) NOT NULL DEFAULT FALSE,
        `IsReadByClient` tinyint(1) NOT NULL DEFAULT TRUE,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PortalDocuments` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ClientId` int NOT NULL,
        `UploadedByClient` tinyint(1) NOT NULL DEFAULT FALSE,
        `FileName` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `BlobUrl` varchar(1000) CHARACTER SET utf8mb4 NOT NULL,
        `ContentType` varchar(150) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `FileSizeBytes` bigint NOT NULL DEFAULT 0,
        `UploadedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        // 660: document requests (ClientDocumentRequest), their items, and an adviser's saved lists.
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ClientDocumentRequests` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ClientId` int NOT NULL,
        `Title` varchar(160) CHARACTER SET utf8mb4 NOT NULL,
        `Note` varchar(1000) CHARACTER SET utf8mb4 NOT NULL,
        `DueDate` date NULL,
        `Status` int NOT NULL DEFAULT 0,
        `RemindersPaused` tinyint(1) NOT NULL DEFAULT FALSE,
        `RemindersSent` int NOT NULL DEFAULT 0,
        `DueReminderSentAt` datetime(6) NULL,
        `LastEmailedAt` datetime(6) NULL,
        `EmailOwed` tinyint(1) NOT NULL DEFAULT FALSE,
        `AskedAgainAt` datetime(6) NULL,
        `EmailError` varchar(500) CHARACTER SET utf8mb4 NOT NULL,
        `FollowUpAdded` tinyint(1) NOT NULL DEFAULT FALSE,
        `CreatedAt` datetime(6) NOT NULL,
        `CompletedAt` datetime(6) NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_ClientDocumentRequests_ClientId` (`ClientId`),
        CONSTRAINT `FK_ClientDocumentRequests_Clients_ClientId` FOREIGN KEY (`ClientId`) REFERENCES `Clients` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ClientDocumentRequestItems` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ClientDocumentRequestId` int NOT NULL,
        `Name` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `SortOrder` int NOT NULL DEFAULT 0,
        `Status` int NOT NULL DEFAULT 0,
        `AskedAgainReason` varchar(500) CHARACTER SET utf8mb4 NOT NULL,
        `ClientNote` varchar(500) CHARACTER SET utf8mb4 NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_ClientDocumentRequestItems_ClientDocumentRequestId` (`ClientDocumentRequestId`),
        CONSTRAINT `FK_ClientDocumentRequestItems_Requests_ClientDocumentRequestId` FOREIGN KEY (`ClientDocumentRequestId`) REFERENCES `ClientDocumentRequests` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `DocumentRequestTemplates` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `Name` varchar(120) CHARACTER SET utf8mb4 NOT NULL,
        `ItemsText` longtext CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_DocumentRequestTemplates_AgentUserId` (`AgentUserId`)
    ) CHARACTER SET=utf8mb4;");

        // 770: when an item was last asked for again; its own email goes a quarter of an hour later.
        await EnsureTableColumnAsync(db, "ClientDocumentRequests", "AskedAgainAt",
            "ALTER TABLE `ClientDocumentRequests` ADD COLUMN `AskedAgainAt` datetime(6) NULL");

        // 658: online self-booking.
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `BookingSettings` (
        `AgentUserId` int NOT NULL,
        `IsOn` tinyint(1) NOT NULL DEFAULT FALSE,
        `PublicKey` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `WeeklyHours` varchar(1000) CHARACTER SET utf8mb4 NOT NULL,
        `DaysOff` longtext CHARACTER SET utf8mb4 NOT NULL,
        `NoticeHours` int NOT NULL DEFAULT 24,
        `DaysAhead` int NOT NULL DEFAULT 60,
        `GapMinutes` int NOT NULL DEFAULT 15,
        `MaxPerDay` int NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`AgentUserId`),
        UNIQUE KEY `IX_BookingSettings_PublicKey` (`PublicKey`),
        CONSTRAINT `FK_BookingSettings_AgentUsers_AgentUserId` FOREIGN KEY (`AgentUserId`) REFERENCES `AgentUsers` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");

        // 774: the calendar link.
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `CalendarLinks` (
        `AgentUserId` int NOT NULL,
        `LinkKey` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `LastReadAt` datetime(6) NULL,
        PRIMARY KEY (`AgentUserId`),
        UNIQUE KEY `IX_CalendarLinks_LinkKey` (`LinkKey`),
        CONSTRAINT `FK_CalendarLinks_AgentUsers_AgentUserId` FOREIGN KEY (`AgentUserId`) REFERENCES `AgentUsers` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `MeetingTypes` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `Name` varchar(80) CHARACTER SET utf8mb4 NOT NULL,
        `Minutes` int NOT NULL DEFAULT 30,
        `Place` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `SortOrder` int NOT NULL DEFAULT 0,
        PRIMARY KEY (`Id`),
        KEY `IX_MeetingTypes_AgentUserId` (`AgentUserId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `Bookings` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `LinkKey` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `AgentUserId` int NOT NULL,
        `ClientId` int NULL,
        `ClientFollowUpId` int NULL,
        `MeetingName` varchar(80) CHARACTER SET utf8mb4 NOT NULL,
        `Place` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `StartsAt` datetime(6) NOT NULL,
        `Minutes` int NOT NULL,
        `Status` int NOT NULL DEFAULT 0,
        `HeldUntil` datetime(6) NULL,
        `FirstName` varchar(80) CHARACTER SET utf8mb4 NOT NULL,
        `LastName` varchar(80) CHARACTER SET utf8mb4 NOT NULL,
        `Email` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `Phone` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `Note` varchar(1000) CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `BookedAt` datetime(6) NULL,
        `CancelledAt` datetime(6) NULL,
        `ReminderSentAt` datetime(6) NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_Bookings_AgentUserId_StartsAt` (`AgentUserId`, `StartsAt`),
        KEY `IX_Bookings_LinkKey` (`LinkKey`),
        KEY `IX_Bookings_ClientId` (`ClientId`),
        KEY `IX_Bookings_ClientFollowUpId` (`ClientFollowUpId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PortalAppointmentRequests` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ClientId` int NOT NULL,
        `Notes` varchar(2000) CHARACTER SET utf8mb4 NULL,
        `PreferredDate` datetime(6) NULL,
        `Status` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        `RespondedAt` datetime(6) NULL,
        `ScheduledAt` datetime(6) NULL,
        `ClientFollowUpId` int NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `GoogleCalendarConnections` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `GoogleAccountEmail` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `EncryptedAccessToken` longtext CHARACTER SET utf8mb4 NOT NULL,
        `EncryptedRefreshToken` longtext CHARACTER SET utf8mb4 NOT NULL,
        `AccessTokenExpiresAt` datetime(6) NOT NULL,
        `GoogleCalendarId` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'primary',
        `SyncToken` longtext CHARACTER SET utf8mb4 NULL,
        `IsActive` tinyint(1) NOT NULL DEFAULT TRUE,
        `ConnectedAt` datetime(6) NOT NULL,
        `LastSyncedAt` datetime(6) NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ExternalCalendarEvents` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `GoogleEventId` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Title` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `StartAt` datetime(6) NOT NULL,
        `EndAt` datetime(6) NULL,
        `LastSyncedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        // 632 (2026-11-24): the Google account the follow-ups were written to (AgentGoogleCalendarAccount). Matches
        // the EF model column for column.
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AgentGoogleCalendarAccounts` (
        `AgentUserId` int NOT NULL,
        `AccountHash` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`AgentUserId`),
        CONSTRAINT `FK_AgentGoogleCalendarAccounts_AgentUsers_AgentUserId` FOREIGN KEY (`AgentUserId`) REFERENCES `AgentUsers` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");

        // TODO 748 (X05-06): events iPro still owes Google a delete for (GoogleCalendarPendingDelete). Matches the
        // EF model column for column, its index included.
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `GoogleCalendarPendingDeletes` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `GoogleCalendarId` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `GoogleEventId` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `AccountHash` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `Attempts` int NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `LastAttemptAt` datetime(6) NULL,
        `LastError` varchar(200) CHARACTER SET utf8mb4 NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_GoogleCalendarPendingDeletes_AgentUserId` (`AgentUserId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "Clients", "PortalPasswordHash", "ALTER TABLE `Clients` ADD COLUMN `PortalPasswordHash` varchar(500) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "Clients", "PortalInviteToken", "ALTER TABLE `Clients` ADD COLUMN `PortalInviteToken` varchar(80) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "Clients", "PortalInviteTokenExpiresAt", "ALTER TABLE `Clients` ADD COLUMN `PortalInviteTokenExpiresAt` datetime(6) NULL");
            // 454: did the invite email go out, and if not, why.
            await EnsureTableColumnAsync(db, "Clients", "PortalInviteEmailedAt", "ALTER TABLE `Clients` ADD COLUMN `PortalInviteEmailedAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "Clients", "PortalInviteEmailError", "ALTER TABLE `Clients` ADD COLUMN `PortalInviteEmailError` varchar(500) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "Clients", "PortalActivatedAt", "ALTER TABLE `Clients` ADD COLUMN `PortalActivatedAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "PortalDocuments", "DocumentRequestItemId", "ALTER TABLE `PortalDocuments` ADD COLUMN `DocumentRequestItemId` int NULL");   // 660
            await EnsureTableColumnAsync(db, "PortalDocuments", "ScanStatus", "ALTER TABLE `PortalDocuments` ADD COLUMN `ScanStatus` int NOT NULL DEFAULT 0");   // 767
            await EnsureTableColumnAsync(db, "PortalDocuments", "ScannedAt", "ALTER TABLE `PortalDocuments` ADD COLUMN `ScannedAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "PortalAppointmentRequests", "ScheduledAt", "ALTER TABLE `PortalAppointmentRequests` ADD COLUMN `ScheduledAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "PortalAppointmentRequests", "ClientFollowUpId", "ALTER TABLE `PortalAppointmentRequests` ADD COLUMN `ClientFollowUpId` int NULL");
            await EnsureTableColumnAsync(db, "ClientFollowUps", "GoogleEventId", "ALTER TABLE `ClientFollowUps` ADD COLUMN `GoogleEventId` varchar(255) CHARACTER SET utf8mb4 NULL");
            // 493: a follow-up the adviser deleted from Google stays off Google (GoogleCalendarSyncJob).
            await EnsureTableColumnAsync(db, "ClientFollowUps", "GoogleUnlinkedAt", "ALTER TABLE `ClientFollowUps` ADD COLUMN `GoogleUnlinkedAt` datetime(6) NULL");
            // 601 (2026-10-24): NULL on every connection that exists at the release, so each one's calendar is read
            // in full once and the events written before 601 (shifted by the UTC offset) are put right.
            await EnsureTableColumnAsync(db, "GoogleCalendarConnections", "LocalTimesResyncedAt", "ALTER TABLE `GoogleCalendarConnections` ADD COLUMN `LocalTimesResyncedAt` datetime(6) NULL");
            // 632 (2026-11-01): the adviser is told when a connection stops working (GoogleCalendarSyncJob).
            await EnsureTableColumnAsync(db, "GoogleCalendarConnections", "FailedRuns", "ALTER TABLE `GoogleCalendarConnections` ADD COLUMN `FailedRuns` int NOT NULL DEFAULT 0");
            await EnsureTableColumnAsync(db, "GoogleCalendarConnections", "StoppedSyncingAt", "ALTER TABLE `GoogleCalendarConnections` ADD COLUMN `StoppedSyncingAt` datetime(6) NULL");
            // 632 (2026-11-24): Disconnect deletes an adviser's copies inside a transaction, which without an index
            // read and held every adviser's rows; the sync also finds each copy by adviser and event.
            await EnsureUniqueIndexAsync(db, "ExternalCalendarEvents", "IX_ExternalCalendarEvents_AgentUserId_GoogleEventId",
                "ALTER TABLE `ExternalCalendarEvents` ADD INDEX `IX_ExternalCalendarEvents_AgentUserId_GoogleEventId` (`AgentUserId`, `GoogleEventId`)");
            // 683 (audit 2026-11-26, D03-11): one Google Calendar connection per adviser, made only when no adviser has two.
            await GoogleConnectionSchema.EnsureOnePerAdviserAsync(db);
            // 652: a client's documents are read by client, in the portal and on the client's page.
            await EnsureUniqueIndexAsync(db, "PortalDocuments", "IX_PortalDocuments_ClientId",
                "ALTER TABLE `PortalDocuments` ADD INDEX `IX_PortalDocuments_ClientId` (`ClientId`)");
            // 683 (D03-06): the client portal's home counts a client's messages and appointment requests on every
            // visit; neither table had an index beside its primary key.
            await EnsureUniqueIndexAsync(db, "PortalMessages", "IX_PortalMessages_ClientId",
                "ALTER TABLE `PortalMessages` ADD INDEX `IX_PortalMessages_ClientId` (`ClientId`)");
            await EnsureUniqueIndexAsync(db, "PortalAppointmentRequests", "IX_PortalAppointmentRequests_ClientId",
                "ALTER TABLE `PortalAppointmentRequests` ADD INDEX `IX_PortalAppointmentRequests_ClientId` (`ClientId`)");
            // 683 (D03-05): the activation page is open to anyone and finds the client by this token. Without an
            // index every request for it, with any text as the token, read every adviser's contacts.
            await EnsureUniqueIndexAsync(db, "Clients", "IX_Clients_PortalInviteToken",
                "ALTER TABLE `Clients` ADD INDEX `IX_Clients_PortalInviteToken` (`PortalInviteToken`)");
            // TODO 698: the portal's sign-in finds the client by email; on iPro's shared address with no adviser
            // named that read every adviser's clients. Production's column is longtext, which takes only a prefix
            // index; 191 characters covers any real address.
            await EnsureUniqueIndexAsync(db, "Clients", "IX_Clients_Email",
                "ALTER TABLE `Clients` ADD INDEX `IX_Clients_Email` (`Email`(191))");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureClientLifeEventSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ClientLifeEvents` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ClientId` int NOT NULL,
        `EventType` int NOT NULL,
        `Label` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `EventDate` datetime(6) NOT NULL,
        `ReminderDaysBefore` int NOT NULL DEFAULT 7,
        `IsActive` tinyint(1) NOT NULL DEFAULT TRUE,
        `LastReminderYear` int NULL,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "Clients", "LastBirthdayReminderYear", "ALTER TABLE `Clients` ADD COLUMN `LastBirthdayReminderYear` int NULL");
            await EnsureTableColumnAsync(db, "ClientLifeEvents", "LastCheckedAt", "ALTER TABLE `ClientLifeEvents` ADD COLUMN `LastCheckedAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "Clients", "BirthdayReminderLastCheckedAt", "ALTER TABLE `Clients` ADD COLUMN `BirthdayReminderLastCheckedAt` datetime(6) NULL");
            // 784: a date that comes once, or every year as before.
            await EnsureTableColumnAsync(db, "ClientLifeEvents", "ComesOnce", "ALTER TABLE `ClientLifeEvents` ADD COLUMN `ComesOnce` tinyint(1) NOT NULL DEFAULT FALSE");
            // 652: a client's page reads its life events by client.
            await EnsureUniqueIndexAsync(db, "ClientLifeEvents", "IX_ClientLifeEvents_ClientId",
                "ALTER TABLE `ClientLifeEvents` ADD INDEX `IX_ClientLifeEvents_ClientId` (`ClientId`)");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureAgentDocumentSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AgentDocuments` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `FileName` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `BlobUrl` varchar(1000) CHARACTER SET utf8mb4 NOT NULL,
        `ContentType` varchar(150) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `FileSizeBytes` bigint NOT NULL DEFAULT 0,
        `Category` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `UploadedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");
        await EnsureTableColumnAsync(db, "AgentDocuments", "ScanStatus", "ALTER TABLE `AgentDocuments` ADD COLUMN `ScanStatus` int NOT NULL DEFAULT 0");   // 767
        await EnsureTableColumnAsync(db, "AgentDocuments", "ScannedAt", "ALTER TABLE `AgentDocuments` ADD COLUMN `ScannedAt` datetime(6) NULL");
    }

    public static async Task EnsureSocialPostSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `SocialPostDrafts` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `Topic` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Body` longtext CHARACTER SET utf8mb4 NOT NULL,
        `Status` int NOT NULL DEFAULT 0,
        `PostedAt` datetime(6) NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "SocialPostDrafts", "ScheduledAt", "ALTER TABLE `SocialPostDrafts` ADD COLUMN `ScheduledAt` datetime(6) NULL");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureECardDesignSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ECardDesigns` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `Key` varchar(80) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Occasion` varchar(80) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Name` varchar(120) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Kind` varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'image',
        `DefaultHeaderText` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `DefaultMessage` varchar(600) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `ImageUrl` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Width` int NOT NULL DEFAULT 0,
        `Height` int NOT NULL DEFAULT 0,
        `Accent` varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Emoji` varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `IsDark` tinyint(1) NOT NULL DEFAULT 1,
        `IsActive` tinyint(1) NOT NULL DEFAULT 1,
        `SortOrder` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE INDEX `IX_ECardDesigns_Key` (`Key`)
    ) CHARACTER SET=utf8mb4;

    CREATE TABLE IF NOT EXISTS `ELetterTemplates` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `Key` varchar(80) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Name` varchar(120) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Description` varchar(400) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Subject` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Body` longtext CHARACTER SET utf8mb4 NOT NULL,
        `IsActive` tinyint(1) NOT NULL DEFAULT 1,
        `SortOrder` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE INDEX `IX_ELetterTemplates_Key` (`Key`)
    ) CHARACTER SET=utf8mb4;");
    }

    // What an e-card design's or e-letter template's key may be (SuperAdmin's NormaliseKey cuts at this).
    public const int KeyLength = 80;

    // Runs `widen` when the column is a character column shorter than `length`. A column that is already that
    // long, is a text column, or does not exist is left alone.
    public static async Task<bool> WidenVarcharAsync(IPRODbContext db, string table, string column, int length, string widen)
    {
        long now;
        await using (var check = db.Database.GetDbConnection().CreateCommand())
        {
            check.CommandText =
                "SELECT COALESCE(MAX(CHARACTER_MAXIMUM_LENGTH), -1) FROM INFORMATION_SCHEMA.COLUMNS " +
                "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @t AND COLUMN_NAME = @c;";
            var t = check.CreateParameter(); t.ParameterName = "@t"; t.Value = table; check.Parameters.Add(t);
            var c = check.CreateParameter(); c.ParameterName = "@c"; c.Value = column; check.Parameters.Add(c);
            await db.Database.OpenConnectionAsync();
            try { now = Convert.ToInt64(await check.ExecuteScalarAsync()); }
            finally { await db.Database.CloseConnectionAsync(); }
        }
        if (now < 0 || now >= length) return false;
        await db.Database.ExecuteSqlRawAsync(widen);
        return true;
    }

    public static async Task EnsureECardSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ECards` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `Occasion` varchar(80) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'Birthday',
        `Subject` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Message` varchar(2000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Status` varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'Draft',
        `ScheduledAt` datetime(6) NOT NULL,
        `SentAt` datetime(6) NULL,
        `TotalRecipients` int NOT NULL DEFAULT 0,
        `TotalSent` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;

    CREATE TABLE IF NOT EXISTS `ECardRecipients` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ECardId` int NOT NULL,
        `ClientId` int NOT NULL,
        `Email` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `RecipientName` varchar(160) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Status` varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'Queued',
        `SendGridMessageId` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `FailureReason` varchar(1000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SentAt` datetime(6) NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        INDEX `IX_ECardRecipients_ECardId` (`ECardId`)
    ) CHARACTER SET=utf8mb4;");
        // 683 (W05-10, A03-04, D03-03): ECards.Occasion holds a design's KEY, and SuperAdmin lets a key be 80
        // characters (left blank it is made from occasion + name, so 41 and more is easy). The column held 40:
        // a card made from such a design was refused by the database when the adviser pressed Send. Widened where
        // the table already exists; a second run finds 80 and does nothing.
        await WidenVarcharAsync(db, "ECards", "Occasion", KeyLength,
            "ALTER TABLE `ECards` MODIFY COLUMN `Occasion` varchar(80) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'Birthday'");
        // Delivery-tracking columns (LastEvent/DeliveredAt/OpenedAt/ClickedAt/BouncedAt) are NOT listed
        // above on purpose -- EmailDeliverySchema.EnsureAsync owns them for all three recipient tables,
        // in both apps, from one list. Adding them here too would create a second place to keep in sync.
    }

    public static async Task EnsureELetterSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ELetters` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `TemplateKey` varchar(80) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Subject` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Body` longtext CHARACTER SET utf8mb4 NOT NULL,
        `Status` varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'Draft',
        `ScheduledAt` datetime(6) NOT NULL,
        `SentAt` datetime(6) NULL,
        `TotalRecipients` int NOT NULL DEFAULT 0,
        `TotalSent` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;

    CREATE TABLE IF NOT EXISTS `ELetterRecipients` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ELetterId` int NOT NULL,
        `ClientId` int NOT NULL,
        `Email` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `RecipientName` varchar(160) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Status` varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'Queued',
        `SendGridMessageId` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `FailureReason` varchar(1000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SentAt` datetime(6) NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        INDEX `IX_ELetterRecipients_ELetterId` (`ELetterId`)
    ) CHARACTER SET=utf8mb4;");
        // 683 (D03-03): the same for a letter's template key, which held 60 of the 80 a key may have.
        await WidenVarcharAsync(db, "ELetters", "TemplateKey", KeyLength,
            "ALTER TABLE `ELetters` MODIFY COLUMN `TemplateKey` varchar(80) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        // Delivery-tracking columns are owned by EmailDeliverySchema.EnsureAsync -- see EnsureECardSchemaAsync.

        // 683 (D03-07): once more, now that the tables the later steps make are there. On a database that already
        // has its tables the first call (in the invoice step) did everything and this one only looks.
        await EnsureAdviserIndexesAsync(db);
        // TODO 698: the columns a client's (or a code's) rows are found by, for the same reason.
        await EnsureClientIndexesAsync(db);
    }

    // 683 (audit 2026-11-26, D03-04): the password-reset and portal-invitation tokens were stored as they are
    // emailed. From this release the columns hold the SHA-256 only (AccountLinkTokens). This replaces the
    // tokens already stored (Guid "N": exactly 32 characters) by their hash, so a link emailed before the
    // release still opens. A hash is 64 characters, so a second start changes nothing. Called by the PORTAL
    // only (IPRO.Web): the Admin app must not run it while a portal that compares plain tokens is still live.
    public static async Task HashStoredAccountLinkTokensAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE `AgentUsers` SET `PasswordResetToken` = LOWER(SHA2(LOWER(`PasswordResetToken`), 256)) " +
            "WHERE `PasswordResetToken` IS NOT NULL AND CHAR_LENGTH(`PasswordResetToken`) = 32");
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE `Clients` SET `PortalInviteToken` = LOWER(SHA2(LOWER(`PortalInviteToken`), 256)) " +
            "WHERE `PortalInviteToken` IS NOT NULL AND CHAR_LENGTH(`PortalInviteToken`) = 32");
    }

    // 683 (audit 2026-11-26, L01-03; the owner's decision 20 of 2026-12-01): a client's Country was free text and
    // the tax on the adviser's invoices read it, so "CAN", "CDN" or "Ontario, Canada" made untaxed invoices. The
    // rule now reads those spellings as Canada (ClientCountries.MeansCanada) and the forms and the import store
    // "Canada"; this corrects the rows stored before, and ONLY the spellings the owner approved: Canada, CAN and
    // CDN in any capitals, with or without full stops at the end. Narrower than MeansCanada on purpose: "CA" is
    // left as typed (the rule reads it as Canada, as it always did, but an adviser may have meant California and
    // the text prints on documents), and so is "<something>, Canada" ("Ontario, Canada" on a record with no
    // province is the only place that says Ontario). Any other value is left as typed. UpdatedAt is not touched
    // (the adviser changed nothing). Issued invoices are not touched.
    // Idempotent: a corrected row is exactly 'Canada' and no longer matches.
    public static async Task<int> CorrectClientCountriesThatMeanCanadaAsync(IPRODbContext db)
    {
        return await db.Database.ExecuteSqlRawAsync(@"
    UPDATE `Clients`
    SET `Country` = 'Canada'
    WHERE CAST(`Country` AS BINARY) <> CAST('Canada' AS BINARY)
      AND LOWER(TRIM(TRIM(TRAILING '.' FROM TRIM(`Country`)))) IN ('canada', 'can', 'cdn');");
    }

    // 481 (2026-09-12): a Queued recipient row under a letter or card that is already Sent or Failed
    // is a contradiction the sweep never resolves -- the parent is finished, so nothing will pick the
    // row up again. It happened when the parent was saved (already due) before its recipient rows
    // and the minutely job claimed it in the gap; the creation is one transaction now, and this
    // marks what that gap left behind, with the reason on the row where Email Activity's Issue
    // column reads it. Idempotent: a repaired row is Failed and no longer matches.
    public static async Task<int> RepairRecipientsStrandedUnderFinishedSendsAsync(IPRODbContext db)
    {
        const string letterReason = "Not sent: the letter finished before this recipient was picked up (a gap at creation, closed 2026-09-12). Send it again.";
        const string cardReason = "Not sent: the card finished before this recipient was picked up (a gap at creation, closed 2026-09-12). Send it again.";
        var now = DateTime.UtcNow;

        var letters = await db.ELetterRecipients
            .Where(r => r.Status == ELetterRecipientStatuses.Queued
                        && db.ELetters.Any(l => l.Id == r.ELetterId && (l.Status == ELetterStatuses.Sent || l.Status == ELetterStatuses.Failed)))
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, ELetterRecipientStatuses.Failed)
                .SetProperty(r => r.FailureReason, letterReason)
                .SetProperty(r => r.UpdatedAt, now));

        var cards = await db.ECardRecipients
            .Where(r => r.Status == ECardRecipientStatuses.Queued
                        && db.ECards.Any(c => c.Id == r.ECardId && (c.Status == ECardStatuses.Sent || c.Status == ECardStatuses.Failed)))
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, ECardRecipientStatuses.Failed)
                .SetProperty(r => r.FailureReason, cardReason)
                .SetProperty(r => r.UpdatedAt, now));

        return letters + cards;
    }

    public static async Task EnsureTestimonialSubmissionSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `TestimonialSubmissions` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `FirstName` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `LastName` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Email` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Body` longtext CHARACTER SET utf8mb4 NOT NULL,
        `Status` int NOT NULL DEFAULT 0,
        `SubmittedAt` datetime(6) NOT NULL,
        `ReviewedAt` datetime(6) NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "TestimonialSubmissions", "ClientId", "ALTER TABLE `TestimonialSubmissions` ADD COLUMN `ClientId` int NULL");
            await EnsureTableColumnAsync(db, "TestimonialSubmissions", "RequestToken", "ALTER TABLE `TestimonialSubmissions` ADD COLUMN `RequestToken` varchar(80) CHARACTER SET utf8mb4 NULL");
            // 683 (audit 2026-11-26, W03-29): the public /testimonial/{token} page finds its row by token; without an index
            // every lookup (and every scanner's guess) read the whole table.
            await EnsureUniqueIndexAsync(db, "TestimonialSubmissions", "IX_TestimonialSubmissions_RequestToken",
                "ALTER TABLE `TestimonialSubmissions` ADD INDEX `IX_TestimonialSubmissions_RequestToken` (`RequestToken`)");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureAgentDailyInsightSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AgentDailyInsights` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `NewLeadCount` int NOT NULL DEFAULT 0,
        `StaleLeadCount` int NOT NULL DEFAULT 0,
        `NoFollowUpClientCount` int NOT NULL DEFAULT 0,
        `SuggestedActionType` varchar(30) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'None',
        `SuggestedActionText` varchar(300) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SuggestedActionUrl` varchar(300) CHARACTER SET utf8mb4 NULL,
        `SuggestedActionReason` varchar(1000) CHARACTER SET utf8mb4 NULL,
        `GeneratedAt` datetime(6) NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_AgentDailyInsights_AgentUserId` (`AgentUserId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "AgentDailyInsights", "RelatedEntityId", "ALTER TABLE `AgentDailyInsights` ADD COLUMN `RelatedEntityId` int NULL");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureAiUsageSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AiUsageDailyLogs` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `Date` date NOT NULL,
        `CallCount` int NOT NULL DEFAULT 0,
        `InputTokens` bigint NOT NULL DEFAULT 0,
        `OutputTokens` bigint NOT NULL DEFAULT 0,
        `EstimatedCostUsd` decimal(10,4) NOT NULL DEFAULT 0,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_AiUsageDailyLogs_Date` (`Date`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AiBillingSettings` (
        `Id` int NOT NULL,
        `TotalFundedUsd` decimal(10,4) NOT NULL DEFAULT 0,
        `LowBalanceThresholdPercent` int NOT NULL DEFAULT 20,
        `UpdatedAt` datetime(6) NOT NULL,
        `DraftsPerAccountPerDay` int NOT NULL DEFAULT 40,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    INSERT INTO `AiBillingSettings` (`Id`, `TotalFundedUsd`, `LowBalanceThresholdPercent`, `UpdatedAt`)
    SELECT 1, 0, 20, UTC_TIMESTAMP()
    WHERE NOT EXISTS (SELECT 1 FROM `AiBillingSettings` WHERE `Id` = 1);");

        // 679: the AI drafts each account has a day, set on SuperAdmin's AI Usage page.
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "AiBillingSettings", "DraftsPerAccountPerDay", "ALTER TABLE `AiBillingSettings` ADD COLUMN `DraftsPerAccountPerDay` int NOT NULL DEFAULT 40");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureTrialFeatureSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `TrialInviteCodes` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `Code` varchar(60) CHARACTER SET utf8mb4 NOT NULL,
        `Description` varchar(300) CHARACTER SET utf8mb4 NULL,
        `BillingRuleId` int NOT NULL,
        `IsActive` tinyint(1) NOT NULL DEFAULT TRUE,
        `ExpiresAt` datetime(6) NULL,
        `MaxRedemptions` int NULL,
        `RedemptionCount` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_TrialInviteCodes_Code` (`Code`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `TrialInviteCodeRedemptions` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `TrialInviteCodeId` int NOT NULL,
        `AgentUserId` int NOT NULL,
        `RedeemedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `TrialSettings` (
        `Id` int NOT NULL,
        `GracePeriodDays` int NOT NULL DEFAULT 1,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        // Same "INSERT ... SELECT ... WHERE NOT EXISTS" singleton pattern as AiBillingSettings above.
        // 683 (audit 2026-11-26, D02-17): this insert's row count used to gate a one-time backfill that gave every
        // account with no trial end and no active billing a week's trial. A missing row (a restore, a hand clean-up)
        // made it run again on accounts that never had a trial. Every environment ran it in summer 2026 and a new
        // database has no accounts at its first start, so the backfill is gone and only the settings row is made.
        await db.Database.ExecuteSqlRawAsync(@"
    INSERT INTO `TrialSettings` (`Id`, `GracePeriodDays`, `UpdatedAt`)
    SELECT 1, 1, UTC_TIMESTAMP()
    WHERE NOT EXISTS (SELECT 1 FROM `TrialSettings` WHERE `Id` = 1);");
    }

    // 683 (audit 2026-11-26, A03-02, D02-03, A03-06): what iPro ships and has already put into the library
    // (SeededItem, SeedLedger). The starter article, starter form and website template seeders read and write it,
    // so it must exist before the first of them runs, in both apps: the article and the form steps below call it.
    public static async Task EnsureSeededItemsSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `SeededItems` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `Kind` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `SeedKey` varchar(300) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
        `SeededAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_SeededItems_Kind_SeedKey` (`Kind`, `SeedKey`)
    ) CHARACTER SET=utf8mb4;");
    }

    public static async Task EnsureWebsiteStarterArticleSchemaAsync(IPRODbContext db)
    {
        await EnsureSeededItemsSchemaAsync(db);   // 683 (A03-02): the seeder that follows reads it
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `WebsiteStarterArticles` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `BusinessType` varchar(80) CHARACTER SET utf8mb4 NOT NULL,
        `Title` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `Summary` varchar(500) CHARACTER SET utf8mb4 NULL,
        `Content` longtext CHARACTER SET utf8mb4 NULL,
        `ImageUrl` varchar(1000) CHARACTER SET utf8mb4 NULL,
        `IsActive` tinyint(1) NOT NULL DEFAULT TRUE,
        `SortOrder` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");

        await EnsureTableColumnAsync(db, "WebsiteStarterArticles", "Category", "ALTER TABLE `WebsiteStarterArticles` ADD COLUMN `Category` varchar(120) CHARACTER SET utf8mb4 NULL");
    }

    public static async Task EnsureWebsiteStarterFormSchemaAsync(IPRODbContext db)
    {
        await EnsureSeededItemsSchemaAsync(db);   // 683 (A03-06): the seeder that follows reads it
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `WebsiteStarterForms` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `BusinessType` varchar(80) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'All',
        `Title` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Description` varchar(2000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SubmitButtonText` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SuccessMessage` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `IsActive` tinyint(1) NOT NULL DEFAULT 1,
        `SortOrder` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `idx_website_starter_forms_business_type` (`BusinessType`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `WebsiteStarterFormFields` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `WebsiteStarterFormId` int NOT NULL,
        `FieldType` varchar(50) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Label` varchar(300) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Placeholder` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `HelpText` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `IsRequired` tinyint(1) NOT NULL DEFAULT 0,
        `SortOrder` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `idx_website_starter_form_fields_form` (`WebsiteStarterFormId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `WebsiteStarterFormFieldOptions` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `WebsiteStarterFormFieldId` int NOT NULL,
        `Text` varchar(300) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SortOrder` int NOT NULL DEFAULT 0,
        PRIMARY KEY (`Id`),
        KEY `idx_website_starter_form_field_options_field` (`WebsiteStarterFormFieldId`)
    ) CHARACTER SET=utf8mb4;");

        // 683 (A03-06): the key of the form a new site's Request Meeting page gets (WebsiteStarterForm.SystemKey).
        await EnsureTableColumnAsync(db, "WebsiteStarterForms", "SystemKey", "ALTER TABLE `WebsiteStarterForms` ADD COLUMN `SystemKey` varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
    }

    public static async Task EnsurePollSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PollSurveys` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `Title` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Subject` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `IntroText` varchar(2000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Status` int NOT NULL DEFAULT 0,
        `ScheduledAt` datetime(6) NULL,
        `SentAt` datetime(6) NULL,
        `TotalRecipients` int NOT NULL DEFAULT 0,
        `TotalSent` int NOT NULL DEFAULT 0,
        `TotalFailed` int NOT NULL DEFAULT 0,
        `TotalResponded` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `idx_poll_surveys_agent` (`AgentUserId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PollQuestions` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `PollSurveyId` int NOT NULL,
        `Text` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SortOrder` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `idx_poll_questions_survey` (`PollSurveyId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PollOptions` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `PollQuestionId` int NOT NULL,
        `Text` varchar(300) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SortOrder` int NOT NULL DEFAULT 0,
        PRIMARY KEY (`Id`),
        KEY `idx_poll_options_question` (`PollQuestionId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PollSends` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `PollSurveyId` int NOT NULL,
        `AgentUserId` int NOT NULL,
        `AudienceType` int NOT NULL DEFAULT 0,
        `AudienceLabel` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `ClientCategoryId` int NULL,
        `ClientId` int NULL,
        `Status` int NOT NULL DEFAULT 0,
        `ScheduledAt` datetime(6) NOT NULL,
        `SentAt` datetime(6) NULL,
        `TotalRecipients` int NOT NULL DEFAULT 0,
        `TotalSent` int NOT NULL DEFAULT 0,
        `TotalFailed` int NOT NULL DEFAULT 0,
        `TotalResponded` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `idx_poll_sends_survey` (`PollSurveyId`),
        KEY `idx_poll_sends_agent_scheduled` (`AgentUserId`, `ScheduledAt`),
        KEY `idx_poll_sends_status_scheduled` (`Status`, `ScheduledAt`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PollRecipients` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `PollSurveyId` int NOT NULL,
        `PollSendId` int NULL,
        `ClientId` int NULL,
        `Email` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `RecipientName` varchar(160) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Status` int NOT NULL DEFAULT 0,
        `SendGridMessageId` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `VoteToken` varchar(80) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `FailureReason` varchar(1000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SentAt` datetime(6) NULL,
        `FailedAt` datetime(6) NULL,
        `RespondedAt` datetime(6) NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `idx_poll_recipients_survey` (`PollSurveyId`),
        KEY `idx_poll_recipients_send` (`PollSendId`),
        KEY `idx_poll_recipients_vote_token` (`VoteToken`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PollAnswers` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `PollRecipientId` int NOT NULL,
        `PollQuestionId` int NOT NULL,
        `PollOptionId` int NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `ux_poll_answers_recipient_question` (`PollRecipientId`, `PollQuestionId`),
        KEY `idx_poll_answers_option` (`PollOptionId`)
    ) CHARACTER SET=utf8mb4;");
    }

    public static async Task EnsureWebsiteFormSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `WebsiteForms` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `Title` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Description` varchar(2000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SubmitButtonText` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SuccessMessage` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `IsActive` tinyint(1) NOT NULL DEFAULT 1,
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `idx_website_forms_agent` (`AgentUserId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `WebsiteFormFields` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `WebsiteFormId` int NOT NULL,
        `FieldType` varchar(50) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Label` varchar(300) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Placeholder` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `HelpText` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `IsRequired` tinyint(1) NOT NULL DEFAULT 0,
        `SortOrder` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `idx_website_form_fields_form` (`WebsiteFormId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `WebsiteFormFieldOptions` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `WebsiteFormFieldId` int NOT NULL,
        `Text` varchar(300) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SortOrder` int NOT NULL DEFAULT 0,
        PRIMARY KEY (`Id`),
        KEY `idx_website_form_field_options_field` (`WebsiteFormFieldId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `WebsiteFormSubmissionAnswers` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `WebsiteLeadId` int NOT NULL,
        `WebsiteFormId` int NOT NULL,
        `WebsiteFormFieldId` int NOT NULL,
        `FieldLabel` varchar(300) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `FieldType` varchar(50) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Value` varchar(4000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `SortOrder` int NOT NULL DEFAULT 0,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `idx_website_form_submission_answers_lead` (`WebsiteLeadId`),
        KEY `idx_website_form_submission_answers_form` (`WebsiteFormId`)
    ) CHARACTER SET=utf8mb4;");
    }

    // Self-managing: opens its own connection unless the caller already has one open (detected via
    // connection.State), so a bare call from anywhere - a brand-new Ensure*SchemaAsync method, a nested
    // helper, whatever - is always safe. This is deliberate: this exact "caller forgot to wrap the call
    // in OpenConnectionAsync/CloseConnectionAsync" mistake has taken production down three times
    // (2026-07-16, 2026-07-24, 2026-07-26 - see 09_TROUBLESHOOTING.md). A documented convention wasn't
    // enough; making the helper foolproof is.
    // 418 (2026-09-09): the never-decrementing counters behind invoice numbers. Mirrors the EF model.
    // 472 (2026-09-10): the client recycle bin. Mirrors the EF model.
    public static async Task EnsureClientRecycleBinSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ClientRecycleBinItems` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `OriginalClientId` int NOT NULL,
        `DisplayName` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `Email` varchar(320) CHARACTER SET utf8mb4 NOT NULL,
        `DeletedAt` datetime(6) NOT NULL,
        `PurgeAfter` datetime(6) NOT NULL,
        `PayloadJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        `BlobUrlsJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_ClientRecycleBinItems_AgentUserId` (`AgentUserId`),
        KEY `IX_ClientRecycleBinItems_PurgeAfter` (`PurgeAfter`)
    ) CHARACTER SET=utf8mb4;");
    }

    // 571: sites brought in from the Template Builder (WebsiteBuilderImport), and the content hash on
    // a media-library image that lets a package's unchanged image be linked instead of stored again.
    // Mirrors the EF model.
    public static async Task EnsureWebsiteBuilderImportSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `WebsiteBuilderImports` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `AgentWebsiteId` int NOT NULL,
        `Status` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `FileName` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `PackageSha256` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `TemplateName` varchar(60) CHARACTER SET utf8mb4 NOT NULL,
        `Theme` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `HandoverId` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `PageCount` int NOT NULL,
        `BlockCount` int NOT NULL,
        `NewImageCount` int NOT NULL,
        `NewImageBytes` bigint NOT NULL,
        `TemplateJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        `AssetMapJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        `SnapshotJson` longtext CHARACTER SET utf8mb4 NULL,
        `UploadedBy` varchar(100) CHARACTER SET utf8mb4 NOT NULL,
        `AppliedBy` varchar(100) CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `AppliedAt` datetime(6) NULL,
        `ClosedAt` datetime(6) NULL,
        `PreviewKey` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `PreviewKeyExpiresAt` datetime(6) NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_WebsiteBuilderImports_AgentUserId` (`AgentUserId`),
        KEY `IX_WebsiteBuilderImports_AgentWebsiteId` (`AgentWebsiteId`)
    ) CHARACTER SET=utf8mb4;");

        // 572: sites handed to the Template Builder (WebsiteBuilderHandover). Mirrors the EF model.
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `WebsiteBuilderHandovers` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `AgentWebsiteId` int NOT NULL,
        `HandoverId` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `IssuedAt` datetime(6) NOT NULL,
        `SessionExpiresAt` datetime(6) NOT NULL,
        `SessionTokenSha256` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `IssuedBy` varchar(100) CHARACTER SET utf8mb4 NOT NULL,
        `TemplateName` varchar(60) CHARACTER SET utf8mb4 NOT NULL,
        `PackageSha256` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `PageCount` int NOT NULL,
        `ImageCount` int NOT NULL,
        `AllowedBlockTypesJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        `ArticleIdsJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        `FormIdsJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        `PagesJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        `DeliveredJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        `NotesJson` longtext CHARACTER SET utf8mb4 NOT NULL,
        `LogoUrl` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `HostSectionsJson` longtext CHARACTER SET utf8mb4 NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_WebsiteBuilderHandovers_HandoverId` (`HandoverId`),
        KEY `IX_WebsiteBuilderHandovers_AgentUserId` (`AgentUserId`),
        KEY `IX_WebsiteBuilderHandovers_AgentWebsiteId` (`AgentWebsiteId`)
    ) CHARACTER SET=utf8mb4;");

        // 574: a table made on 2026-10-12, before the logo's address was recorded.
        await EnsureTableColumnAsync(db, "WebsiteBuilderHandovers", "LogoUrl",
            "ALTER TABLE `WebsiteBuilderHandovers` ADD COLUMN `LogoUrl` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        // 576: the sections that travel as locked boxes, as they were at the hand-over.
        await EnsureTableColumnAsync(db, "WebsiteBuilderHandovers", "HostSectionsJson",
            "ALTER TABLE `WebsiteBuilderHandovers` ADD COLUMN `HostSectionsJson` longtext CHARACTER SET utf8mb4 NULL");
        await EnsureTableColumnAsync(db, "WebsiteMediaAssets", "ContentSha256",
            "ALTER TABLE `WebsiteMediaAssets` ADD COLUMN `ContentSha256` varchar(64) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        // 578: what the picture shows (its alt text on the website).
        await EnsureTableColumnAsync(db, "WebsiteMediaAssets", "Description",
            "ALTER TABLE `WebsiteMediaAssets` ADD COLUMN `Description` varchar(300) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        // 585: a package the adviser sent from the builder (Beta), and not a SuperAdmin's upload.
        await EnsureTableColumnAsync(db, "WebsiteBuilderImports", "Source",
            "ALTER TABLE `WebsiteBuilderImports` ADD COLUMN `Source` varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");

        // 585: the builder for customers (Beta): the switch per adviser (AgentBuilderBeta), the passes
        // and sessions iPro gave the builder (WebsiteBuilderSession) and the erasures still owed to it
        // (BuilderTenantErasure). Mirrors the EF model.
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AgentBuilderBeta` (
        `AgentUserId` int NOT NULL,
        `Enabled` tinyint(1) NOT NULL,
        `AdviserPublishes` tinyint(1) NOT NULL,
        `Tenant` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `ChangedAt` datetime(6) NOT NULL,
        `ChangedBy` varchar(100) CHARACTER SET utf8mb4 NOT NULL,
        `LastOpenedAt` datetime(6) NULL,
        PRIMARY KEY (`AgentUserId`),
        UNIQUE KEY `IX_AgentBuilderBeta_Tenant` (`Tenant`)
    ) CHARACTER SET=utf8mb4;");
        // A table made on 2026-10-17 (the test bench), before the last visit was kept.
        await EnsureTableColumnAsync(db, "AgentBuilderBeta", "LastOpenedAt",
            "ALTER TABLE `AgentBuilderBeta` ADD COLUMN `LastOpenedAt` datetime(6) NULL");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `WebsiteBuilderSessions` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `AgentWebsiteId` int NOT NULL,
        `Kind` varchar(10) CHARACTER SET utf8mb4 NOT NULL,
        `TokenSha256` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `StartFresh` tinyint(1) NOT NULL,
        `HandoverId` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `ExpiresAt` datetime(6) NOT NULL,
        `UsedAt` datetime(6) NULL,
        `EndedAt` datetime(6) NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_WebsiteBuilderSessions_TokenSha256` (`TokenSha256`),
        KEY `IX_WebsiteBuilderSessions_AgentUserId` (`AgentUserId`),
        KEY `IX_WebsiteBuilderSessions_ExpiresAt` (`ExpiresAt`)
    ) CHARACTER SET=utf8mb4;");
        // iPro TODO 680 (audit G-1): the sign-in that opened the builder.
        await EnsureTableColumnAsync(db, "WebsiteBuilderSessions", "TeamMemberId",
            "ALTER TABLE `WebsiteBuilderSessions` ADD COLUMN `TeamMemberId` int NOT NULL DEFAULT 0");
        await EnsureTableColumnAsync(db, "WebsiteBuilderSessions", "PasswordStamp",
            "ALTER TABLE `WebsiteBuilderSessions` ADD COLUMN `PasswordStamp` varchar(64) CHARACTER SET utf8mb4 NULL");
        await EnsureTableColumnAsync(db, "WebsiteBuilderSessions", "TwoStepStamp",
            "ALTER TABLE `WebsiteBuilderSessions` ADD COLUMN `TwoStepStamp` varchar(64) CHARACTER SET utf8mb4 NULL");
        await EnsureTableColumnAsync(db, "WebsiteBuilderSessions", "PortalOrigin",
            "ALTER TABLE `WebsiteBuilderSessions` ADD COLUMN `PortalOrigin` varchar(200) CHARACTER SET utf8mb4 NULL");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `BuilderTenantErasures` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `Tenant` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `Attempts` int NOT NULL,
        `LastAttemptAt` datetime(6) NULL,
        `LastError` varchar(300) CHARACTER SET utf8mb4 NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_BuilderTenantErasures_Tenant` (`Tenant`)
    ) CHARACTER SET=utf8mb4;");
    }

    // 498: the morning follow-ups email's switch and day-claim (AgentFollowUpReminder). A table of its
    // own and NOT columns on AgentUsers -- the entity says why. Matches the EF model column for column.
    public static async Task EnsureFollowUpReminderSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AgentFollowUpReminders` (
        `AgentUserId` int NOT NULL,
        `IsEnabled` tinyint(1) NOT NULL DEFAULT 1,
        `LastDecidedOn` datetime(6) NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`AgentUserId`),
        CONSTRAINT `FK_AgentFollowUpReminders_AgentUsers_AgentUserId` FOREIGN KEY (`AgentUserId`) REFERENCES `AgentUsers` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");
    }

    // 661: Google review requests -- the professional's link and switch, and each request a client was
    // sent. Tables of their own and NOT columns on AgentUsers (AgentGoogleReviewSettings says why). Matches
    // the EF model column for column.
    public static async Task EnsureGoogleReviewSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AgentGoogleReviewSettings` (
        `AgentUserId` int NOT NULL,
        `ReviewUrl` varchar(500) CHARACTER SET utf8mb4 NULL,
        `AskEnabled` tinyint(1) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`AgentUserId`),
        CONSTRAINT `FK_AgentGoogleReviewSettings_AgentUsers_AgentUserId` FOREIGN KEY (`AgentUserId`) REFERENCES `AgentUsers` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ClientGoogleReviewRequests` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `ClientId` int NOT NULL,
        `SentAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_ClientGoogleReviewRequests_AgentUserId` (`AgentUserId`),
        KEY `IX_ClientGoogleReviewRequests_ClientId_SentAt` (`ClientId`, `SentAt`)
    ) CHARACTER SET=utf8mb4;");
    }

    // 678 (audit 2026-11-24 F-4): AI drafting per adviser and day (AiAdviserDailyUsage). Matches the EF model.
    public static async Task EnsureAiAdviserDailyUsageSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AiAdviserDailyUsages` (
        `AgentUserId` int NOT NULL,
        `Date` datetime(6) NOT NULL,
        `CallCount` int NOT NULL,
        `FailedCount` int NOT NULL DEFAULT 0,
        `InputTokens` bigint NOT NULL,
        `OutputTokens` bigint NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`AgentUserId`, `Date`)
    ) CHARACTER SET=utf8mb4;");

        // 683 (audit 2026-11-26, DAT-4): the failed drafts of an account's day (AiDraftAllowance.FailedAsync).
        await EnsureTableColumnAsync(db, "AiAdviserDailyUsages", "FailedCount", "ALTER TABLE `AiAdviserDailyUsages` ADD COLUMN `FailedCount` int NOT NULL DEFAULT 0");
    }

    // 683 (audit 2026-11-26, W01-03): the welcome email a sign-up is owed until its subscription starts
    // (PendingSignupWelcome). Matches the EF model. No foreign key: AgentDataEraser's map removes the row.
    public static async Task EnsurePendingSignupWelcomeSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PendingSignupWelcomes` (
        `AgentUserId` int NOT NULL,
        `QueuedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`AgentUserId`)
    ) CHARACTER SET=utf8mb4;");
    }

    // 683 (audit 2026-11-26, W12-04): a website that has a Resources page today had the section built, so it is
    // marked as built. Without this, an adviser who re-addressed the page before ever opening Website Pages
    // again would still get a second Resources. Runs at every start and changes nothing after the first.
    public static async Task EnsureResourcesProvisionedOnceAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE `AgentWebsites` SET `ResourcesProvisionedAt` = UTC_TIMESTAMP(6) WHERE `ResourcesProvisionedAt` IS NULL " +
            "AND EXISTS (SELECT 1 FROM `WebsitePages` p WHERE p.`AgentWebsiteId` = `AgentWebsites`.`Id` AND p.`Slug` = 'resources')");
    }

    // 683 (audit 2026-11-26, W01-02 and W03-01): emails of one kind per adviser's account (AdviserSendAllowance).
    // Matches the EF model. No foreign key, like the table above: AgentDataEraser's map removes the rows.
    public static async Task EnsureAdviserSendAllowanceSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AdviserSendAllowances` (
        `AgentUserId` int NOT NULL,
        `Purpose` varchar(40) CHARACTER SET utf8mb4 NOT NULL,
        `WindowStartedAt` datetime(6) NOT NULL,
        `SentInWindow` int NOT NULL,
        `LastSentAt` datetime(6) NULL,
        PRIMARY KEY (`AgentUserId`, `Purpose`)
    ) CHARACTER SET=utf8mb4;");
    }

    // 678 (audit 2026-11-24 D-4): website sign-ups wait for the person's own click (EmailSignupConfirmation).
    // Matches the EF model column for column. No foreign key, like ClientGoogleReviewRequests: a deleted contact's
    // rows are removed with the contact (ClientErasure) and an orphan only ever answers "this link no longer works".
    public static async Task EnsureEmailSignupConfirmationSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `EmailSignupConfirmations` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `ClientId` int NOT NULL,
        `Kind` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `TokenHash` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `SentToHash` varchar(64) CHARACTER SET utf8mb4 NULL,
        `SourceDomain` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `ExpiresAt` datetime(6) NOT NULL,
        `ConfirmedAt` datetime(6) NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_EmailSignupConfirmations_TokenHash` (`TokenHash`),
        KEY `IX_EmailSignupConfirmations_ClientId_Kind_CreatedAt` (`ClientId`, `Kind`, `CreatedAt`),
        KEY `IX_EmailSignupConfirmations_AgentUserId` (`AgentUserId`)
    ) CHARACTER SET=utf8mb4;");

        // 683 (audit 2026-11-26, EML-3): the address a confirmation was sent to (a hash; SignupConfirmations.AddressKey).
        await EnsureTableColumnAsync(db, "EmailSignupConfirmations", "SentToHash",
            "ALTER TABLE `EmailSignupConfirmations` ADD COLUMN `SentToHash` varchar(64) CHARACTER SET utf8mb4 NULL");
        // 683 (audit 2026-11-26, EML-8): the hourly count of an adviser's confirmations reads by adviser and time.
        await EnsureUniqueIndexAsync(db, "EmailSignupConfirmations", "IX_EmailSignupConfirmations_AgentUserId_CreatedAt",
            "ALTER TABLE `EmailSignupConfirmations` ADD INDEX `IX_EmailSignupConfirmations_AgentUserId_CreatedAt` (`AgentUserId`, `CreatedAt`)");
    }

    // 646: keep my own website (AgentOwnWebsite). A table of its own and NOT columns on AgentUsers or
    // AgentWebsites -- the entity says why. Matches the EF model column for column.
    public static async Task EnsureOwnWebsiteSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AgentOwnWebsites` (
        `AgentUserId` int NOT NULL,
        `WebsiteUrl` varchar(300) CHARACTER SET utf8mb4 NULL,
        `FormKey` varchar(32) CHARACTER SET utf8mb4 NOT NULL,
        `ChosenAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        `SetupFeeWaived` decimal(10,2) NULL,
        `SetupFeeOrderId` varchar(80) CHARACTER SET utf8mb4 NULL,
        `SetupFeeOrderTotal` decimal(10,2) NULL,
        PRIMARY KEY (`AgentUserId`),
        UNIQUE KEY `IX_AgentOwnWebsites_FormKey` (`FormKey`),
        CONSTRAINT `FK_AgentOwnWebsites_AgentUsers_AgentUserId` FOREIGN KEY (`AgentUserId`) REFERENCES `AgentUsers` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");
        // 678 (audit C-2): the setup fee left out at checkout, charged at the switch to an iPro website.
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "AgentOwnWebsites", "SetupFeeWaived", "ALTER TABLE `AgentOwnWebsites` ADD COLUMN `SetupFeeWaived` decimal(10,2) NULL");
            await EnsureTableColumnAsync(db, "AgentOwnWebsites", "SetupFeeOrderId", "ALTER TABLE `AgentOwnWebsites` ADD COLUMN `SetupFeeOrderId` varchar(80) CHARACTER SET utf8mb4 NULL");
            await EnsureTableColumnAsync(db, "AgentOwnWebsites", "SetupFeeOrderTotal", "ALTER TABLE `AgentOwnWebsites` ADD COLUMN `SetupFeeOrderTotal` decimal(10,2) NULL");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    // 508: the one billing period a promotion code works with (PromotionCodePeriodLimit). A table of its
    // own and NOT a column on PromotionCodes -- the entity says why. Matches the EF model column for column.
    public static async Task EnsurePromotionCodePeriodLimitSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PromotionCodePeriodLimits` (
        `PromotionCodeId` int NOT NULL,
        `Period` int NOT NULL,
        PRIMARY KEY (`PromotionCodeId`),
        CONSTRAINT `FK_PromotionCodePeriodLimits_PromotionCodes_PromotionCodeId` FOREIGN KEY (`PromotionCodeId`) REFERENCES `PromotionCodes` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");
    }

    // 512: visits to the platform's own public pages, and where a self-registered adviser came from
    // (PlatformPageView, PlatformSignupOrigin). Matches the EF model column for column.
    public static async Task EnsurePlatformVisitorSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PlatformPageViews` (
        `Id` bigint NOT NULL AUTO_INCREMENT,
        `Host` varchar(255) CHARACTER SET utf8mb4 NOT NULL,
        `Path` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `ReferrerHost` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Source` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Medium` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Campaign` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `VisitorHash` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_PlatformPageViews_CreatedAt` (`CreatedAt`),
        KEY `IX_PlatformPageViews_VisitorHash_CreatedAt` (`VisitorHash`,`CreatedAt`)
    ) CHARACTER SET=utf8mb4;");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PlatformSignupOrigins` (
        `AgentUserId` int NOT NULL,
        `Host` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Path` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `ReferrerHost` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Source` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Medium` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Campaign` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `FirstSeenAt` datetime(6) NULL,
        `RecordedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`AgentUserId`),
        KEY `IX_PlatformSignupOrigins_RecordedAt` (`RecordedAt`),
        CONSTRAINT `FK_PlatformSignupOrigins_AgentUsers_AgentUserId` FOREIGN KEY (`AgentUserId`) REFERENCES `AgentUsers` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");
    }

    // 514: the supplier as invoices show it (BillingCompanyProfile), one row edited in SuperAdmin ->
    // Company Details. Matches the EF model column for column.
    public static async Task EnsureBillingCompanyProfileSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `BillingCompanyProfiles` (
        `Id` int NOT NULL,
        `Name` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `AddressLine1` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `AddressLine2` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `City` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Province` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `PostalCode` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Country` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `TaxRegistrationNumber` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Email` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Website` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");
    }

    // 532: Refer a Friend -- the program's settings (one row), one code per adviser, the ledger, and the PayPal
    // plans a friend's gift needs. The ledger has no foreign keys on purpose (IPRODbContext says why). Match the
    // EF model column for column.
    public static async Task EnsureReferralSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ReferralProgramSettings` (
        `Id` int NOT NULL,
        `Enabled` tinyint(1) NOT NULL DEFAULT 0,
        `FriendGiftAmount` decimal(10,2) NOT NULL DEFAULT 50.00,
        `ReferrerRewardAmount` decimal(10,2) NOT NULL DEFAULT 50.00,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ReferralCodes` (
        `AgentUserId` int NOT NULL,
        `Code` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `IsPaused` tinyint(1) NOT NULL DEFAULT 0,
        `PausedAt` datetime(6) NULL,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`AgentUserId`),
        UNIQUE KEY `IX_ReferralCodes_Code` (`Code`),
        CONSTRAINT `FK_ReferralCodes_AgentUsers_AgentUserId` FOREIGN KEY (`AgentUserId`) REFERENCES `AgentUsers` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `Referrals` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `FriendAgentUserId` int NOT NULL,
        `Code` varchar(20) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `FriendName` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `FriendBusiness` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `FriendEmail` varchar(255) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `GiftAmount` decimal(10,2) NOT NULL DEFAULT 0.00,
        `RewardAmount` decimal(10,2) NOT NULL DEFAULT 0.00,
        `Stage` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `SignedUpAt` datetime(6) NOT NULL,
        `GiftBillingId` int NULL,
        `GiftSetupDiscount` decimal(10,2) NOT NULL DEFAULT 0.00,
        `GiftCycle1Discount` decimal(10,2) NOT NULL DEFAULT 0.00,
        `GiftCycle2Discount` decimal(10,2) NOT NULL DEFAULT 0.00,
        `JoinedAt` datetime(6) NULL,
        `FriendPeriod` int NULL,
        `ExpectedEarnAt` datetime(6) NULL,
        `JoinedEmailSentAt` datetime(6) NULL,
        `PayerCheckedAt` datetime(6) NULL,
        `EarnedAt` datetime(6) NULL,
        `RewardNet` decimal(10,2) NOT NULL DEFAULT 0.00,
        `RewardTax` decimal(10,2) NOT NULL DEFAULT 0.00,
        `RewardGross` decimal(10,2) NOT NULL DEFAULT 0.00,
        `RewardTaxRate` decimal(9,5) NOT NULL DEFAULT 0.00000,
        `RewardTaxRegion` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `RefundPlan` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `RefundWindowEndsAt` datetime(6) NULL,
        `RefundTransactionId` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `PaidAt` datetime(6) NULL,
        `PaidEmailSentAt` datetime(6) NULL,
        `CreditNoteNumber` varchar(30) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `ClosedAt` datetime(6) NULL,
        `ClosedReason` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `VoidedBy` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Attention` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_Referrals_AgentUserId` (`AgentUserId`),
        UNIQUE KEY `IX_Referrals_FriendAgentUserId` (`FriendAgentUserId`),
        KEY `IX_Referrals_Stage` (`Stage`)
    ) CHARACTER SET=utf8mb4;");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ReferralPayPalPlans` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `BillingRuleId` int NOT NULL,
        `Period` int NOT NULL,
        `Cycle1Price` decimal(10,2) NOT NULL,
        `Cycle2Price` decimal(10,2) NULL,
        `RegularPrice` decimal(10,2) NOT NULL,
        `PayPalPlanId` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_ReferralPayPalPlans_Shape` (`BillingRuleId`, `Period`, `Cycle1Price`, `Cycle2Price`, `RegularPrice`)
    ) CHARACTER SET=utf8mb4;");
    }

    // 523 (slice 3): the adviser's invoice-reminder schedule (ClientInvoiceReminderSettings) and the
    // stages sent per invoice (ClientInvoiceReminderSends). Tables of their own and NOT columns on
    // AgentUsers or ClientInvoices -- the entities say why. Match the EF model column for column.
    public static async Task EnsureClientInvoiceReminderSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ClientInvoiceReminderSettings` (
        `AgentUserId` int NOT NULL,
        `BeforeDueEnabled` tinyint(1) NOT NULL DEFAULT 0,
        `BeforeDueDays` int NOT NULL DEFAULT 3,
        `OnDueEnabled` tinyint(1) NOT NULL DEFAULT 0,
        `OverdueFirstEnabled` tinyint(1) NOT NULL DEFAULT 1,
        `Overdue7Enabled` tinyint(1) NOT NULL DEFAULT 1,
        `Overdue14Enabled` tinyint(1) NOT NULL DEFAULT 1,
        `Overdue30Enabled` tinyint(1) NOT NULL DEFAULT 1,
        `BeforeDueMessage` varchar(1000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `OnDueMessage` varchar(1000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `OverdueMessage` varchar(1000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`AgentUserId`),
        CONSTRAINT `FK_ClientInvoiceReminderSettings_AgentUsers_AgentUserId` FOREIGN KEY (`AgentUserId`) REFERENCES `AgentUsers` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ClientInvoiceReminderSends` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ClientInvoiceId` int NOT NULL,
        `AgentUserId` int NOT NULL,
        `Stage` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `SentAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_ClientInvoiceReminderSends_ClientInvoiceId_Stage` (`ClientInvoiceId`, `Stage`),
        CONSTRAINT `FK_ClientInvoiceReminderSends_ClientInvoices_ClientInvoiceId` FOREIGN KEY (`ClientInvoiceId`) REFERENCES `ClientInvoices` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");
    }

    // 527: the adviser's payment processors (AgentPaymentConnections) and the payments they report on
    // invoices (ClientInvoicePayments). Tables of their own -- the entities say why. Match the EF model
    // column for column.
    public static async Task EnsurePaymentConnectionSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AgentPaymentConnections` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `Provider` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `ExternalAccountId` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `DisplayName` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `IsLive` tinyint(1) NOT NULL DEFAULT 0,
        `IsActive` tinyint(1) NOT NULL DEFAULT 1,
        `EncryptedTokens` varchar(4000) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `ConnectedAt` datetime(6) NOT NULL,
        `DisconnectedAt` datetime(6) NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_AgentPaymentConnections_AgentUserId_Provider` (`AgentUserId`, `Provider`),
        CONSTRAINT `FK_AgentPaymentConnections_AgentUsers_AgentUserId` FOREIGN KEY (`AgentUserId`) REFERENCES `AgentUsers` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ClientInvoicePayments` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ClientInvoiceId` int NOT NULL,
        `AgentUserId` int NOT NULL,
        `Provider` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `ProviderEventId` varchar(100) CHARACTER SET utf8mb4 NOT NULL,
        `ProviderPaymentId` varchar(100) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Amount` decimal(18,2) NOT NULL,
        `Currency` varchar(10) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'CAD',
        `Fee` decimal(18,2) NULL,
        `ReceivedAt` datetime(6) NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_ClientInvoicePayments_Provider_ProviderEventId` (`Provider`, `ProviderEventId`),
        KEY `IX_ClientInvoicePayments_ClientInvoiceId` (`ClientInvoiceId`),
        CONSTRAINT `FK_ClientInvoicePayments_ClientInvoices_ClientInvoiceId` FOREIGN KEY (`ClientInvoiceId`) REFERENCES `ClientInvoices` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");
        // 527 (2026-09-28): the payment methods the adviser entered by link or code.
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `AgentPaymentMethods` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `Method` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `Value` varchar(500) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `Note` varchar(200) CHARACTER SET utf8mb4 NOT NULL DEFAULT '',
        `CreatedAt` datetime(6) NOT NULL,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_AgentPaymentMethods_AgentUserId_Method` (`AgentUserId`, `Method`),
        CONSTRAINT `FK_AgentPaymentMethods_AgentUsers_AgentUserId` FOREIGN KEY (`AgentUserId`) REFERENCES `AgentUsers` (`Id`) ON DELETE CASCADE
    ) CHARACTER SET=utf8mb4;");
    }

    public static async Task EnsureNumberSequenceSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `NumberSequences` (
        `Key` varchar(120) CHARACTER SET utf8mb4 NOT NULL,
        `LastValue` bigint NOT NULL DEFAULT 0,
        `UpdatedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`Key`)
    ) CHARACTER SET=utf8mb4;");
    }

    // 583 (2026-10-16): the sign-in lock -- wrong passwords in a row, the end of a lock, and when the lock
    // email last went out -- on each table people sign in with (SignInLockout), and the count for names
    // that are no account. AdminUsers gets its two columns in IPRO.Admin's EnsureAdminUserSchemaAsync,
    // where that table is created.
    // 599 (2026-10-24): SuperAdmin's Deactivate became a suspension with a yearly data review.
    public static async Task EnsureAccountSuspensionSchemaAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "AgentUsers", "SuspendedAt", "ALTER TABLE `AgentUsers` ADD COLUMN `SuspendedAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "AgentUsers", "DataReviewDueAt", "ALTER TABLE `AgentUsers` ADD COLUMN `DataReviewDueAt` datetime(6) NULL");
            await EnsureTableColumnAsync(db, "AgentUsers", "DataReviewNoticeSentAt", "ALTER TABLE `AgentUsers` ADD COLUMN `DataReviewNoticeSentAt` datetime(6) NULL");
            // 683 (audit 2026-11-26, L01-06; TODO 702 item 6): SuperAdmin's "AI off" switch for one account (AgentUser.AiDisabled).
            await EnsureTableColumnAsync(db, "AgentUsers", "AiDisabled", "ALTER TABLE `AgentUsers` ADD COLUMN `AiDisabled` tinyint(1) NOT NULL DEFAULT 0");
            // Decision 36 (2026-12-06): when the account was first seen with more active team members than its package's seats (TeamSeats).
            await EnsureTableColumnAsync(db, "AgentUsers", "TeamOverLimitSince", "ALTER TABLE `AgentUsers` ADD COLUMN `TeamOverLimitSince` datetime(6) NULL");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureSignInLockoutSchemaAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            foreach (var table in new[] { "AgentUsers", "TeamMembers", "Clients" })
            {
                await EnsureTableColumnAsync(db, table, "FailedSignInCount", $"ALTER TABLE `{table}` ADD COLUMN `FailedSignInCount` int NOT NULL DEFAULT 0");
                await EnsureTableColumnAsync(db, table, "SignInLockedUntil", $"ALTER TABLE `{table}` ADD COLUMN `SignInLockedUntil` datetime(6) NULL");
                await EnsureTableColumnAsync(db, table, "SignInLockNoticeAt", $"ALTER TABLE `{table}` ADD COLUMN `SignInLockNoticeAt` datetime(6) NULL");
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `SignInNameLocks` (
        `NameKey` varchar(80) CHARACTER SET utf8mb4 NOT NULL,
        `FailedSignInCount` int NOT NULL DEFAULT 0,
        `SignInLockedUntil` datetime(6) NULL,
        `LastFailedAt` datetime(6) NOT NULL,
        PRIMARY KEY (`NameKey`),
        KEY `IX_SignInNameLocks_LastFailedAt` (`LastFailedAt`)
    ) CHARACTER SET=utf8mb4;");
    }

    // 593 (2026-10-20): two-step sign-in (TwoStepStore). New tables only, but every portal sign-in and every
    // signed-in portal request reads them (AgentCookieRevalidator), so the portal app does not start
    // without them (Program.cs: TwoStepSignInTablesExistAsync after a failed step): a missing table would
    // otherwise answer every adviser with an error page while the deploy check saw a healthy app.
    public static async Task EnsureTwoStepSignInSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `TwoStepSignIns` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `TeamMemberId` int NOT NULL DEFAULT 0,
        `Method` varchar(10) CHARACTER SET utf8mb4 NOT NULL,
        `ProtectedSecret` varchar(1000) CHARACTER SET utf8mb4 NULL,
        `Stamp` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `EnabledAt` datetime(6) NOT NULL,
        `LastUsedStep` bigint NOT NULL DEFAULT 0,
        `FailedCodeCount` int NOT NULL DEFAULT 0,
        `CodeLockedUntil` datetime(6) NULL,
        `WrongCodes` int NOT NULL DEFAULT 0,
        `CodeLockNoticeAt` datetime(6) NULL,
        `EmailCodeHash` varchar(128) CHARACTER SET utf8mb4 NULL,
        `EmailCodeExpiresAt` datetime(6) NULL,
        `EmailCodeSentAt` datetime(6) NULL,
        `EmailCodesSent` int NOT NULL DEFAULT 0,
        `EmailCodesSince` datetime(6) NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_TwoStepSignIns_AgentUserId_TeamMemberId` (`AgentUserId`, `TeamMemberId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `TwoStepRecoveryCodes` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `TeamMemberId` int NOT NULL DEFAULT 0,
        `CodeHash` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `UsedAt` datetime(6) NULL,
        PRIMARY KEY (`Id`),
        KEY `IX_TwoStepRecoveryCodes_AgentUserId_TeamMemberId` (`AgentUserId`, `TeamMemberId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `TwoStepSetupCodes` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `TeamMemberId` int NOT NULL DEFAULT 0,
        `CodeHash` varchar(128) CHARACTER SET utf8mb4 NULL,
        `ExpiresAt` datetime(6) NULL,
        `SentAt` datetime(6) NULL,
        `SentCount` int NOT NULL DEFAULT 0,
        `SentSince` datetime(6) NULL,
        `WrongCount` int NOT NULL DEFAULT 0,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_TwoStepSetupCodes_AgentUserId_TeamMemberId` (`AgentUserId`, `TeamMemberId`)
    ) CHARACTER SET=utf8mb4;");

        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `TwoStepRequirements` (
        `AgentUserId` int NOT NULL,
        `RequiredAt` datetime(6) NOT NULL,
        `RequiredBy` varchar(200) CHARACTER SET utf8mb4 NOT NULL,
        PRIMARY KEY (`AgentUserId`)
    ) CHARACTER SET=utf8mb4;");
    }

    // 804 (2026-12-26): sessions that were signed out (EndedSessions). Every signed-in portal request reads it
    // (the two cookie revalidators), so the portal does not start without it, as for the two-step tables.
    public static async Task EnsureEndedSessionsSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `EndedSessions` (
        `SessionKey` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `EndsAt` datetime(6) NOT NULL,
        PRIMARY KEY (`SessionKey`),
        KEY `IX_EndedSessions_EndsAt` (`EndsAt`)
    ) CHARACTER SET=utf8mb4;");
    }

    public static async Task<bool> EndedSessionsTableExistsAsync(IPRODbContext db)
    {
        var found = await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS `Value` FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND LOWER(TABLE_NAME) = 'endedsessions'").ToListAsync();
        return found.Single() == 1;
    }

    public static async Task<bool> TwoStepSignInTablesExistAsync(IPRODbContext db)
    {
        // Names compared case-blind: the local Windows MySQL lower-cases them, Azure keeps the case.
        var found = await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS `Value` FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() " +
            "AND LOWER(TABLE_NAME) IN ('twostepsignins', 'twosteprecoverycodes', 'twostepsetupcodes', 'twosteprequirements')").ToListAsync();
        return found.Single() == 4;
    }

    // 450 (2026-09-02): anonymous website votes are PollRecipients with Source = Website.
    // 623 and 624: what outlives a closed account's Google connection, and a deleted contact's opt-out.
    // Both match the EF model column for column.
    public static async Task EnsureRevocationAndOptOutSchemaAsync(IPRODbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `GoogleRevocations` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `EncryptedRefreshToken` longtext CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `Attempts` int NOT NULL,
        `LastAttemptAt` datetime(6) NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");
        // 683 (audit 2026-11-26, D01-02): a deleted adviser's Stripe account, owed a disconnect (StripeDeauthorization).
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `StripeDeauthorizations` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `ExternalAccountId` varchar(100) CHARACTER SET utf8mb4 NOT NULL,
        `CreatedAt` datetime(6) NOT NULL,
        `Attempts` int NOT NULL,
        `LastAttemptAt` datetime(6) NULL,
        PRIMARY KEY (`Id`)
    ) CHARACTER SET=utf8mb4;");
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `ContactEmailSuppressions` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `AgentUserId` int NOT NULL,
        `EmailHash` varchar(64) CHARACTER SET utf8mb4 NOT NULL,
        `OptedOutAt` datetime(6) NOT NULL,
        `Source` varchar(100) CHARACTER SET utf8mb4 NOT NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_ContactEmailSuppressions_AgentUserId_EmailHash` (`AgentUserId`, `EmailHash`)
    ) CHARACTER SET=utf8mb4;");
        // Decision 44 (2026-12-06), 683 (B01-25): refunds, chargebacks and disputes PayPal reported (PayPalSaleReversal).
        await db.Database.ExecuteSqlRawAsync(@"
    CREATE TABLE IF NOT EXISTS `PayPalSaleReversals` (
        `Id` int NOT NULL AUTO_INCREMENT,
        `Kind` varchar(20) CHARACTER SET utf8mb4 NOT NULL,
        `PayPalReference` varchar(100) CHARACTER SET utf8mb4 NOT NULL,
        `PayPalSaleId` varchar(100) CHARACTER SET utf8mb4 NOT NULL,
        `AgentUserId` int NULL,
        `BillingId` int NULL,
        `InvoiceId` int NULL,
        `Amount` decimal(10,2) NOT NULL,
        `Currency` varchar(3) CHARACTER SET utf8mb4 NOT NULL,
        `OccurredAt` datetime(6) NOT NULL,
        `ReviewedAt` datetime(6) NULL,
        `ReviewedBy` varchar(100) CHARACTER SET utf8mb4 NOT NULL,
        `FundsReturnedAt` datetime(6) NULL,
        PRIMARY KEY (`Id`),
        UNIQUE KEY `IX_PayPalSaleReversals_Kind_PayPalReference` (`Kind`, `PayPalReference`),
        KEY `IX_PayPalSaleReversals_OccurredAt` (`OccurredAt`)
    ) CHARACTER SET=utf8mb4;");
        // Review fix (batch 23): a table made before FundsReturnedAt existed (a local copy) gets the column too.
        await EnsureTableColumnAsync(db, "PayPalSaleReversals", "FundsReturnedAt",
            "ALTER TABLE `PayPalSaleReversals` ADD COLUMN `FundsReturnedAt` datetime(6) NULL");
    }

    public static async Task EnsurePollWebsiteVoteSchemaAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await EnsureTableColumnAsync(db, "PollRecipients", "Source", "ALTER TABLE `PollRecipients` ADD COLUMN `Source` int NOT NULL DEFAULT 0");
            // 685 part B (2026-11-28): a poll's share link (PollSurvey.ShareCode), found by its code.
            await EnsureTableColumnAsync(db, "PollSurveys", "ShareCode", "ALTER TABLE `PollSurveys` ADD COLUMN `ShareCode` varchar(32) CHARACTER SET utf8mb4 NULL");
            await EnsureUniqueIndexAsync(db, "PollSurveys", "IX_PollSurveys_ShareCode",
                "ALTER TABLE `PollSurveys` ADD INDEX `IX_PollSurveys_ShareCode` (`ShareCode`)");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureTableColumnAsync(IPRODbContext db, string tableName, string columnName, string alterSql)
    {
        var ownsConnection = db.Database.GetDbConnection().State != System.Data.ConnectionState.Open;
        if (ownsConnection) await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = @"
    SELECT COUNT(1)
    FROM INFORMATION_SCHEMA.COLUMNS
    WHERE TABLE_SCHEMA = DATABASE()
      AND TABLE_NAME = @tableName
      AND COLUMN_NAME = @columnName";

            var tableParameter = command.CreateParameter();
            tableParameter.ParameterName = "@tableName";
            tableParameter.Value = tableName;
            command.Parameters.Add(tableParameter);

            var parameter = command.CreateParameter();
            parameter.ParameterName = "@columnName";
            parameter.Value = columnName;
            command.Parameters.Add(parameter);

            var exists = Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
            if (!exists)
            {
                try
                {
                    await db.Database.ExecuteSqlRawAsync(alterSql);
                }
                catch (MySqlConnector.MySqlException ex)
                    when (ex.ErrorCode == MySqlConnector.MySqlErrorCode.NoSuchTable)
                {
                    // The TABLE doesn't exist, not just the column. INFORMATION_SCHEMA.COLUMNS returns 0
                    // for a missing table exactly as it does for a missing column, so the check above
                    // cannot tell the two apart and we only find out when the ALTER raises 1146.
                    //
                    // Until 2026-08-15 this escaped and killed startup, which meant NO app could boot
                    // against an empty database -- the documented disaster-recovery path was unreachable,
                    // and FinancialLedgerSchemaGuard's own "a fresh database gets its FKs recreated by
                    // MigrateAsync and immediately stripped here" comment described a sequence that could
                    // never actually run.
                    //
                    // Continuing is right: either a later repair function creates the table (they are
                    // ordered by dependency, not alphabetically), or MigrateAsync does. Loud on stderr
                    // rather than silent, because the other way to reach this line is a typo'd table name
                    // in a repair function, and that must not pass unnoticed.
                    Console.Error.WriteLine(
                        $"[SchemaRepair] Skipped adding column '{columnName}': table '{tableName}' does not exist yet. " +
                        "Expected on a fresh database; on an established one it means the table name is wrong.");
                }
                catch (MySqlConnector.MySqlException ex)
                    when (ex.ErrorCode == MySqlConnector.MySqlErrorCode.DuplicateFieldName)
                {
                    // The column appeared between our INFORMATION_SCHEMA check and this ALTER.
                    //
                    // This is check-then-act across two processes: ipro-prod-web and ipro-prod-admin
                    // deploy from the SAME push, start within seconds of each other, and run identical
                    // schema repair against the SAME database. Both can see the column missing; the one
                    // that ALTERs second gets MySQL 1060.
                    //
                    // Unhandled, that exception escapes Main and Linux exits the process via SIGABRT --
                    // the same signature that took both apps down on 2026-07-29, and the reason
                    // SeedGuard exists. SeedGuard covered the DML seeders; this is the DDL half that
                    // was left uncovered.
                    //
                    // Swallowing is correct rather than merely convenient: the desired end state is
                    // "column exists", and it does. Catching only 1060 keeps a typo'd ALTER or a
                    // missing privilege loud.
                }
            }
        }
        finally
        {
            if (ownsConnection) await db.Database.CloseConnectionAsync();
        }
    }

    // Self-managing for the same reason as EnsureTableColumnAsync above.
    // 683 (audit 2026-11-26, D03-07): tables that are read BY ADVISER (a list page, a public page, the hourly billing
    // job) and had no index that starts with the adviser, so each such read went through every adviser's rows. Small
    // today; it grows with every adviser (Articles: a set of starter articles each) and with time (OperateLogs is
    // append-only and asked "was this notice sent?" per adviser every hour). Named as EF names them, so a database
    // EF created already has those it knows of. Indexes only: no foreign key can be shown safe on rows that are
    // already there, and Invoices must never get one (its rows outlive the adviser).
    public static readonly string[] AdviserIndexedTables = { "Articles", "ClientCategories", "OperateLogs", "ECards", "ELetters", "SupportTickets", "AgentDocuments", "SocialPostDrafts", "TestimonialSubmissions", "RecurringInvoiceSchedules", "ClientInvoiceEmails", "Invoices", "GoogleCalendarConnections", "PromotionCodeRedemptions", "TrialInviteCodeRedemptions" };

    private static async Task<bool> AdviserTableExistsAsync(IPRODbContext db, string table)
    {
        var ownsConnection = db.Database.GetDbConnection().State != System.Data.ConnectionState.Open;
        if (ownsConnection) await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT COUNT(1) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @tableName";
            var name = command.CreateParameter();
            name.ParameterName = "@tableName";
            name.Value = table;
            command.Parameters.Add(name);
            return Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
        }
        finally
        {
            if (ownsConnection) await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task EnsureAdviserIndexesAsync(IPRODbContext db)
    {
        foreach (var table in AdviserIndexedTables)
        {
            // A table a later step has not made yet (a brand-new database): the call at the end of the e-letter
            // step, which runs after them all, adds its index.
            if (!await AdviserTableExistsAsync(db, table)) continue;
            await EnsureUniqueIndexAsync(db, table, $"IX_{table}_AgentUserId",
                $"ALTER TABLE `{table}` ADD INDEX `IX_{table}_AgentUserId` (`AgentUserId`)");
        }
        // The model has declared this one since the table was made; nothing ever created it.
        await EnsureUniqueIndexAsync(db, "AgentDomains", "IX_AgentDomains_AgentUserId_IsPrimary",
            "ALTER TABLE `AgentDomains` ADD INDEX `IX_AgentDomains_AgentUserId_IsPrimary` (`AgentUserId`, `IsPrimary`)");
        // 683 (audit 2026-11-26, W07-09): every public request finds its website by host in these two columns too.
        await EnsureUniqueIndexAsync(db, "AgentDomains", "IX_AgentDomains_RootDomain",
            "ALTER TABLE `AgentDomains` ADD INDEX `IX_AgentDomains_RootDomain` (`RootDomain`)");
        await EnsureUniqueIndexAsync(db, "AgentDomains", "IX_AgentDomains_WwwDomain",
            "ALTER TABLE `AgentDomains` ADD INDEX `IX_AgentDomains_WwwDomain` (`WwwDomain`)");
    }

    public static async Task EnsureAgentWebsitePerAdviserAsync(IPRODbContext db)
    {
        var ownsConnection = db.Database.GetDbConnection().State != System.Data.ConnectionState.Open;
        if (ownsConnection) await db.Database.OpenConnectionAsync();
        try
        {
            if (!await AdviserTableExistsAsync(db, "AgentWebsites")) return;
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                command.CommandText =
                    "SELECT COUNT(*) FROM (SELECT `AgentUserId` FROM `AgentWebsites` GROUP BY `AgentUserId` HAVING COUNT(*) > 1) d";
                var advisers = Convert.ToInt32(await command.ExecuteScalarAsync());
                if (advisers > 0)
                {
                    Console.Error.WriteLine(
                        $"[SCHEMA] UNIQUE INDEX UX_AgentWebsites_AgentUserId NOT CREATED: {advisers} adviser(s) have more than " +
                        "one website. The app runs without the one-site guarantee until they are resolved by hand.");
                    return;
                }
            }
            await EnsureUniqueIndexAsync(db, "AgentWebsites", "UX_AgentWebsites_AgentUserId",
                "ALTER TABLE `AgentWebsites` ADD UNIQUE INDEX `UX_AgentWebsites_AgentUserId` (`AgentUserId`)");
        }
        finally
        {
            if (ownsConnection) await db.Database.CloseConnectionAsync();
        }
    }

    // 683 (audit 2026-11-26), TODO 698: columns rows are found by with no index in production. Deleting a client
    // (ClientDataEraser, inside the recycle bin's transaction) deleted its card, letter, poll, invoice-email and
    // recurring-invoice rows by ClientId, and a client's or adviser's drip sends by enrolment, each by reading and
    // locking the whole table; SuperAdmin's code pages counted redemptions the same way. Named as EF names them
    // (the first six are the model's foreign-key indexes; the last two IPRODbContext declares), so a database EF made
    // already has them and this only looks. Indexes only, as in EnsureAdviserIndexesAsync.
    public static readonly (string Table, string Column)[] ClientIndexedColumns =
    {
        ("ECardRecipients", "ClientId"),
        ("ELetterRecipients", "ClientId"),
        ("RecurringInvoiceSchedules", "ClientId"),
        ("DripCampaignStepSends", "DripCampaignEnrollmentId"),
        ("PromotionCodeRedemptions", "PromotionCodeId"),
        ("TrialInviteCodeRedemptions", "TrialInviteCodeId"),
        ("PollRecipients", "ClientId"),
        ("ClientInvoiceEmails", "ClientId"),
    };

    public static async Task EnsureClientIndexesAsync(IPRODbContext db)
    {
        foreach (var (table, column) in ClientIndexedColumns)
        {
            // Called at the end of the e-letter step, after every one of these tables is made; the guard is for a
            // database that is missing one all the same.
            if (!await AdviserTableExistsAsync(db, table)) continue;
            await EnsureUniqueIndexAsync(db, table, $"IX_{table}_{column}",
                $"ALTER TABLE `{table}` ADD INDEX `IX_{table}_{column}` (`{column}`)");
        }
    }

    public static async Task EnsureUniqueIndexAsync(IPRODbContext db, string tableName, string indexName, string alterSql,
        StartupGuard.IndexBuildBudget? indexBuildBudget = null)
    {
        var ownsConnection = db.Database.GetDbConnection().State != System.Data.ConnectionState.Open;
        if (ownsConnection) await db.Database.OpenConnectionAsync();
        try
        {
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                command.CommandText = @"
    SELECT COUNT(1)
    FROM INFORMATION_SCHEMA.STATISTICS
    WHERE TABLE_SCHEMA = DATABASE()
      AND TABLE_NAME = @tableName
      AND INDEX_NAME = @indexName";

                var tableParameter = command.CreateParameter();
                tableParameter.ParameterName = "@tableName";
                tableParameter.Value = tableName;
                command.Parameters.Add(tableParameter);

                var indexParameter = command.CreateParameter();
                indexParameter.ParameterName = "@indexName";
                indexParameter.Value = indexName;
                command.Parameters.Add(indexParameter);

                var exists = Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
                if (exists) return;
            }

            try
            {
                // 683 (audit 2026-11-26, D02-13; TODO 737 (9)): an index build scans the table; it gets StartupGuard's
                // longer limit, not the 15 seconds meant for a step waiting behind a lock. All the builds of one
                // start share one allowance of two minutes; when it is used up, a build has its 15 seconds again.
                await StartupGuard.WithIndexBuildTimeoutAsync(db, () => db.Database.ExecuteSqlRawAsync(alterSql),
                    indexBuildBudget ?? StartupGuard.StartupIndexBuilds);
            }
            catch (MySqlConnector.MySqlException ex)
                when (ex.ErrorCode == MySqlConnector.MySqlErrorCode.NoSuchTable)
            {
                // Same fresh-database case as EnsureTableColumnAsync: the table isn't there yet, so
                // INFORMATION_SCHEMA.STATISTICS reported no index and the ALTER raised 1146. Skip and
                // continue -- a later repair function or MigrateAsync creates the table, and the next
                // boot adds the index. Loud, because a typo'd table name lands here too.
                Console.Error.WriteLine(
                    $"[SchemaRepair] Skipped creating index '{indexName}': table '{tableName}' does not exist yet. " +
                    "Expected on a fresh database; on an established one it means the table name is wrong.");
            }
            catch (MySqlConnector.MySqlException ex)
                when (ex.ErrorCode == MySqlConnector.MySqlErrorCode.BlobKeyWithoutLength)
            {
                // 683 (D03-05): 1170, the column is a TEXT type in this database (an older database made it so),
                // and a plain index cannot be put on one. The app starts without the index, and says so.
                Console.Error.WriteLine(
                    $"[SCHEMA] INDEX {indexName} ON {tableName} NOT CREATED: the column is a text type here. MySQL said: {ex.Message}");
            }
            catch (MySqlConnector.MySqlException ex)
                when (ex.ErrorCode == MySqlConnector.MySqlErrorCode.DuplicateKeyEntry ||
                      ex.ErrorCode == MySqlConnector.MySqlErrorCode.DuplicateKeyName)
            {
                // DuplicateKeyName (1061): the other app created this same index between our
                // INFORMATION_SCHEMA check and this ALTER -- the index exists, the invariant holds.
                //
                // DuplicateKeyEntry (1062) is NOT benign: pre-existing duplicate rows blocked index
                // creation, so the app is running WITHOUT the uniqueness guarantee. It still boots --
                // crashing both apps over a data-quality problem is the worse outage (2026-07-29) --
                // but it must never again be silent (independent review H-8): it screams to stderr on
                // every boot until the duplicates are cleaned up and a restart creates the index.
                //
                // Any other error (typo'd SQL, missing privilege) still surfaces loudly.
                if (ex.ErrorCode == MySqlConnector.MySqlErrorCode.DuplicateKeyEntry)
                {
                    Console.Error.WriteLine(
                        $"[SCHEMA] UNIQUE INDEX {indexName} ON {tableName} NOT CREATED: existing rows already " +
                        $"violate it. The app is running WITHOUT this uniqueness guarantee. Clean up the " +
                        $"duplicate rows and restart. MySQL said: {ex.Message}");
                }
            }
        }
        finally
        {
            if (ownsConnection) await db.Database.CloseConnectionAsync();
        }
    }

    // 683 (audit 2026-11-26, D03-15; batch 28): four tables from the first migration that no code reads or writes
    // any more (their entity classes and DbSets went in the same change). Production's were counted empty on
    // 2026-12-07. A table is dropped ONLY when it holds no row: one that does is left alone and named in the log,
    // because its rows are then no longer in AgentDataEraser's map and somebody has to look. None of the four has a
    // foreign key in either direction. Runs at every start; after the first it finds nothing and does nothing. An
    // older release runs without the tables (nothing queries them, the eraser skips a table that is not there,
    // and the migration that made them is recorded, so it does not make them again).
    public static readonly string[] UnusedTables = { "Schedulers", "Coupons", "CalendarEvents", "Testimonials" };

    public static async Task DropUnusedEmptyTablesAsync(IPRODbContext db)
    {
        foreach (var table in UnusedTables)
        {
            try
            {
                if (!await AdviserTableExistsAsync(db, table)) continue;
                if (await TableHasARowAsync(db, table))
                {
                    Console.Error.WriteLine($"[SchemaRepair] D03-15: the unused table {table} holds rows and was NOT dropped. Look at them; no code reads it and deleting an adviser no longer clears it.");
                    continue;
                }
                var drop = "DROP TABLE IF EXISTS `" + table + "`";   // a name from the list above, never input
                await db.Database.ExecuteSqlRawAsync(drop);
            }
            catch (MySqlConnector.MySqlException ex) when (ex.ErrorCode == MySqlConnector.MySqlErrorCode.NoSuchTable)
            {
                // The other app dropped it between the look and here: done, go on to the next table.
            }
        }
    }

    private static async Task<bool> TableHasARowAsync(IPRODbContext db, string table)
    {
        var ownsConnection = db.Database.GetDbConnection().State != System.Data.ConnectionState.Open;
        if (ownsConnection) await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"SELECT 1 FROM `{table}` LIMIT 1";
            return await command.ExecuteScalarAsync() != null;
        }
        finally
        {
            if (ownsConnection) await db.Database.CloseConnectionAsync();
        }
    }

}
