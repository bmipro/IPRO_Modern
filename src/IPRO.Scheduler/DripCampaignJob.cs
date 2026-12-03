using IPRO.Business.Services;
using IPRO.DataAccess.Repositories;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

public class DripCampaignJob
{
    private readonly IUnitOfWork _uow;
    private readonly IPRODbContext _db;
    private readonly NewsLetterDispatcher _dispatcher;
    private readonly IEmailConsentService _consent;
    private readonly ILogger<DripCampaignJob> _logger;
    // 493: set when the gate had no send slot inside its bound; the rest of the batch would get the
    // same answer, so the loop stops and the next tick tries again.
    private bool _sendingDeferred;

    public DripCampaignJob(IUnitOfWork uow, IPRODbContext db, NewsLetterDispatcher dispatcher, IEmailConsentService consent, ILogger<DripCampaignJob> logger)
    {
        _uow = uow; _db = db; _dispatcher = dispatcher; _consent = consent; _logger = logger;
    }

    public async Task RunAsync()
    {
        // Truth first (JOBS-1): cancel enrollments of clients who are already suppressed, however
        // long ago that happened, so the campaign screens stop showing Active rows that will never
        // mail. The per-send IsSuppressed check below stays -- it catches an opt-out that lands
        // between this sweep and the send.
        var swept = await _consent.CancelSuppressedDripEnrollmentsAsync();
        if (swept > 0)
        {
            _logger.LogInformation("Drip sweep cancelled {Count} enrollment(s) of unsubscribed clients.", swept);
        }

        await ProcessEnrollmentsAsync();
        await ProcessLegacySchedulerRowsAsync();
    }

    // Hourly: every due enrollment, each taken under a claim so an overlapping run -- or the
    // one-off run enqueued at enrolment -- cannot mail it too. (TODO 448.)
    private async Task ProcessEnrollmentsAsync()
    {
        var now = DateTime.UtcNow;
        var exhausted = await DripEnrollmentClaims.FailExhaustedAsync(_db, now);
        if (exhausted > 0)
        {
            _logger.LogWarning("Drip: {Count} enrollment(s) stopped after repeated interrupted processing.", exhausted);
        }

        // 641: only advisers who may send (SendingAdvisers): a suspended or lapsed adviser's mail is held, not sent.
        var maySend = await SendingAdvisers.WhoMaySendAsync(_db, now);

        // 683 (audit 2026-11-26, S01-08; the owner's decision of 2026-12-01, entry 16): the run used to take the 100
        // oldest due emails across ALL advisers and stop: 2,400 a day for the whole platform, and one adviser's large
        // campaign delayed everyone else's. Now the run keeps going until nothing is due, and advisers take turns:
        // each turn is a few of that adviser's oldest due emails, round and round, up to EmailsPerAdviserPerHour
        // each. It stops when the mail provider defers a send (its allowance is the ceiling above this number), when
        // the time is up (RunBudget), or when failure bookkeeping cannot be saved. What is left stays due for the
        // next hourly run. The same `now` is used for the whole run, so an email handled in this run is not due
        // again in it (a sent step's next date is later than `now`, a failed one is pushed an hour, a deferred one
        // stops the run); `seen` is the second guard against going round on one row.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var takenBy = new Dictionary<int, int>();
        var finished = new HashSet<int>();
        var seen = new HashSet<int>();
        var stop = false;
        while (!stop)
        {
            var advisers = await DripEnrollmentClaims.Due(_db, now)
                .Where(e => maySend.Contains(e.AgentUserId))
                .Select(e => e.AgentUserId)
                .Distinct()
                .ToListAsync();
            advisers = advisers.Where(a => !finished.Contains(a)).OrderBy(a => a).ToList();
            if (advisers.Count == 0) break;

            foreach (var adviserId in advisers)
            {
                var taken = takenBy.GetValueOrDefault(adviserId);
                var turn = Math.Min(TurnSize, EmailsPerAdviserPerHour - taken);
                var dueIds = turn <= 0
                    ? new List<int>()
                    : await DripEnrollmentClaims.Due(_db, now)
                        .Where(e => maySend.Contains(e.AgentUserId))
                        .Where(e => e.AgentUserId == adviserId)
                        .OrderBy(e => e.NextSendAt).ThenBy(e => e.Id)
                        .Take(turn)
                        .Select(e => e.Id)
                        .ToListAsync();
                dueIds = dueIds.Where(id => seen.Add(id)).ToList();
                if (dueIds.Count == 0)
                {
                    // Nothing new for this adviser: their share is used, or nothing more is due.
                    finished.Add(adviserId);
                    continue;
                }

                foreach (var id in dueIds)
                {
                    if (!await ProcessEnrollmentAsync(id, now))
                    {
                        // Failure bookkeeping itself could not be saved: the tracker is cleared and the
                        // run stops. The remaining enrollments run next tick.
                        stop = true;
                        break;
                    }
                    takenBy[adviserId] = takenBy.GetValueOrDefault(adviserId) + 1;
                    if (_sendingDeferred) { stop = true; break; }   // 493
                    if (_atHourLimit.Contains(adviserId))
                    {
                        // The adviser's hour is used (counted across this run and the "send immediately" runs).
                        finished.Add(adviserId);
                        break;
                    }
                    if (clock.Elapsed > RunBudget) { stop = true; break; }
                }

                // Each enrollment is loaded tracked with its client and campaign; over a long run the tracker would
                // grow with every one of them and every save would look through them all. Every outcome above is
                // already saved when ProcessEnrollmentAsync returns, so nothing unsaved is dropped that matters.
                if (_db.ChangeTracker.Entries().Count() > MostTrackedBeforeClear) _db.ChangeTracker.Clear();
                if (stop) break;
            }
        }

        if (clock.Elapsed > RunBudget)
        {
            _logger.LogWarning("Drip: the hourly run stopped after {Minutes} minutes with emails still due; they go out in the next run.", (int)clock.Elapsed.TotalMinutes);
        }
    }

    // 683 (S01-08): campaign emails one adviser may send in an hour (the owner's decision of 2026-12-01, entry 16:
    // 200, not 500, because bursts from one sender look suspicious to mail providers). Counted in two places that
    // agree: per run here, and across runs on the adviser's allowance row (the hourly run AND the one-off "send
    // immediately" runs at enrolment draw on the same hour, so enrolling 1,500 people sends 200 at once and the
    // rest 200 an hour).
    public const int EmailsPerAdviserPerHour = 200;
    // How many of one adviser's emails are sent before the next adviser's turn.
    public const int TurnSize = 25;
    // The hourly run ends itself after this long, well before the next one starts; what is left is the next run's.
    public static readonly TimeSpan RunBudget = TimeSpan.FromMinutes(20);
    // The allowance row's purpose, and its window: a little under the hour, so that an hourly run starting a few
    // seconds earlier than the last one still finds the window over.
    public const string HourAllowancePurpose = "campaign-email";
    public static readonly TimeSpan HourAllowanceWindow = TimeSpan.FromMinutes(55);
    // The window as a one-off "send immediately" run sees it: it opens a new 200 only when the last window began
    // more than this long ago, so it never opens one in the minutes before the next hourly run.
    public static readonly TimeSpan OneOffAllowanceWindow = TimeSpan.FromMinutes(65);
    // Handed to the allowance as "not sooner than this after the last send": a day in the past, which is never.
    private static readonly TimeSpan NoGapBetweenSends = TimeSpan.FromDays(-1);

    // The change tracker is emptied between turns once it holds more than this many rows.
    private const int MostTrackedBeforeClear = 500;

    // Advisers whose hour was found used during this run.
    private readonly HashSet<int> _atHourLimit = new();

    // One enrollment, right now. Enqueued by the enrol action so "send immediately" is true rather
    // than "on the next hourly tick". The claim makes this safe against the hourly run; a step that
    // is not yet due is simply refused by the claim and nothing happens.
    [Hangfire.Queue("drip")]
    public async Task RunEnrollmentAsync(int enrollmentId)
    {
        await ProcessEnrollmentAsync(enrollmentId);
    }

    // CLAIM FIRST, LOAD SECOND. Returns false only when the failure bookkeeping could not be
    // persisted -- the one case where the caller must stop its batch. The claim is released as
    // soon as an outcome (a send, or its failure) is on disk; if that never happens the claim goes
    // stale, is taken over with the attempt counter bumped, and after MaxAttempts the enrollment is
    // named Failed by the next hourly run rather than silently excluded forever.
    // runStartedAt: the hourly run's own start, null for the one-off run of one enrollment (see the hour below).
    private async Task<bool> ProcessEnrollmentAsync(int enrollmentId, DateTime? runStartedAt = null)
    {
        var now = DateTime.UtcNow;
        var held = await DripEnrollmentClaims.TryClaimAsync(_db, enrollmentId, now);
        if (held == null) return true;

        SendClaims.ForgetTracked<DripCampaignEnrollment>(_db, enrollmentId);
        var enrollment = await _db.DripCampaignEnrollments
            .Include(e => e.Client)
            .Include(e => e.DripCampaign)
            .FirstOrDefaultAsync(e => e.Id == enrollmentId);
        if (enrollment == null)
        {
            return true;
        }

        var persisted = false;
        // 683 (audit 2026-11-26, S01-14): set once the email is known to have gone. A save that fails after that is
        // not a send failure: it was handled as one (an attempt counted, the next step an hour away instead of its
        // DelayDays), and when the step was not yet advanced the same step was emailed again an hour later.
        var sent = false;
        try
        {
            if (!enrollment.DripCampaign.IsActive)
            {
                // Paused between enrolment and this run. Nothing to do; the claim is released below
                // and the hourly run's Due() filter keeps it off the batch until the campaign resumes.
                persisted = true;
                return true;
            }

            var steps = await _db.DripCampaignSteps
                .Where(s => s.DripCampaignId == enrollment.DripCampaignId)
                .OrderBy(s => s.SortOrder)
                .ToListAsync();

            if (enrollment.NextStepIndex >= steps.Count)
            {
                enrollment.Status = DripCampaignEnrollmentStatus.Completed;
                enrollment.CompletedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
                persisted = true;
                return true;
            }

            // 492 (audit L8): consent is checked against a FRESH read of the client, not the copy this
            // context may already hold from an earlier enrollment of the same person in this batch --
            // an unsubscribe a minute ago must stop this step.
            var clientNow = await _db.Clients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == enrollment.ClientId) ?? enrollment.Client;
            if (_consent.IsSuppressed(clientNow, EmailChannel.DripCampaign))
            {
                enrollment.Status = DripCampaignEnrollmentStatus.Cancelled;
                enrollment.CancelledAt = DateTime.UtcNow;   // M12: the CASL "when did we stop" answer
                enrollment.LastError = "Client has unsubscribed; enrollment cancelled.";
                await _db.SaveChangesAsync();
                persisted = true;
                _logger.LogInformation(
                    "Drip enrollment {EnrollmentId} cancelled: client {ClientId} has opted out.",
                    enrollment.Id, enrollment.ClientId);
                return true;
            }

            if (string.IsNullOrWhiteSpace(enrollment.UnsubscribeToken))
            {
                enrollment.UnsubscribeToken = Guid.NewGuid().ToString("N");
            }

            // 683 (S01-08): the adviser's hour (EmailsPerAdviserPerHour), taken in one statement on their allowance
            // row, so the hourly run and the one-off "send immediately" runs cannot both pass. When the hour is
            // used nothing is changed: the step stays due, the claim is released below, and a later hourly run
            // sends it. Taken just before the send; an email that is then deferred or fails has still used one.
            //
            // Only the COUNT in the window decides (NoGapBetweenSends). The allowance also has a "not sooner than"
            // test on the time of the last send, and each caller brings its own clock: when two workers' takes for
            // one adviser crossed (the queue has five workers, and enrolment queues one job per client), the one
            // with the earlier clock matched no row and was read as "hour used": a first step waited an hour.
            //
            // The hourly run counts its window from the RUN's start, not from the adviser's first email in it: a
            // turn that came at 10:07 in one run and at 11:00 in the next found a window opened at 10:07 still
            // open, and the adviser was refused for that whole run. A one-off run uses the time it is and a
            // longer window, so an enrolment just before the hour cannot open a second 200 beside the run's.
            var hourTaken = runStartedAt is DateTime runStart
                ? await AdviserSendAllowances.TryTakeAsync(_db, enrollment.AgentUserId, HourAllowancePurpose,
                    NoGapBetweenSends, EmailsPerAdviserPerHour, HourAllowanceWindow, runStart)
                : await AdviserSendAllowances.TryTakeAsync(_db, enrollment.AgentUserId, HourAllowancePurpose,
                    NoGapBetweenSends, EmailsPerAdviserPerHour, OneOffAllowanceWindow, DateTime.UtcNow);
            if (!hourTaken)
            {
                _atHourLimit.Add(enrollment.AgentUserId);
                persisted = true;
                return true;
            }

            var clientName = $"{enrollment.Client.FirstName} {enrollment.Client.LastName}".Trim();
            var sendResult = await _dispatcher.DispatchDripStepAsync(
                enrollment.DripCampaignId,
                enrollment.NextStepIndex,
                enrollment.Client.Email,
                string.IsNullOrWhiteSpace(clientName) ? enrollment.Client.Email : clientName,
                enrollment.UnsubscribeToken,
                enrollment.Id);

            if (sendResult == null)
            {
                HandleSendFailure(enrollment, transient: true, "Dispatcher had nothing to send for this step.");
                await _db.SaveChangesAsync();
                persisted = true;
                return true;
            }

            if (sendResult.IsDeferred)
            {
                // 493: no send slot inside the gate's bound. Not an attempt: nothing is counted, no
                // back-off, the step stays due, and the hourly tick (or the one-off run) tries again.
                enrollment.LastError = Truncate(sendResult.Message);
                await _db.SaveChangesAsync();
                persisted = true;
                _sendingDeferred = true;
                return true;
            }

            if (!sendResult.Success)
            {
                HandleSendFailure(enrollment, sendResult.IsTransient, sendResult.Message);
                await _db.SaveChangesAsync();
                persisted = true;
                return true;
            }

            sent = true;
            enrollment.SendAttempts = 0;
            enrollment.LastSentAt = DateTime.UtcNow;
            enrollment.LastError = string.Empty;
            enrollment.NextStepIndex++;

            if (enrollment.NextStepIndex >= steps.Count)
            {
                enrollment.Status = DripCampaignEnrollmentStatus.Completed;
                enrollment.CompletedAt = DateTime.UtcNow;
            }
            else
            {
                var nextStep = steps[enrollment.NextStepIndex];
                enrollment.NextSendAt = DateTime.UtcNow.AddDays(Math.Max(0, nextStep.DelayDays));
            }

            // Persist THIS enrollment's advance before moving on: a crash after the send but before
            // the save would otherwise re-mail this step on the next run.
            await _db.SaveChangesAsync();
            persisted = true;
            return true;
        }
        catch (Exception ex)
        {
            if (sent)
            {
                // 683 (S01-14): the email went; only the step's advance is retried, never the send.
                _logger.LogError(ex, "Drip campaign enrollment {EnrollmentId}: the step was sent but its advance could not be saved; trying the save again", enrollment.Id);
            }
            else
            {
                HandleSendFailure(enrollment, transient: true, ex.Message);
                _logger.LogError(ex, "Drip campaign enrollment {EnrollmentId} send attempt failed (attempt {Attempts})", enrollment.Id, enrollment.SendAttempts);
            }
            try
            {
                await _db.SaveChangesAsync();
                persisted = true;
                return true;
            }
            catch (Exception saveEx)
            {
                _db.ChangeTracker.Clear();
                _logger.LogError(saveEx,
                    "Could not persist the failure bookkeeping for drip enrollment {EnrollmentId}; tracker cleared and the batch stopped -- the remaining enrollments run next tick.",
                    enrollment.Id);
                return false;
            }
        }
        finally
        {
            if (persisted)
            {
                await DripEnrollmentClaims.ReleaseAsync(_db, enrollmentId, held.Value, resetAttempts: true);
            }
        }
    }

    private const int MaxSendAttempts = 5;

    // H13: LastError is varchar(1000) (IPRODbContext HasMaxLength). ex.Message is unbounded --
    // an EF inner-exception chain or a SendGrid response body easily exceeds 1000 chars, and an
    // untruncated write made the CATCH's own SaveChangesAsync throw "Data too long", aborting
    // the whole job; Hangfire then retried the batch with the same poison row at its head.
    private const int LastErrorMaxLength = 1000;

    private static string Truncate(string message) =>
        message.Length <= LastErrorMaxLength ? message : message[..LastErrorMaxLength];

    internal static void HandleSendFailure(IPRO.Entities.DripCampaignEnrollment enrollment, bool transient, string message)
    {
        enrollment.LastError = Truncate(message);
        if (!transient)
        {
            // SendGrid answered no (bad address, rejected payload): retrying would be spam.
            enrollment.Status = DripCampaignEnrollmentStatus.Failed;
            return;
        }
        enrollment.SendAttempts++;
        if (enrollment.SendAttempts >= MaxSendAttempts)
        {
            enrollment.Status = DripCampaignEnrollmentStatus.Failed;
            enrollment.LastError = Truncate($"Gave up after {MaxSendAttempts} attempts. Last error: {message}");
            return;
        }
        // H13: back off instead of staying due. A still-due failing row sat at position 1 of
        // EVERY batch (the query orders by NextSendAt), so one poison enrollment ate the head of
        // each hourly run until its cap engaged. One hour per attempt already made keeps the
        // pacing aligned with the hourly tick while pushing the row behind healthy ones.
        enrollment.NextSendAt = DateTime.UtcNow.AddHours(enrollment.SendAttempts);
    }

    private async Task ProcessLegacySchedulerRowsAsync()
    {
        var pending = await _uow.Schedulers.FindAsync(s =>
            s.Type == SchedulerType.DripCampaign &&
            s.Status == SchedulerStatus.Pending &&
            s.ScheduledAt <= DateTime.UtcNow);

        foreach (var task in pending)
        {
            try
            {
                var agent = await _uow.AgentUsers.GetByIdAsync(task.AgentUserId);
                if (agent == null) continue;
                await _dispatcher.DispatchDripStepAsync(task.ReferenceId, 0, agent.Email, $"{agent.FirstName} {agent.LastName}");
                task.Status = SchedulerStatus.Completed;
                task.ExecutedAt = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                task.Status = SchedulerStatus.Failed;
                task.ErrorMessage = ex.Message;
                _logger.LogError(ex, "Drip job failed for scheduler {Id}", task.Id);
            }
            _uow.Schedulers.Update(task);
        }
        await _uow.SaveChangesAsync();
    }
}
