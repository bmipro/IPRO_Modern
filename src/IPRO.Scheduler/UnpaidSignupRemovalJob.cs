using System.Globalization;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// TODO 689 (2026-12-01, the owner's decision no. 24): a sign-up that never pays is removed automatically after
// RemoveAfterDays days. Someone registers, picks a plan and stops before paying: an account with a user name and no
// subscription, which stayed for ever. Once a day this job removes such accounts through AgentDataEraser (the same
// erasure SuperAdmin's Delete runs; the financial rows are kept, as there), and writes each removal to the audit log.
//
// It deletes accounts with nobody looking, so the guards matter more than the reach. An account is removed ONLY
// when every one of these holds, and on any doubt it is skipped with a warning and left for a person:
//   - it was made by self sign-up without a trial invitation and its welcome email is still owed
//     (PendingSignupWelcomes: written once, at sign-up, and taken when the subscription has started);
//   - the owed welcome AND the account are older than RemoveAfterDays days, and nobody signed in to it in that time;
//   - it was created on or after NeverBefore (accounts from before 2026-11-30 are never touched: they have no owed
//     welcome, so the first test already leaves them out; the date is checked as well);
//   - it is active and was not suspended in SuperAdmin;
//   - no trial, no subscription that is active and no checkout still under way, no time paid through, no change of
//     subscription other than a first checkout that was not finished, no refund on record;
//   - no paid invoice, and no invoice that carries a payment reference from PayPal;
//   - an unpaid invoice from a checkout nobody finished does NOT keep the account (the owner, 2026-12-01: see
//     AbandonedCheckoutCountsAsNeverPaid): its billing row was voided, failed or expired without ever running;
//   - no promotion or trial redemption, no referral of its own, no website setup-fee payment under way;
//   - no client, no custom domain, no payment connection, no uploaded file: nothing that shows it was used.
// At most MaxPerRun accounts a run. A failed erasure stops the run and is written to the audit log and the error
// log; the eraser locks an account out before its transaction, so the job puts the account back as it was: it is
// whole, its owner can still sign in and pay, and the next run tries it again.
public class UnpaidSignupRemovalJob
{
    public const int RemoveAfterDays = 30;
    public const int MaxPerRun = 20;
    public const int MaxExaminedPerRun = 200;

    // Accounts created before this moment are never removed (2026-11-30, midnight Eastern, in UTC).
    public static readonly DateTime NeverBefore = new(2026, 11, 30, 5, 0, 0, DateTimeKind.Utc);

    // The decision says "no invoice". Sign-up starts the PayPal checkout at once, and starting a checkout writes an
    // UNPAID invoice (and a pending subscription row) before the person has approved anything; a checkout that is
    // not finished is voided after 48 hours and its unpaid invoice stays. So the ordinary registrant who stops at
    // PayPal HAS an invoice on record, never paid, and read to the letter the job would leave nearly everyone.
    // The owner was asked, and said on 2026-12-01: "yes, cover the abandoned PayPal checkout". So (true) an account
    // whose only billing rows are first checkouts that never ran and were never paid counts as never having paid, and
    // is removed; every other guard holds. False is the reading to the letter (only a sign-up whose checkout never
    // started is removed), kept so the difference stays tested.
    public static readonly bool AbandonedCheckoutCountsAsNeverPaid = true;

    public const string AuditUser = "system (unpaid sign-ups)";

    private readonly IPRODbContext _db;
    private readonly ILogger<UnpaidSignupRemovalJob> _logger;

    public UnpaidSignupRemovalJob(IPRODbContext db, ILogger<UnpaidSignupRemovalJob> logger)
    {
        _db = db; _logger = logger;
    }

    // The switch above, as this run reads it (a test sets it to try both readings).
    internal bool CountAbandonedCheckout { get; init; } = AbandonedCheckoutCountsAsNeverPaid;

    // Returns how many accounts were removed.
    [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
    [Hangfire.AutomaticRetry(Attempts = 0)]
    public Task<int> RunAsync() => RunAsync(DateTime.UtcNow);

    public async Task<int> RunAsync(DateTime nowUtc)
    {
        var cutoff = nowUtc.AddDays(-RemoveAfterDays);
        var owed = _db.PendingSignupWelcomes.AsNoTracking().Where(w => w.QueuedAt <= cutoff);
        // Read to the letter, an account with any invoice is not this job's to look at: it is counted, said once in
        // the run's own line, and does not take a place among the accounts examined.
        var withInvoice = 0;
        if (!CountAbandonedCheckout)
        {
            withInvoice = await owed.CountAsync(w => _db.Invoices.Any(i => i.AgentUserId == w.AgentUserId));
            owed = owed.Where(w => !_db.Invoices.Any(i => i.AgentUserId == w.AgentUserId));
        }
        var candidates = await owed
            .OrderBy(w => w.QueuedAt).ThenBy(w => w.AgentUserId)
            .Select(w => w.AgentUserId)
            .Take(MaxExaminedPerRun)
            .ToListAsync();
        if (withInvoice > 0)
        {
            _logger.LogWarning("Unpaid sign-ups: {Count} sign-up(s) older than {Days} days have an invoice on record (an unpaid one from a checkout that was not finished counts) and were left alone: UnpaidSignupRemovalJob.AbandonedCheckoutCountsAsNeverPaid is off.",
                withInvoice, RemoveAfterDays);
        }

        var removed = 0;
        var skipped = 0;
        foreach (var agentId in candidates)
        {
            if (removed >= MaxPerRun) break;

            string? doubt;
            try
            {
                _db.ChangeTracker.Clear();
                doubt = await WhyNotAsync(agentId, cutoff);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unpaid sign-ups: account {AgentId} could not be looked at, so it was left alone.", agentId);
                skipped++;
                continue;
            }
            if (doubt != null)
            {
                _logger.LogWarning("Unpaid sign-ups: account {AgentId} was NOT removed: {Reason}. Look at it under Agents in SuperAdmin.", agentId, doubt);
                skipped++;
                continue;
            }

            if (!await RemoveAsync(agentId)) break;   // an erasure that failed stops the run
            removed++;
        }

        if (removed > 0 || skipped > 0)
        {
            _logger.LogWarning("Unpaid sign-ups: {Removed} account(s) removed after {Days} days without a payment, {Skipped} left alone, of {Examined} looked at.",
                removed, RemoveAfterDays, skipped, candidates.Count);
        }
        if (removed == 0 && skipped >= MaxExaminedPerRun)
        {
            // The oldest accounts are looked at first; when every one of them is left alone, newer ones are never reached.
            _logger.LogError("Unpaid sign-ups: all {Examined} of the oldest sign-ups were left alone, so newer ones were not looked at. Settle the oldest by hand under Agents in SuperAdmin.", candidates.Count);
        }
        return removed;
    }

    // Null when the account may be removed; otherwise the doubt, in words for the log.
    private async Task<string?> WhyNotAsync(int agentId, DateTime cutoff)
    {
        var agent = await _db.AgentUsers.AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => new { a.CreatedAt, a.IsActive, a.SuspendedAt, a.TrialEndsAt, a.LastLoginAt })
            .FirstOrDefaultAsync();
        if (agent == null) return "its owed welcome is on record but the account is not";
        if (agent.CreatedAt < NeverBefore) return "it was created before 2026-11-30";
        if (agent.CreatedAt > cutoff) return $"the account is not yet {RemoveAfterDays} days old";
        if (!agent.IsActive || agent.SuspendedAt != null) return "it is deactivated or suspended";
        if (agent.TrialEndsAt != null) return "it has or had a trial";
        if (agent.LastLoginAt != null && agent.LastLoginAt > cutoff) return $"someone signed in to it in the last {RemoveAfterDays} days";

        if (await _db.TrialInviteCodeRedemptions.AsNoTracking().AnyAsync(r => r.AgentUserId == agentId)) return "it used a trial invitation";
        if (await _db.PromotionCodeRedemptions.AsNoTracking().AnyAsync(r => r.AgentUserId == agentId)) return "it redeemed a promotion code (a subscription started)";

        var billings = await _db.Billings.AsNoTracking()
            .Where(b => b.AgentUserId == agentId)
            .Select(b => new { b.Id, b.Status, b.PaidThroughAt, b.PayPalSubscriptionId })
            .ToListAsync();
        // Active: a subscription. Pending: a checkout still under way, and after 48 hours that is one the sweep would
        // not void (PayPal said it was approved or active, or could not be asked): never this job's to delete.
        if (billings.Any(b => b.Status == BillingStatus.Active || b.Status == BillingStatus.Pending))
            return "it has a subscription or a checkout that is active or under way";
        // What is left is Cancelled, Failed or Expired. Expired is PayPal's word for a checkout nobody approved in
        // time (a Pending row its EXPIRED notice ended) and also for a real subscription that ran out, and the row
        // does not keep its history. What tells them apart is recorded beside it, and each of the checks below must
        // hold for EVERY billing row, whatever its status: a subscription that ever started had its Subscribe change
        // applied (ActivateSubscriptionBillingAsync does that for every start), one that ended through PayPal or
        // the adviser has a Cancel change and usually a paid-through date (ApplyCancellationOutcomeAsync), and one
        // that was ever paid has a paid invoice or a payment reference on an invoice. A row with none of these never
        // ran and was never paid. A row the checks cannot speak for (no change behind it) keeps the account.
        if (billings.Any(b => b.PaidThroughAt != null)) return "it has a subscription that was paid through a date";

        var changes = await _db.SubscriptionChanges.AsNoTracking()
            .Where(c => c.AgentUserId == agentId)
            .Select(c => new { c.BillingId, c.ChangeType, c.Status, c.AppliedAt, c.RefundStatus, c.RefundGrossAmount })
            .ToListAsync();
        if (changes.Any(c => c.ChangeType != SubscriptionChangeType.Subscribe || c.Status != SubscriptionChangeStatus.Cancelled || c.AppliedAt != null))
            return "it has a change of subscription that is not a first checkout left unfinished";
        if (changes.Any(c => c.RefundStatus != RefundStatus.None || c.RefundGrossAmount != 0m)) return "it has a refund on record";
        if (billings.Any(b => !changes.Any(c => c.BillingId == b.Id))) return "it has a billing row with no checkout behind it";

        var invoices = await _db.Invoices.AsNoTracking()
            .Where(i => i.AgentUserId == agentId)
            .Select(i => new { i.BillingId, i.IsPaid, i.PayPalTransactionId })
            .ToListAsync();
        if (invoices.Any(i => i.IsPaid)) return "it has a paid invoice";
        foreach (var invoice in invoices)
        {
            var billing = billings.FirstOrDefault(b => b.Id == invoice.BillingId);
            if (billing == null) return "it has an invoice whose billing row is not its own";
            var reference = (invoice.PayPalTransactionId ?? string.Empty).Trim();
            if (reference.Length > 0 && !string.Equals(reference, (billing.PayPalSubscriptionId ?? string.Empty).Trim(), StringComparison.Ordinal))
                return "it has an invoice that carries a payment reference from PayPal";
        }
        if (!CountAbandonedCheckout && (invoices.Count > 0 || billings.Count > 0 || changes.Count > 0))
            return "it has an invoice or a checkout on record, unpaid (UnpaidSignupRemovalJob.AbandonedCheckoutCountsAsNeverPaid is off)";

        if (await _db.Referrals.AsNoTracking().AnyAsync(r => r.AgentUserId == agentId)) return "it has referred someone (Refer a Friend)";
        if (await _db.SupportTickets.AsNoTracking().AnyAsync(t => t.AgentUserId == agentId)) return "it has written to support";
        if (await _db.AgentOwnWebsites.AsNoTracking().AnyAsync(w => w.AgentUserId == agentId && w.SetupFeeOrderId != null && w.SetupFeeOrderId != ""))
            return "it has a website setup-fee payment under way";
        if (await _db.Clients.AsNoTracking().AnyAsync(c => c.AgentUserId == agentId)) return "it has clients";
        if (await _db.AgentDomains.AsNoTracking().AnyAsync(d => d.AgentUserId == agentId)) return "it has a custom domain";
        if (await _db.AgentPaymentConnections.AsNoTracking().AnyAsync(c => c.AgentUserId == agentId)) return "it has a payment connection";

        // The eraser's own list of what would go. A never-used sign-up has uploaded nothing (its starter pictures are
        // the shared library's and are never deleted), so a file here means the account was used.
        var plan = await AgentDataEraser.PreviewAsync(_db, agentId);
        if (plan.Blobs.Count > 0) return $"it has {plan.Blobs.Count} uploaded file(s)";

        // Still owed, read last: the welcome is taken the moment a subscription has started.
        if (!await _db.PendingSignupWelcomes.AsNoTracking().AnyAsync(w => w.AgentUserId == agentId && w.QueuedAt <= cutoff))
            return "its welcome is no longer owed (a subscription started while it was being looked at)";
        return null;
    }

    // False when the erasure did not go through: the run stops.
    private async Task<bool> RemoveAsync(int agentId)
    {
        var who = await _db.AgentUsers.AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => new { a.UserName, a.CreatedAt, a.IsActive })
            .FirstOrDefaultAsync();
        if (who == null) return true;
        var created = who.CreatedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        _db.ChangeTracker.Clear();

        AgentErasureReport report;
        try
        {
            report = await AgentDataEraser.EraseAsync(_db, agentId, eraseFinancialRecords: false);
        }
        catch (Exception ex)
        {
            var left = await PutBackAsItWasAsync(agentId, who.IsActive);
            _logger.LogError(ex, "Unpaid sign-ups: the erasure of account {AgentId} ({UserName}) FAILED: {Left}. The run stops here.",
                agentId, who.UserName, left);
            await AuditAsync("UnpaidSignupRemovalFailed",
                $"Sign-up '{who.UserName}' (id {agentId}, created {created}) was NOT removed: the automatic erasure failed ({ex.Message}): {left}. Look into it.");
            return false;
        }

        if (report.RetentionViolated)
        {
            var left = await PutBackAsItWasAsync(agentId, who.IsActive);
            _logger.LogError("Unpaid sign-ups: RETENTION VIOLATION removing account {AgentId} ({UserName}): {Shortfall} retained financial row(s) would have been lost, so the erasure was rolled back: {Left}. The run stops here.",
                agentId, who.UserName, report.RetentionShortfallRows, left);
            await AuditAsync("UnpaidSignupRemovalFailed",
                $"Sign-up '{who.UserName}' (id {agentId}, created {created}) was NOT removed: {report.RetentionShortfallRows} retained financial row(s) would have been destroyed, so the erasure was rolled back: {left}. Look into it.");
            return false;
        }

        // Nothing here deletes a file: an account with files is never chosen. Should the eraser name one all the same,
        // it is left in storage and written where it will be found.
        var leftFiles = report.Blobs.Concat(report.BlobsNotChecked).ToList();
        if (leftFiles.Count > 0)
        {
            _logger.LogWarning("Unpaid sign-ups: account {AgentId} was removed, and {Count} file(s) it named were LEFT in storage: {Files}",
                agentId, leftFiles.Count, string.Join(" ", leftFiles));
        }

        _logger.LogWarning("Unpaid sign-ups: account {AgentId} ({UserName}), created {Created}, was removed after {Days} days without a payment: {Rows} rows across {Tables} tables.",
            agentId, who.UserName, created, RemoveAfterDays, report.TotalRows, report.TableCount);
        await AuditAsync("UnpaidSignupRemoved",
            $"Sign-up '{who.UserName}' (id {agentId}, created {created}) removed automatically: no payment in {RemoveAfterDays} days (no subscription, no trial, no paid invoice). " +
            $"{report.TotalRows} rows across {report.TableCount} tables; financial rows retained: {report.RetainedRows}." +
            (leftFiles.Count > 0 ? $" {leftFiles.Count} file(s) left in storage, listed in the log." : string.Empty));
        return true;
    }

    // TODO 689 (2026-12-01, the review of this job): AgentDataEraser locks an account out (IsActive = 0) BEFORE its
    // transaction, so that a half-finished manual delete can never leave a working sign-in. When the erasure then
    // fails, the rows come back and the lock-out stays. For SuperAdmin's Delete a person is looking and presses
    // Activate. Here nobody is: the account stayed deactivated for good, every later run passed it by as
    // "deactivated", and its owner, coming back to pay, could not sign in. So after a failed erasure the job puts the
    // one column back (the row still there, and only if this run found it active), with one statement on that
    // account. Answers what state the account is left in, in words for the log and the audit entry.
    private async Task<string> PutBackAsItWasAsync(int agentId, bool wasActive)
    {
        try
        {
            _db.ChangeTracker.Clear();
            if (wasActive)
            {
                await _db.Database.ExecuteSqlRawAsync("UPDATE `AgentUsers` SET `IsActive` = 1 WHERE `Id` = {0} AND `IsActive` = 0", agentId);
            }
            var active = await _db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId).Select(a => (bool?)a.IsActive).FirstOrDefaultAsync();
            return active switch
            {
                null => "the account's row is no longer there, so the erasure may have gone through all the same",
                true => "nothing was deleted, and the account is active again, as it was",
                false => "nothing was deleted; the account is deactivated (Activate in SuperAdmin restores it)"
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unpaid sign-ups: account {AgentId} could not be put back as it was after its erasure failed; it may be left deactivated (Activate in SuperAdmin restores it).", agentId);
            return "the account could not be looked at afterwards and may be left deactivated (Activate in SuperAdmin restores it)";
        }
    }

    // The audit log's own columns: AdminUsername 100, Action 80, Details 500. Never fails the run: what could not
    // be written there is in the error log.
    private async Task AuditAsync(string action, string details)
    {
        try
        {
            _db.ChangeTracker.Clear();
            _db.AdminAuditLogEntries.Add(new AdminAuditLogEntry
            {
                AdminUserId = 0,
                AdminUsername = AuditUser,
                Action = action,
                Details = details.Length > 500 ? details[..497] + "..." : details,
                CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unpaid sign-ups: the audit log entry could not be written ({Action}): {Details}", action, details);
            _db.ChangeTracker.Clear();
        }
    }
}
