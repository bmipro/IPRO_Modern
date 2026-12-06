using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// 683 (audit 2026-11-26, W12-08): an emailed sign-in code is counted (5 an hour) when it is issued, before the email
// is sent. When the email then did not go (the provider down), the count stayed: five tries during an outage used up
// the hour, and a person with emailed codes and no recovery codes could not sign in for up to an hour after the
// provider recovered. The count of the code that did not go is given back. One statement, matched on the code's own
// hash, so a newer code issued in the meantime is never touched. The one-a-minute spacing (EmailCodeSentAt) stays,
// as the page says "Try again in a minute"; the code itself also stays, in case the email did arrive after all.
public static class TwoStepEmailCodeGiveBack
{
    public static Task<int> GiveBackAsync(IPRODbContext db, TwoStepAccount account, string stamp, string code) =>
        db.Database.ExecuteSqlRawAsync(
            "UPDATE `TwoStepSignIns` SET `EmailCodesSent` = `EmailCodesSent` - 1 WHERE `AgentUserId` = {0} AND `TeamMemberId` = {1} AND `Stamp` = {2} AND `EmailCodeHash` = {3} AND `EmailCodesSent` > 0",
            account.AgentUserId, account.TeamMemberId, stamp, TwoStepStore.EmailCodeHash(stamp, code));
}
