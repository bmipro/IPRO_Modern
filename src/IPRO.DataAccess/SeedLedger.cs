using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// 683 (audit 2026-11-26, A03-02, D02-03, A03-06): what iPro ships and has already put in (SeededItem).
//
// How a start-up step uses it, inside the SeedGuard lock it already holds:
//   1. read the keys already recorded for its library (RecordedAsync);
//   2. leave every shipped item whose key is recorded alone, whether its row is still there or not:
//      SuperAdmin may have deleted or renamed it, and that choice stays;
//   3. for a key that is not recorded: add the row unless it is already there, and record the key
//      (Record) in the same save.
// At the first start after this was built nothing is recorded, so every shipped item is looked at one
// last time the old way: one that is there is recorded untouched, one that is missing is put in and
// recorded. From then on a shipped item is only ever put in once.
//
// Record only adds rows to the context: the caller's own SaveChangesAsync writes them, together with
// the items they stand for, so an item and its record are saved or lost together.
public static class SeedLedger
{
    public const string Articles = "WebsiteStarterArticles";
    public const string Forms = "WebsiteStarterForms";
    public const string Templates = "WebsiteTemplates";
    // One-time corrections a start-up step makes to rows already there ("renamed here, once").
    public const string FixUps = "FixUps";

    // The column's length (StartupSchemaRepair and IPRODbContext use the same number).
    public const int KeyMaxLength = 300;

    // The key of a starter article or form: the business type and the title iPro ships it with.
    public static string Key(string businessType, string title) => businessType + "|" + title;

    public static async Task<HashSet<string>> RecordedAsync(IPRODbContext db, string kind)
    {
        var keys = await db.SeededItems.AsNoTracking()
            .Where(item => item.Kind == kind)
            .Select(item => item.SeedKey)
            .ToListAsync();
        return new HashSet<string>(keys, StringComparer.Ordinal);
    }

    // Marks these keys as put in. Each key once, whatever the caller passes; nothing is written until
    // the caller saves.
    public static void Record(IPRODbContext db, string kind, IEnumerable<string> keys)
    {
        var now = DateTime.UtcNow;
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            db.SeededItems.Add(new SeededItem { Kind = kind, SeedKey = key, SeededAt = now });
        }
    }
}
