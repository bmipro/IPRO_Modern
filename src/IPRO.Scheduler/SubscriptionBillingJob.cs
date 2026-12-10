using IPRO.Billing;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

public class SubscriptionBillingJob
{
    private readonly IBillingService _billing;
    private readonly ILogger<SubscriptionBillingJob> _logger;

    public SubscriptionBillingJob(IBillingService billing, ILogger<SubscriptionBillingJob> logger)
    {
        _billing = billing;
        _logger = logger;
    }

    // 683 (audit 2026-11-26, X05-02): one run at a time, and a tick that finds a run still going is skipped at once.
    // The job asks PayPal once per subscription; with PayPal answering slowly a run outlasted the hour, Hangfire
    // started another copy every hour, and after a few hours every background worker sat in a billing run while
    // newsletters, e-cards and notices waited, and the copies worked the same due plan changes at once.
    //
    // Why not Hangfire's DisableConcurrentExecution, as the other jobs use: in this storage
    // (Hangfire.Storage.MySql) the number given to it is both how long a second copy WAITS and how OLD a lock may be
    // before it is treated as free. A short number would let the next hourly copy in beside a slow run; a long one
    // makes each hourly copy hold a worker while it waits, which is the pile-up this is here to stop. A gate in
    // the process waits for nothing. It covers one app instance, which is what runs the jobs today; two instances
    // would run at most one copy each, never one more every hour.
    // No automatic retries: every stage below already fails alone, and the next run is an hour away.
    private static readonly SemaphoreSlim OneRunAtATime = new(1, 1);

    // The gate this job uses (a test gives its own, so it never holds up another test's run).
    internal SemaphoreSlim RunGate { get; init; } = OneRunAtATime;

    [Hangfire.AutomaticRetry(Attempts = 0)]
    public async Task RunAsync()
    {
        if (!await RunGate.WaitAsync(0))
        {
            _logger.LogWarning("The hourly billing run was skipped: the run before it is still going. The next one is in an hour.");
            return;
        }
        try
        {
            await RunStagesAsync();
        }
        finally
        {
            RunGate.Release();
        }
    }

    private async Task RunStagesAsync()
    {
        // M19: every stage fails ALONE. An exception in one stage used to starve every stage
        // after it -- and kept starving them each hour for as long as the same failure recurred,
        // which is precisely when the later stages (dunning, reconciliation) matter most. The
        // per-item isolation inside each stage handles the common case; these guards are the
        // backstop for a stage-level failure (its opening query, for instance).
        //
        // 630: lost activations first, so no later stage treats a customer PayPal is already billing as
        // unpaid (NotifyBillingIssuesAsync emails "payment pending" for a checkout Pending over 24 hours).
        try
        {
            var caughtUp = await _billing.CatchUpLostActivationsAsync();
            if (caughtUp > 0)
            {
                _logger.LogWarning("Activated {Count} checkout(s) PayPal reports active whose activation never reached iPro.", caughtUp);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CatchUpLostActivationsAsync failed; continuing with the remaining billing stages.");
        }

        try
        {
            var applied = await _billing.ProcessDueSubscriptionChangesAsync();
            if (applied > 0)
            {
                _logger.LogInformation("Applied {Count} due subscription change(s).", applied);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ProcessDueSubscriptionChangesAsync failed; continuing with the remaining billing stages.");
        }

        try
        {
            var notified = await _billing.NotifyBillingIssuesAsync();
            if (notified > 0)
            {
                _logger.LogInformation("Sent {Count} billing issue notification(s).", notified);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "NotifyBillingIssuesAsync failed; continuing with the remaining billing stages.");
        }

        // Audit #2 (A2-H2): converge any agent left with two Active subscriptions by an earlier
        // failed PayPal cancellation. Warning level so App Insights records every convergence.
        try
        {
            var reconciled = await _billing.ReconcileDuplicateActiveSubscriptionsAsync();
            if (reconciled > 0)
            {
                _logger.LogWarning("Reconciled {Count} superseded subscription row(s) whose earlier cancellation had failed.", reconciled);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ReconcileDuplicateActiveSubscriptionsAsync failed; continuing with the remaining billing stages.");
        }

        // 2026-08-14 ultra-audit, the structural gap behind several findings: this system learns that
        // a subscription ended ONLY from a webhook, and nothing ever expired an Active row. A single
        // lost CANCELLED/EXPIRED delivery -- or a buyer cancelling inside PayPal's own interface --
        // left an Active row granting full access indefinitely, invisible to the duplicate check
        // above because that only fires when an agent holds TWO active rows. Asking PayPal directly
        // is the only way to know; wrapped so a PayPal outage cannot take the rest of this job down.
        try
        {
            var corrected = await _billing.ReconcileActiveSubscriptionsWithPayPalAsync();
            if (corrected > 0)
            {
                _logger.LogWarning(
                    "Corrected {Count} Active subscription row(s) that PayPal reports as ended -- their cancellation webhook was lost.",
                    corrected);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PayPal subscription reconciliation failed; will retry next run.");
        }
    }
}
