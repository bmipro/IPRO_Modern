using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 776: what a Book a Meeting block shows. Null leaves the block off the page, so a visitor never meets a button to
// a booking page that would answer "not available": the rules are BookingDesk.OpenAsync's (switched on, an open
// account, a plan with the client portal, at least one kind of meeting), read here without the desk's Google and
// email services. The address has no host: the booking page answers on the adviser's own site.
public static class BookingBlockBuilder
{
    public static async Task<BookingBlockData?> BuildAsync(IPRODbContext db, IPackageEntitlementService? entitlements, int agentUserId, WebsitePage? currentPage)
    {
        if (currentPage?.Blocks.Any(b => b.BlockType == WebsiteBlockTypes.Booking && b.IsVisible) != true) return null;
        return await ReadAsync(db, entitlements, agentUserId);
    }

    public static async Task<BookingBlockData?> ReadAsync(IPRODbContext db, IPackageEntitlementService? entitlements, int agentUserId)
    {
        if (entitlements == null) return null;
        var key = await db.BookingSettings.AsNoTracking()
            .Where(s => s.AgentUserId == agentUserId && s.IsOn)
            .Select(s => s.PublicKey)
            .FirstOrDefaultAsync();
        if (string.IsNullOrEmpty(key)) return null;
        if (!await db.AgentUsers.AsNoTracking().AnyAsync(a => a.Id == agentUserId && a.IsActive)) return null;
        if (!await entitlements.HasAccessAsync(agentUserId, PackageFeatureCodes.ClientPortal)) return null;
        var kinds = await db.MeetingTypes.AsNoTracking()
            .Where(t => t.AgentUserId == agentUserId)
            .OrderBy(t => t.SortOrder).ThenBy(t => t.Id)
            .Select(t => new BookingBlockKind { Name = t.Name, Minutes = t.Minutes })
            .ToListAsync();
        return kinds.Count == 0 ? null : new BookingBlockData { Address = $"/PublicWebsite/Book/{key}", Kinds = kinds };
    }
}
