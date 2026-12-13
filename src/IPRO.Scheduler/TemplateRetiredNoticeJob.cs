using IPRO.DataAccess;
using IPRO.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// 683 (audit 2026-11-26, A03-05): the "your website template has been retired" emails, sent in the background.
//
// SuperAdmin's Retire used to email every adviser on the template inside the request: the first 30 at once, the
// rest a minute per 30, and at 100 in the hour the loop stopped (a template with 120 sites ran past the point where
// Azure cuts a request off). It said "could not be sent" although most had been, kept no record of who was told,
// and emailed deactivated accounts too.
//
// Now Retire only queues this job. It runs on the portal's job server (SuperAdmin has none), through the portal's
// own send gate, tagged as bulk mail so a burst cannot use the slots kept back for sign-in mail. Per adviser:
//   - only an ACTIVE adviser with an email address who still has a site on the template;
//   - the adviser is CLAIMED first, in one statement, on their allowance row (purpose "template-retired-<id>"):
//     that row is the record that they were told, and what stops a second run from emailing them again;
//   - if the email is not accepted the claim is given back, so a later pass can tell them.
// When the provider says "not now" the job stops and queues itself again a few minutes later, for those not told
// yet. SuperAdmin's Website Templates page reads the same rows and says "N of M emailed".
public class TemplateRetiredNoticeJob
{
    // The "ipro_entity" tag: EmailSendGate counts it as bulk mail, behind the reserve.
    public const string BulkEntity = "template_retired_notice";
    // A later pass is queued this long after one the provider stopped, at most this many times (five hours in all).
    public static readonly TimeSpan NextPassAfter = TimeSpan.FromMinutes(10);
    public const int MostPasses = 30;
    // An adviser told about this template in the last 30 days is not told again (retired, restored, retired).
    public static readonly TimeSpan ToldFor = TimeSpan.FromDays(30);

    public static string Purpose(int templateId) => $"template-retired-{templateId}";

    private readonly IPRODbContext _db;
    private readonly IEmailService _email;
    private readonly ILogger<TemplateRetiredNoticeJob> _logger;
    private readonly Hangfire.IBackgroundJobClient? _jobs;

    public TemplateRetiredNoticeJob(IPRODbContext db, IEmailService email, ILogger<TemplateRetiredNoticeJob> logger, Hangfire.IBackgroundJobClient? jobs = null)
    {
        _db = db;
        _email = email;
        _logger = logger;
        _jobs = jobs;
    }

    // The active advisers with an email address who have a site on this template: the people the notice is for.
    public static async Task<List<int>> AdvisersToTellAsync(IPRODbContext db, int templateId)
    {
        return await db.AgentUsers.AsNoTracking()
            .Where(a => a.IsActive && a.Email != null && a.Email != ""
                        && db.AgentWebsites.Any(w => w.TemplateId == templateId && w.AgentUserId == a.Id))
            .OrderBy(a => a.Id)
            .Select(a => a.Id)
            .ToListAsync();
    }

    // Which of them have been told (their claim row exists and is inside ToldFor).
    public static async Task<List<int>> ToldAsync(IPRODbContext db, int templateId, DateTime now)
    {
        var purpose = Purpose(templateId);
        var since = now - ToldFor;
        return await db.AdviserSendAllowances.AsNoTracking()
            .Where(x => x.Purpose == purpose && x.SentInWindow > 0 && x.LastSentAt != null && x.LastSentAt > since)
            .Select(x => x.AgentUserId)
            .ToListAsync();
    }

    // For SuperAdmin's page: everyone ever recorded as told about this template, with no 30-day cut-off. The
    // cut-off (ToldAsync) decides who the JOB still owes; on the page it made a template whose notices all went
    // read "0 of 5" a month later, which invites retiring it again.
    public static async Task<List<int>> EverToldAsync(IPRODbContext db, int templateId)
    {
        var purpose = Purpose(templateId);
        return await db.AdviserSendAllowances.AsNoTracking()
            .Where(x => x.Purpose == purpose && x.SentInWindow > 0)
            .Select(x => x.AgentUserId)
            .ToListAsync();
    }

    public async Task RunAsync(int templateId, int pass)
    {
        var template = await _db.WebsiteTemplates.AsNoTracking()
            .Where(t => t.Id == templateId)
            .Select(t => new { t.Name, t.IsActive })
            .FirstOrDefaultAsync();
        if (template == null || template.IsActive)
        {
            // Deleted, or restored since Retire was pressed: there is nothing true left to say.
            _logger.LogWarning("Template {TemplateId} is no longer retired; its retirement notices were not sent (pass {Pass}).", templateId, pass);
            return;
        }

        var now = DateTime.UtcNow;
        var toTell = await AdvisersToTellAsync(_db, templateId);
        var told = (await ToldAsync(_db, templateId, now)).ToHashSet();
        var owed = toTell.Where(id => !told.Contains(id)).ToList();

        var subject = "Your website template has been retired";
        var html = $"""
            <p>Hi there,</p>
            <p>The website template you are currently using, <strong>{System.Net.WebUtility.HtmlEncode(template.Name)}</strong>, has been retired.</p>
            <p>Your website remains online and completely unchanged for now. Whenever you're ready, visit <strong>My Website</strong> in your agent portal to preview and switch to an active template. Your pages, content, and settings are kept when you switch.</p>
            <p>&mdash; The iPro team</p>
            """;
        var text = $"The website template you are currently using, {template.Name}, has been retired. Your website remains online and unchanged. Visit My Website in your agent portal to preview and switch to an active template whenever you're ready.";

        var sent = 0;
        var refused = 0;
        var stoppedByProvider = false;
        foreach (var adviserId in owed)
        {
            // Read again, one at a time: an adviser deactivated while this job waited its turn is not emailed.
            var adviser = await _db.AgentUsers.AsNoTracking()
                .Where(a => a.Id == adviserId && a.IsActive)
                .Select(a => new { a.Email, a.FirstName, a.LastName })
                .FirstOrDefaultAsync();
            if (adviser == null || string.IsNullOrWhiteSpace(adviser.Email)) continue;

            // The claim, before the send: only the run whose statement changed the row emails this adviser.
            if (!await AdviserSendAllowances.TryTakeAsync(_db, adviserId, Purpose(templateId), TimeSpan.Zero, 1, ToldFor, DateTime.UtcNow))
                continue;

            EmailSendResult result;
            try
            {
                var name = $"{adviser.FirstName} {adviser.LastName}".Trim();
                result = await _email.SendDetailedAsync(
                    adviser.Email,
                    string.IsNullOrWhiteSpace(name) ? adviser.Email : name,
                    subject,
                    html,
                    text,
                    customArgs: new Dictionary<string, string> { ["ipro_entity"] = BulkEntity });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Template {TemplateId} retirement notice to adviser {AdviserId} failed.", templateId, adviserId);
                result = EmailSendResult.FailedTransient(ex.Message);
            }

            if (result.Success)
            {
                sent++;
                continue;
            }

            // Not accepted: the claim is given back, so the adviser does not count as told and a later pass may try.
            var purpose = Purpose(templateId);
            await _db.AdviserSendAllowances.Where(x => x.AgentUserId == adviserId && x.Purpose == purpose).ExecuteDeleteAsync();
            if (result.IsTransient)
            {
                // "Not now" (no send slot, a throttle, a timeout): everyone behind this adviser would get the same answer.
                stoppedByProvider = true;
                break;
            }
            refused++;
            // TODO 748 (X04-03): the log gets the provider's own answer, not the sentence an adviser reads.
            _logger.LogWarning("Template {TemplateId} retirement notice to adviser {AdviserId} was refused by the mail provider: {Reason}", templateId, adviserId, result.DetailOrMessage);
        }

        var toldNow = told.Count(id => toTell.Contains(id)) + sent;
        if (stoppedByProvider && pass < MostPasses && _jobs != null)
        {
            Hangfire.BackgroundJobClientExtensions.Schedule<TemplateRetiredNoticeJob>(_jobs, job => job.RunAsync(templateId, pass + 1), NextPassAfter);
            _logger.LogWarning("Template {TemplateId} retirement notices: {Told} of {Total} emailed so far; the mail provider asked for a wait, the rest are tried again in {Minutes} minutes (pass {Pass}).",
                templateId, toldNow, toTell.Count, (int)NextPassAfter.TotalMinutes, pass);
            return;
        }

        if (toldNow < toTell.Count)
        {
            _logger.LogError("Template {TemplateId} retirement notices ended with {Told} of {Total} emailed ({Refused} refused in this pass). The Website Templates page shows the same count.",
                templateId, toldNow, toTell.Count, refused);
        }
    }
}
