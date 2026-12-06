using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Email;

// 683 (audit 2026-11-26, W06-10): the client row a dispatcher is about to mail, as the database holds it now.
// A context that already tracks the client (an earlier card or letter in the same pass) hands back its own copy
// from FirstOrDefaultAsync, as it was when first read: an unsubscribe, a bounce or a new address since then went
// unseen. Reloading the tracked row brings its consent fields and address up to date. False: the row is gone.
public static class SendTimeClient
{
    public static async Task<bool> RefreshAsync(IPRODbContext db, Client client)
    {
        var entry = db.Entry(client);
        await entry.ReloadAsync();
        return entry.State != EntityState.Detached;
    }
}
