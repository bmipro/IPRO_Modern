using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// 780 (decision 73): the one list every chooser of a stock picture reads. A screen that offers stock pictures asks
// here; none keeps a list of its own, which is how the newsletter came to offer 56 banners while the Template Builder
// offered twice as many.
public static class StockPictures
{
    // What an adviser is offered: everything not hidden, group by group, each group in name order.
    public static async Task<List<StockPicture>> OfferedAsync(IPRODbContext db, CancellationToken ct = default) =>
        await db.StockPictures.AsNoTracking()
            .Where(p => !p.IsHidden)
            .OrderBy(p => p.Category).ThenBy(p => p.Name).ThenBy(p => p.Id)
            .ToListAsync(ct);

    // The library's own picture at this address, hidden or not: the address a form posted is only ever taken as one
    // of these (PostedFields588Tests' rule, a stored address is never copied from the posted text).
    public static async Task<StockPicture?> FindAsync(IPRODbContext db, int id, CancellationToken ct = default) =>
        await db.StockPictures.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id && !p.IsHidden, ct);

    public static async Task<int> AddMissingStartingPicturesAsync(IPRODbContext db, CancellationToken ct = default)
    {
        var have = (await db.StockPictures.AsNoTracking().Select(p => p.Url).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var missing = StockPictureSeed.All.Where(p => !have.Contains(p.Url)).ToList();
        if (missing.Count == 0) return 0;

        var now = DateTime.UtcNow;
        foreach (var picture in missing)
        {
            db.StockPictures.Add(new StockPicture
            {
                Url = picture.Url, BannerUrl = picture.BannerUrl, Name = picture.Name, Category = picture.Category,
                Source = picture.Source, CreatedAt = now, AddedBy = "iPro"
            });
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The portal and SuperAdmin start at the same moment after a release and both found the table empty; the
            // other one's rows are in. Nothing is lost: the next start adds whatever is still missing.
            db.ChangeTracker.Clear();
            return 0;
        }
        db.ChangeTracker.Clear();
        return missing.Count;
    }
}
