using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// 683 (audit 2026-11-26, KEY-3): the try TwoStepStore.BeginCodeAsync took, given back when the code could
// not be checked at all (the authenticator secret could not be opened because Key Vault did not answer).
// One statement, as every count in TwoStepStore is: never below zero, and never under a lock a wrong code
// sent at the same moment has just set. WrongCodes (the count towards the hold) was not raised and is not
// touched.
public static class TwoStepTries
{
    public static Task<int> GiveBackAsync(IPRODbContext db, TwoStepAccount account) =>
        db.Database.ExecuteSqlRawAsync(
            "UPDATE `TwoStepSignIns` SET `FailedCodeCount` = `FailedCodeCount` - 1 WHERE `AgentUserId` = {0} AND `TeamMemberId` = {1} AND `FailedCodeCount` > 0 AND `CodeLockedUntil` IS NULL",
            account.AgentUserId, account.TeamMemberId);
}
