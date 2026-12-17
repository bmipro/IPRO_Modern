using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace IPRO.DataAccess;

// Complete removal of one client's data, driven by a declarative table map -- the same design as
// AgentDataEraser, one level down, and for the same reason (auditor 5, F6, 2026-08-15):
//
// ClientService.DeleteAsync used to load the Client with no Includes and call Remove. EF's cascade
// only covers entities it has LOADED, and only 7 of the 19 client-linked tables have database FKs,
// so the other 12 kept their rows. Worst consequences: PortalDocuments rows orphaned WITH their
// files stranded in blob storage forever (client PII), ClientLifeEvents orphans that could kill the
// reminder job for every agent, and RecurringInvoiceSchedules that failed the invoicing job daily.
//
// The delete dialog says "Delete <name> permanently?" -- that is the product promise this class
// implements. That includes the client's invoices: unlike the IPRO-level ledger (retained on agent
// deletion, owner decision 2026-08-12), deleting a client is the AGENT's own informed choice about
// their own books, made against an explicit "permanently".
//
// Tables whose schema design is ON DELETE SET NULL (newsletter sends/recipients, website leads) are
// UNLINKED here rather than deleted -- they are the agent's aggregate history, and the schema
// already chose "keep the row, drop the person". Polls follow the same rule by explicit UPDATE,
// because their tables have no FK to do it. Running the UPDATE even where a SET NULL FK exists is
// deliberate: it is idempotent, and it keeps the behaviour if the constraint is ever dropped --
// which this codebase now does on purpose (FinancialLedgerSchemaGuard).
//
// ADDING A NEW CLIENT-LINKED TABLE? Add it to DeleteMap or UnlinkMap.
// tests/IPRO.IntegrationTests/ClientDataEraserCoverageTests fails the build if you don't.
public static class ClientDataEraser
{
    // Children first. Ordering matters only for readability today, but stays correct if FKs appear.
    private static readonly (string Table, string Where)[] DeleteMap =
    {
        // -- The agent's invoicing OF this client --
        ("ClientInvoiceEmails",         "ClientId = @clientId"), // 452: the invoice email log goes with the client
        ("ClientInvoiceLineItems",      "ClientInvoiceId IN (SELECT Id FROM ClientInvoices WHERE ClientId = @clientId)"),
        // 683 (audit 2026-11-26, D01-11): an invoice's card payments and the reminders already sent for it have no
        // ClientId. They went with the invoice by the database's own cascade, so the recycle bin (which copies what
        // this map names) never held them: a restored client came back with paid invoices that had no payment record,
        // and a reminder already sent was owed again. Named here, the bin copies them and a restore brings them back.
        ("ClientInvoicePayments",       "ClientInvoiceId IN (SELECT Id FROM ClientInvoices WHERE ClientId = @clientId)"),
        ("ClientInvoiceReminderSends",  "ClientInvoiceId IN (SELECT Id FROM ClientInvoices WHERE ClientId = @clientId)"),
        ("ClientInvoices",              "ClientId = @clientId"),
        ("RecurringInvoiceLineItems",   "RecurringInvoiceScheduleId IN (SELECT Id FROM RecurringInvoiceSchedules WHERE ClientId = @clientId)"),
        ("RecurringInvoiceSchedules",   "ClientId = @clientId"),

        // -- Drip campaigns --
        ("DripCampaignStepSends",       "DripCampaignEnrollmentId IN (SELECT Id FROM DripCampaignEnrollments WHERE ClientId = @clientId)"),
        ("DripCampaignEnrollments",     "ClientId = @clientId"),

        // -- CRM records --
        ("ClientComments",              "ClientId = @clientId"),
        ("Bookings",                    "ClientId = @clientId"),   // 658: before its calendar entry, so the recycle bin puts the entry back first
        ("ClientFollowUps",             "ClientId = @clientId"),
        ("ClientLifeEvents",            "ClientId = @clientId"),
        ("ClientClientCategory",        "ClientsId = @clientId"),

        // -- Client portal --
        ("PortalMessages",              "ClientId = @clientId"),
        ("PortalDocuments",             "ClientId = @clientId"),
        // 660: after the files that answer an item, so the recycle bin puts request, item and file back in that order.
        ("ClientDocumentRequestItems",  "ClientDocumentRequestId IN (SELECT Id FROM ClientDocumentRequests WHERE ClientId = @clientId)"),
        ("ClientDocumentRequests",      "ClientId = @clientId"),
        ("PortalAppointmentRequests",   "ClientId = @clientId"),

        // -- Scheduled/queued mail addressed to this person --
        ("DidYouKnowEmailQueueItems",   "ClientId = @clientId"),
        ("ECardRecipients",             "ClientId = @clientId"),
        ("ELetterRecipients",           "ClientId = @clientId"),

        // -- Their authored content --
        ("TestimonialSubmissions",      "ClientId = @clientId"),
        // 661: when this client was asked for a Google review.
        ("ClientGoogleReviewRequests",  "ClientId = @clientId"),
        // 678 (audit D-4): their website sign-ups waiting for, or confirmed by, their click.
        ("EmailSignupConfirmations",    "ClientId = @clientId"),
    };

    // Keep the row, drop the person. These are aggregate send-history/lead records whose value is
    // the AGENT's history, not the client's data. Newsletter tables and WebsiteLeads have SET NULL
    // FKs that already do this at the database level; Poll tables have no FK, so without the
    // explicit UPDATE their ids would dangle -- the exact state that made PollDispatcher silently
    // send to nobody (F7). PollAnswers survive via PollRecipients: deleting recipients would
    // destroy the agent's survey results.
    private static readonly (string Table, string Column)[] UnlinkMap =
    {
        ("NewsLetterSends",       "ClientId"),
        ("NewsLetterRecipients",  "ClientId"),
        ("WebsiteLeads",          "ClientId"),
        ("PollSends",             "ClientId"),
        ("PollRecipients",        "ClientId"),
    };

    // 678 (audit 2026-11-24 F-2): "keep the row, drop the person" dropped only the link. The rows kept the person:
    // a newsletter or poll recipient row holds their email and name, and a website lead their name, email, phone,
    // message and form answers. Forgetting them is what "permanently" promises. It runs when the recycle bin's
    // 30 days are over (ClientRecycleBinPurgeJob; until then a restore brings everything back), or at once for an
    // erasure that has no bin (EraseAsync with forgetHistory). A poll's send names nobody but by the link, and a poll's
    // answers name only an option: with the recipient forgotten, the adviser keeps their totals and nobody is in
    // them. Only rows still unlinked are touched: one a restore re-linked is left.
    //
    // 683 (audit 2026-11-26, DAT-2): a NEWSLETTER's send does name them. Sent to one client, its audience label is
    // that client's "First Last" (or their email), shown on the newsletter's send history and on Email Activity; the
    // recipient row read "Deleted contact" while the send beside it still read "Jane Roe". The label becomes the
    // one the code already uses when the client cannot be found.
    public const string ForgottenName = "Deleted contact";
    public const string ForgottenAudience = "Individual client";
    private static readonly string[] ForgetTables = { "NewsLetterRecipients", "PollRecipients", "WebsiteLeads", "NewsLetterSends" };
    public static IReadOnlyList<string> ForgetTablesList => ForgetTables;

    public static async Task<int> ForgetAsync(IPRODbContext db, IReadOnlyDictionary<string, List<long>> unlinkedIds, CancellationToken ct = default)
    {
        var changed = 0;
        foreach (var (table, allIds) in unlinkedIds)
        {
            if (allIds.Count == 0 || !ForgetTables.Contains(table, StringComparer.OrdinalIgnoreCase)) continue;
            if (!await TableExistsAsync(db, table, ct)) continue;
            foreach (var chunk in allIds.Distinct().Chunk(500))
            {
                // Numbers only, written by this code: nothing from a request reaches the text.
                var idList = string.Join(",", chunk.Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
#pragma warning disable EF1002
                if (table.Equals("WebsiteLeads", StringComparison.OrdinalIgnoreCase))
                {
                    if (await TableExistsAsync(db, "WebsiteFormSubmissionAnswers", ct))
                    {
                        await db.Database.ExecuteSqlRawAsync(
                            $"DELETE a FROM `WebsiteFormSubmissionAnswers` a JOIN `WebsiteLeads` l ON l.`Id` = a.`WebsiteLeadId` WHERE l.`ClientId` IS NULL AND l.`Id` IN ({idList})", ct);
                    }
                    changed += await db.Database.ExecuteSqlRawAsync(
                        $"DELETE FROM `WebsiteLeads` WHERE `ClientId` IS NULL AND `Id` IN ({idList})", ct);
                }
                else if (table.Equals("NewsLetterSends", StringComparison.OrdinalIgnoreCase))
                {
                    // A send has no Email or RecipientName: its own statement, before the general one below.
                    changed += await db.Database.ExecuteSqlRawAsync(
                        $"UPDATE `NewsLetterSends` SET `AudienceLabel` = '{ForgottenAudience}' WHERE `ClientId` IS NULL AND `Id` IN ({idList})", ct);
                }
                else
                {
                    // Unique per row, so an index on (NewsLetterId, Email) never sees two forgotten rows collide.
                    changed += await db.Database.ExecuteSqlRawAsync(
                        $"UPDATE `{table}` SET `Email` = CONCAT('deleted-', `Id`, '@deleted.invalid'), `RecipientName` = '{ForgottenName}' WHERE `ClientId` IS NULL AND `Id` IN ({idList})", ct);
                }
#pragma warning restore EF1002
            }
        }
        return changed;
    }

    // Files to remove from blob storage. Collected BEFORE deletion -- afterwards nothing is left to
    // read the URLs from. No shared-asset check needed here: portal documents are always private
    // per-client uploads, never library artwork.
    private static readonly (string Table, string Column, string Where)[] BlobSources =
    {
        ("PortalDocuments", "BlobUrl", "ClientId = @clientId"),
    };

    // Exposed solely for ClientDataEraserCoverageTests, which compares this against every table in
    // the live schema carrying a ClientId column.
    public static IReadOnlyList<string> CoveredTables { get; } =
        DeleteMap.Select(m => m.Table)
            .Concat(UnlinkMap.Select(m => m.Table))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // 472: the recycle bin snapshots exactly what this class removes and re-links what it unlinks.
    public static IReadOnlyList<(string Table, string Where)> DeleteTables => DeleteMap;
    public static IReadOnlyList<(string Table, string Column)> UnlinkTables => UnlinkMap;

    public sealed record ClientErasureLine(string Table, int Rows);

    public sealed record ClientErasureReport(
        int ClientId,
        IReadOnlyList<ClientErasureLine> Deleted,
        IReadOnlyList<ClientErasureLine> Unlinked,
        IReadOnlyList<string> BlobUrls);

    // Deletes everything in the maps AND the Clients row itself, in that order, so no window exists
    // where the client is gone but their rows still resolve.
    //
    // 683 (audit 2026-11-26, D01-20): all of it or none of it, and only the named adviser's client. This ran as
    // some thirty separate statements, safe only because the recycle bin wrapped it in its own transaction; a
    // caller without one left a client half erased when a statement failed. It now opens a transaction when the
    // caller has none (and joins the caller's when there is one). When agentUserId is given, the first statement
    // looks for that adviser's client by that id and locks it; if it is not there, nothing is erased.
    public static async Task<ClientErasureReport> EraseAsync(IPRODbContext db, int clientId, CancellationToken ct = default, bool forgetHistory = false, int? agentUserId = null)
    {
        await using var ownTransaction = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(ct) : null;
        if (agentUserId != null && !await IsClientOfAsync(db, clientId, agentUserId.Value, ct))
        {
            return new ClientErasureReport(clientId, Array.Empty<ClientErasureLine>(), Array.Empty<ClientErasureLine>(), Array.Empty<string>());
        }

        var deleted = new List<ClientErasureLine>();
        var unlinked = new List<ClientErasureLine>();

        // 678 (audit F-2): an erasure with no recycle bin forgets the history rows at once (ForgetAsync).
        var toForget = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        if (forgetHistory)
        {
            foreach (var table in ForgetTables)
            {
                if (!await TableExistsAsync(db, table, ct)) continue;
                toForget[table] = (await StringsAsync(db, $"SELECT CAST(`Id` AS CHAR) FROM `{table}` WHERE `ClientId` = @clientId", clientId, ct))
                    .Select(long.Parse).ToList();
            }
        }

        var blobs = new List<string>();
        foreach (var (table, column, where) in BlobSources)
        {
            if (!await TableExistsAsync(db, table, ct)) continue;
            blobs.AddRange(await StringsAsync(db,
                $"SELECT `{column}` FROM `{table}` WHERE ({where}) AND `{column}` IS NOT NULL AND `{column}` <> ''",
                clientId, ct));
        }

        // EF1002 suppressed for the same reason as AgentDataEraser: table/where are compile-time
        // constants from the maps above; the one runtime value goes through a real parameter.
        foreach (var (table, where) in DeleteMap)
        {
            if (!await TableExistsAsync(db, table, ct)) continue;
#pragma warning disable EF1002
            var rows = await db.Database.ExecuteSqlRawAsync(
                $"DELETE FROM `{table}` WHERE {where.Replace("@clientId", "{0}")}",
                new object[] { clientId }, ct);
#pragma warning restore EF1002
            if (rows > 0) deleted.Add(new ClientErasureLine(table, rows));
        }

        foreach (var (table, column) in UnlinkMap)
        {
            if (!await TableExistsAsync(db, table, ct)) continue;
#pragma warning disable EF1002
            var rows = await db.Database.ExecuteSqlRawAsync(
                $"UPDATE `{table}` SET `{column}` = NULL WHERE `{column}` = {{0}}",
                new object[] { clientId }, ct);
#pragma warning restore EF1002
            if (rows > 0) unlinked.Add(new ClientErasureLine(table, rows));
        }

#pragma warning disable EF1002
        var clientRows = await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM `Clients` WHERE Id = {0}", new object[] { clientId }, ct);
#pragma warning restore EF1002
        if (clientRows > 0) deleted.Add(new ClientErasureLine("Clients", clientRows));
        if (forgetHistory) await ForgetAsync(db, toForget, ct);

        if (ownTransaction != null) await ownTransaction.CommitAsync(ct);
        return new ClientErasureReport(clientId, deleted, unlinked, blobs.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    // 683 (D01-20): is this client this adviser's? The row is locked, so it stays theirs until the erasure ends.
    private static async Task<bool> IsClientOfAsync(IPRODbContext db, int clientId, int agentUserId, CancellationToken ct)
    {
        // A number written by this code: nothing from a request reaches the text.
        var adviser = agentUserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var found = await StringsAsync(db,
            $"SELECT CAST(`Id` AS CHAR) FROM `Clients` WHERE `Id` = @clientId AND `AgentUserId` = {adviser} FOR UPDATE", clientId, ct);
        return found.Count > 0;
    }

    private static async Task<bool> TableExistsAsync(IPRODbContext db, string table, CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText =
            "SELECT COUNT(1) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @table";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@table";
        parameter.Value = table;
        command.Parameters.Add(parameter);

        await db.Database.OpenConnectionAsync(ct);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) > 0;
    }

    private static async Task<List<string>> StringsAsync(IPRODbContext db, string sql, int clientId, CancellationToken ct)
    {
        var values = new List<string>();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = sql.Replace("@clientId", "@p0");
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@p0";
        parameter.Value = clientId;
        command.Parameters.Add(parameter);

        await db.Database.OpenConnectionAsync(ct);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0)) values.Add(reader.GetString(0));
        }
        return values;
    }
}
