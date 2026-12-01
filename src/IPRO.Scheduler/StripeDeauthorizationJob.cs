using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// 683 (audit 2026-11-26, D01-02; the owner's decision of 2026-12-01): deleting an adviser also disconnects iPro at
// Stripe. The eraser writes each active Stripe connection's account id down (StripeDeauthorization) before the
// connection's row goes; this job, in the web app (which has the Stripe keys), asks Stripe to disconnect and deletes
// the row once Stripe confirms. As Google's access is withdrawn (GoogleCalendarSyncJob.RevokeClosedAccountsAsync).
//
// The limits of the decision, kept here:
//   - only iPro's access ends; the adviser's own Stripe account is not touched;
//   - the disconnect is SKIPPED while another adviser still has an active connection to the same Stripe account
//     (two advisers can connect one account): one disconnect at Stripe ends iPro's access for both, and the other
//     adviser's card payments would stop. The request is then dropped: when that adviser disconnects or is deleted,
//     their own disconnect ends the access;
//   - with no Stripe keys on this app nothing is asked and nothing is dropped: the requests wait.
// Stripe is asked again on the next run for as long as it refuses or does not answer, MaxAttempts times; then the
// request is given up loudly, with the account id, so the owner can remove the account by hand in Stripe's Connect
// dashboard (the decision's own fallback).
public class StripeDeauthorizationJob
{
    public const int MaxAttempts = 48;
    public const int BatchSize = 50;

    private readonly IPRODbContext _db;
    private readonly IStripeConnectService _stripe;
    private readonly ILogger<StripeDeauthorizationJob> _logger;

    public StripeDeauthorizationJob(IPRODbContext db, IStripeConnectService stripe, ILogger<StripeDeauthorizationJob> logger)
    {
        _db = db; _stripe = stripe; _logger = logger;
    }

    // Returns how many requests were finished (confirmed by Stripe, or already disconnected there).
    [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
    [Hangfire.AutomaticRetry(Attempts = 0)]
    public async Task<int> RunAsync()
    {
        var owedIds = await _db.StripeDeauthorizations.AsNoTracking().OrderBy(r => r.Id).Select(r => r.Id).Take(BatchSize).ToListAsync();
        if (owedIds.Count == 0) return 0;
        if (!_stripe.IsConfigured)
        {
            _logger.LogWarning("{Count} Stripe disconnection(s) are owed for deleted advisers, but Stripe is not set up on this app (no keys). Nothing was asked; they wait.", owedIds.Count);
            return 0;
        }

        var finished = 0;
        foreach (var id in owedIds)
        {
            try
            {
                // Each request from a clean slate: what one left half-done is never saved with the next.
                _db.ChangeTracker.Clear();
                var row = await _db.StripeDeauthorizations.FirstOrDefaultAsync(r => r.Id == id);
                if (row == null) continue;
                var accountId = row.ExternalAccountId;
                if (string.IsNullOrWhiteSpace(accountId))
                {
                    _db.StripeDeauthorizations.Remove(row);
                    await _db.SaveChangesAsync();
                    continue;
                }

                // Asked now, not when the adviser was deleted: what matters is who uses the account at the call.
                var stripeProvider = PaymentProviders.Stripe;
                var usedByAnother = await _db.AgentPaymentConnections.AsNoTracking()
                    .AnyAsync(c => c.Provider == stripeProvider && c.IsActive && c.ExternalAccountId == accountId);
                if (usedByAnother)
                {
                    _logger.LogWarning("Stripe account {AccountId} of a deleted adviser is still connected for another adviser: iPro was NOT disconnected from it, so that adviser's card payments go on.", accountId);
                    _db.StripeDeauthorizations.Remove(row);
                    await _db.SaveChangesAsync();
                    continue;
                }

                StripeDeauthorizeOutcome outcome;
                try
                {
                    outcome = await _stripe.TryDeauthorizeAsync(accountId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Stripe gave no answer when asked to disconnect account {AccountId} of a deleted adviser", accountId);
                    outcome = StripeDeauthorizeOutcome.Unreachable;
                }

                if (outcome is StripeDeauthorizeOutcome.Disconnected or StripeDeauthorizeOutcome.AlreadyDisconnected)
                {
                    _db.StripeDeauthorizations.Remove(row);
                    await _db.SaveChangesAsync();
                    finished++;
                    continue;
                }

                row.Attempts++;
                row.LastAttemptAt = DateTime.UtcNow;
                if (row.Attempts < MaxAttempts)
                {
                    _logger.LogWarning("iPro is not disconnected yet from Stripe account {AccountId} of a deleted adviser ({Outcome}, attempt {Attempts} of {Max}); it is asked again on the next run.",
                        accountId, outcome, row.Attempts, MaxAttempts);
                }
                else
                {
                    _logger.LogError("iPro could NOT be disconnected from Stripe account {AccountId} of a deleted adviser after {Attempts} attempts ({Outcome}). The request is given up: remove the account by hand in Stripe's Connect dashboard.",
                        accountId, row.Attempts, outcome);
                    _db.StripeDeauthorizations.Remove(row);
                }
                await _db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The Stripe disconnection request {RequestId} of a deleted adviser could not be worked on; it is tried again on the next run.", id);
                _db.ChangeTracker.Clear();
            }
        }
        return finished;
    }
}
