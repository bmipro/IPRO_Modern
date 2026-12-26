using System;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// 804 (attack-style test of 2026-12-26, PT2-1): signing out ends the session on the server, not only in the
// browser. Every adviser, team member and client session carries a random id (ClaimType); Logout writes its
// SHA-256 here and the two cookie revalidators refuse a session whose id is here. A session from before 804
// has no id: it ends as before, by its age.
public static class EndedSessions
{
    public const string ClaimType = "sid804";

    // Longer than any session can live: 7 days with "Remember me" (PortalSignIn.RememberedLimit), 8 hours
    // without use for a client's. A refused cookie is never renewed, so after this the row is not needed.
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(8);

    public static string NewId() => RandomNumberGenerator.GetHexString(32, lowercase: true);

    public static string Key(string sessionId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId))).ToLowerInvariant();

    // One statement to end it (INSERT IGNORE: signing out twice is not an error), one to forget what is over.
    public static async Task EndAsync(IPRODbContext db, string? sessionId, DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        var key = Key(sessionId);
        var ends = nowUtc + KeptFor;
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT IGNORE INTO `EndedSessions` (`SessionKey`, `EndsAt`) VALUES ({key}, {ends})");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM `EndedSessions` WHERE `EndsAt` < {nowUtc} LIMIT 500");
    }

    public static async Task<bool> IsEndedAsync(IPRODbContext db, string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return false;
        var key = Key(sessionId);
        return await db.EndedSessions.AsNoTracking().AnyAsync(e => e.SessionKey == key);
    }
}
