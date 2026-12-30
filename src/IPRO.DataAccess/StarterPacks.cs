using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// 816 (decisions 89 and 92, 2026-12-30): a starter website per kind of business. A Generic account whose line of work
// falls in one of five families (DesignFamilies) starts with that family's own pages, request form and articles; the
// rows are kept under the pack's name in the BusinessType column of the three starter tables, so they are edited in
// SuperAdmin beside the sets that were there before. Offices, the three financial editions, and a line of work nobody
// can place keep the set they always had.
//
// A pack is whole: an account that gets one gets ONLY its rows. The shared ("All") pages and articles are not mixed in,
// because they are written for advice firms (Free Newsletter, Request Meeting, the two shared articles).
public static class StarterPacks
{
    public const string HomeTrades = "Generic: Home trades";
    public const string Building = "Generic: Building and renovation";
    public const string Outdoor = "Generic: Outdoor and property";
    public const string Health = "Generic: Health, beauty and wellness";
    public const string Creative = "Generic: Creative and events";

    // One line per pack: the family it serves, the name its rows carry, and its request page (address, title, and the
    // words on the buttons that lead to it).
    public sealed record Pack(string Family, string Name, string RequestSlug, string RequestTitle, string RequestButton);

    public static readonly IReadOnlyList<Pack> All = new[]
    {
        new Pack(DesignFamilies.HomeTrades, HomeTrades, "request-service", "Request Service", "Request service"),
        new Pack(DesignFamilies.Building, Building, "request-quote", "Request a Quote", "Request a quote"),
        new Pack(DesignFamilies.Outdoor, Outdoor, "request-quote", "Request a Quote", "Request a quote"),
        new Pack(DesignFamilies.Health, Health, "book-visit", "Book a Visit", "Book a visit"),
        new Pack(DesignFamilies.Creative, Creative, "start-project", "Start a Project", "Start a project")
    };

    // The addresses of every pack's request page: the page whose contact block is replaced by the pack's own form when
    // a site is made (WebsiteStarterPagesHelper), as "request-meeting" is for the older sets.
    public static readonly IReadOnlyCollection<string> RequestSlugs =
        All.Select(p => p.RequestSlug).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // The pack an account starts with, or null when it keeps the set of its business type. Only the Generic edition has
    // packs, and only a line of work that reads as one of the five families.
    public static Pack? For(string? businessType, string? profession)
    {
        if (!string.Equals((businessType ?? string.Empty).Trim(), StarterBusinessTypes.Generic, StringComparison.OrdinalIgnoreCase)) return null;
        var family = DesignFamilies.For(profession, StarterBusinessTypes.Generic);
        return family.Length == 0 ? null : All.FirstOrDefault(p => p.Family == family);
    }

    public static Pack? For(AgentUser agent) => For(agent.BusinessType, agent.Profession);

    public static bool IsPack(string? businessType) =>
        All.Any(p => string.Equals(p.Name, (businessType ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));

    // The pack a site of this account is made from, or null: its family's pack while that pack still has an active
    // page. With every page of a pack deleted or switched off in SuperAdmin, the account gets the set of its business
    // type again, whole (pages, form and articles), as it did before 816.
    public static async Task<Pack?> ForSiteAsync(IPRODbContext db, AgentUser agent)
    {
        var pack = For(agent);
        if (pack == null) return null;
        return await db.WebsiteStarterPages.AsNoTracking().AnyAsync(p => p.IsActive && p.BusinessType == pack.Name) ? pack : null;
    }

    // The name the starter tables are read by for this account: its pack's, or its business type as before.
    public static async Task<string> StarterTypeAsync(IPRODbContext db, AgentUser agent) =>
        (await ForSiteAsync(db, agent))?.Name ?? agent.BusinessType;
}
