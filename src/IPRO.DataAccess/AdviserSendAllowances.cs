using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace IPRO.DataAccess;

// 683 (audit 2026-11-26, W01-02 and W03-01): an allowance of emails per adviser's account and purpose.
//
// TryTakeAsync answers "may one more be sent now?" and counts it in the same statement, so two requests at
// the same moment cannot both pass: the UPDATE's WHERE says when a send may happen (the last one is old
// enough, when the caller asks for a pace, and the window has room or is over), and only the request whose UPDATE changed the row sends.
// The row is made first if it is not there (INSERT IGNORE: the second of two at once does nothing).
//
// If the table is not there (its start-up step failed), the answer is yes: these are emails people need
// (a password reset is the way out of a sign-in lock), and before this there was no such limit at all.
public static class AdviserSendAllowances
{
    public const string PasswordReset = "password-reset";
    public const string ClientPortalNotice = "client-portal-notice";
    // 683 (W01-03): iPro's own "someone has registered" email, counted for the platform as a whole. It is kept
    // on the row of adviser 0, who does not exist: no adviser's erasure ever touches it.
    public const string SignupNotice = "signup-notice";
    public const int Platform = 0;
    // 683 (W05-13): a newsletter's Test Send. It goes by the platform's own road (the one password resets use), and
    // nothing limited it: one account pressing it over and over could use up the hour everyone's notices share.
    public const string NewsletterTest = "newsletter-test";
    public const int NewsletterTestsAnHour = 10;

    // 683 (X02-03): the emails one press of a button sends to one person. Each press sent one with no count, so a
    // script on a signed-in account (the owner's or a team member's: both carry the owner's adviser id, so they
    // share the count) could mail a stranger over and over from iPro's sending address, or fill iPro's support
    // mailbox. The numbers are far above an ordinary hour's work and are counted for the account, per purpose.
    // Invitations, invoices and reminders have 200: an office sends a month's invoices, or invites its whole client
    // list to the portal, one press each in one sitting, and 60 stopped that work part way (the review of batch 31).
    // What keeps ONE person from being mailed over and over is SameRecipientGap below, not the hour's number.
    public const string PortalInvite = "portal-invite";
    public const int PortalInvitesAnHour = 200;
    public const string TestimonialRequest = "testimonial-request";
    public const int TestimonialRequestsAnHour = 60;
    public const string GoogleReviewRequest = "google-review-request";
    public const int GoogleReviewRequestsAnHour = 60;
    public const string InvoiceSend = "invoice-send";
    public const int InvoiceSendsAnHour = 200;
    public const string InvoiceReminder = "invoice-reminder";
    public const int InvoiceRemindersAnHour = 200;
    // A new support ticket and a reply on one are counted together.
    public const string SupportMessage = "support-message";
    public const int SupportMessagesAnHour = 20;

    // 683 (X02-03, the review of batch 31): the same email to the same person is not sent again within this long
    // (a portal invitation to one client, one invoice to its client). Asked before the hour's allowance is taken.
    // A Google review request and an invoice reminder have a day of their own already.
    public static readonly TimeSpan SameRecipientGap = TimeSpan.FromMinutes(2);

    // True when `lastEmailedAt` is so recent that the same email must not go to the same person again yet.
    public static bool TooSoonForSameRecipient(DateTime? lastEmailedAt, DateTime now) =>
        lastEmailedAt.HasValue && now - lastEmailedAt.Value < SameRecipientGap;

    // One of the hourly allowances above: true when one more may be sent now (and it is counted).
    public static Task<bool> TryTakeHourlyAsync(IPRODbContext db, int agentUserId, string purpose, int mostAnHour, DateTime now) =>
        TryTakeAsync(db, agentUserId, purpose, TimeSpan.Zero, mostAnHour, TimeSpan.FromHours(1), now);

    // What the adviser reads when an hourly allowance is used up. `what` is the plural of the thing sent
    // ("portal invitations"). The hour is counted from the first one sent, so the wait is an hour at most.
    public static string HourlyRefusal(int mostAnHour, string what) =>
        $"You have sent {mostAnHour} {what} in the last hour, which is the most one account can send in an hour. Nothing was sent this time. Please try again in an hour or less.";

    public static async Task<bool> TryTakeAsync(IPRODbContext db, int agentUserId, string purpose,
        TimeSpan atMostEvery, int mostInWindow, TimeSpan window, DateTime now)
    {
        try
        {
            await db.Database.ExecuteSqlRawAsync(
                "INSERT IGNORE INTO `AdviserSendAllowances` (`AgentUserId`, `Purpose`, `WindowStartedAt`, `SentInWindow`, `LastSentAt`) " +
                "VALUES ({0}, {1}, {2}, 0, NULL)", agentUserId, purpose, now);
            // SentInWindow is set before WindowStartedAt on purpose: MySQL assigns left to right, and the
            // count must be decided on the window as it was.
            const string take =
                "UPDATE `AdviserSendAllowances` SET " +
                "`SentInWindow` = IF(`WindowStartedAt` <= {2}, 1, `SentInWindow` + 1), " +
                "`WindowStartedAt` = IF(`WindowStartedAt` <= {2}, {3}, `WindowStartedAt`), " +
                "`LastSentAt` = {3} " +
                "WHERE `AgentUserId` = {0} AND `Purpose` = {1} " +
                "AND (`WindowStartedAt` <= {2} OR `SentInWindow` < {4})";
            // 683 (X02-03, the review of batch 31): with no pace asked (the hourly allowances), only the count
            // decides. The pace condition used to be there all the same, as "the last one is not after now", and
            // `now` is each request's own clock: of two presses in the same instant, the one whose statement ran
            // second with the earlier clock was refused, and its adviser read "you have sent 200 in the last hour"
            // after two. A caller that asks for a pace gets the condition exactly as before. One statement either way.
            var taken = atMostEvery > TimeSpan.Zero
                ? await db.Database.ExecuteSqlRawAsync(
                    take + " AND (`LastSentAt` IS NULL OR `LastSentAt` <= {5})",
                    agentUserId, purpose, now - window, now, mostInWindow, now - atMostEvery)
                : await db.Database.ExecuteSqlRawAsync(
                    take, agentUserId, purpose, now - window, now, mostInWindow);
            return taken == 1;
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.NoSuchTable)
        {
            return true;
        }
    }

    // How many were sent in the window the row is in now. 0 without a row, and without the table.
    public static async Task<int> SentInWindowAsync(IPRODbContext db, int agentUserId, string purpose)
    {
        try
        {
            return await db.AdviserSendAllowances.AsNoTracking()
                .Where(a => a.AgentUserId == agentUserId && a.Purpose == purpose)
                .Select(a => a.SentInWindow).FirstOrDefaultAsync();
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.NoSuchTable)
        {
            return 0;
        }
    }
}
