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
// enough, and the window has room or is over), and only the request whose UPDATE changed the row sends.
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
            var taken = await db.Database.ExecuteSqlRawAsync(
                "UPDATE `AdviserSendAllowances` SET " +
                "`SentInWindow` = IF(`WindowStartedAt` <= {2}, 1, `SentInWindow` + 1), " +
                "`WindowStartedAt` = IF(`WindowStartedAt` <= {2}, {3}, `WindowStartedAt`), " +
                "`LastSentAt` = {3} " +
                "WHERE `AgentUserId` = {0} AND `Purpose` = {1} " +
                "AND (`LastSentAt` IS NULL OR `LastSentAt` <= {4}) " +
                "AND (`WindowStartedAt` <= {2} OR `SentInWindow` < {5})",
                agentUserId, purpose, now - window, now, now - atMostEvery, mostInWindow);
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
