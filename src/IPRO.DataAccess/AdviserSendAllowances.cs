using System;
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
}
