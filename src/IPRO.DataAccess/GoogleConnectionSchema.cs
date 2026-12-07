using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// 683 (audit 2026-11-26, D03-11, the Google half; the website half is UX_AgentWebsites_AgentUserId, batch 23):
// one Google Calendar connection per adviser. The connect page looks for the adviser's connection and adds one
// when it finds none, and everything else reads "the" connection with FirstOrDefault; nothing in the database
// stopped two. Two connect answers arriving together (a doubled return from Google) would each add a row, and
// the sync, Profile and Disconnect could then each act on a different one.
//
// Guarded as the website index is: where an adviser already has two connections nothing is deleted, the index is
// not made, and stderr says so at every start until they are resolved by hand. With the index in place the second
// of two overlapping connects is refused by the database; the connect page already answers any database error
// with "iPro could not finish connecting your Google Calendar ... Please try again", and trying again finds the
// connection the first one made.
public static class GoogleConnectionSchema
{
    public const string IndexName = "UX_GoogleCalendarConnections_AgentUserId";

    public static async Task EnsureOnePerAdviserAsync(IPRODbContext db)
    {
        var ownsConnection = db.Database.GetDbConnection().State != System.Data.ConnectionState.Open;
        if (ownsConnection) await db.Database.OpenConnectionAsync();
        try
        {
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                command.CommandText =
                    "SELECT COUNT(1) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'GoogleCalendarConnections'";
                if (Convert.ToInt32(await command.ExecuteScalarAsync()) == 0) return;   // a brand-new database: a later start adds it
            }
            await using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                command.CommandText =
                    "SELECT COUNT(*) FROM (SELECT `AgentUserId` FROM `GoogleCalendarConnections` GROUP BY `AgentUserId` HAVING COUNT(*) > 1) d";
                var advisers = Convert.ToInt32(await command.ExecuteScalarAsync());
                if (advisers > 0)
                {
                    Console.Error.WriteLine(
                        $"[SCHEMA] UNIQUE INDEX {IndexName} NOT CREATED: {advisers} adviser(s) have more than " +
                        "one Google Calendar connection. The app runs without the one-connection guarantee until they are resolved by hand.");
                    return;
                }
            }
            await StartupSchemaRepair.EnsureUniqueIndexAsync(db, "GoogleCalendarConnections", IndexName,
                $"ALTER TABLE `GoogleCalendarConnections` ADD UNIQUE INDEX `{IndexName}` (`AgentUserId`)");
        }
        finally
        {
            if (ownsConnection) await db.Database.CloseConnectionAsync();
        }
    }
}
