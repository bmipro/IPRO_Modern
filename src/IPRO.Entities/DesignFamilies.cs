using System;
using System.Collections.Generic;
using System.Linq;

namespace IPRO.Entities;

// 808 (decision 82, the owner 2026-12-26: "Six families ... I think we could say recommended businesses ... and if a
// lawyer can possibly pick an option from home trade"): a design says which kinds of business it is recommended for.
// A family is only a label and an order in the gallery ("Recommended for your business" first); every design stays
// open to every adviser. A design names its families in its own data (WebsiteTemplateDesign.Families), so a design
// SuperAdmin adds is recommended to the right people with no release.
public static class DesignFamilies
{
    public const string HomeTrades = "home-trades";
    public const string Building = "building";
    public const string Outdoor = "outdoor";
    public const string Health = "health";
    public const string Offices = "offices";
    public const string Creative = "creative";

    // In the order the gallery and SuperAdmin's form show them.
    public static readonly IReadOnlyList<(string Key, string Name, string Examples)> All = new (string, string, string)[]
    {
        (HomeTrades, "Home trades", "plumber, electrician, heating and cooling, locksmith, appliance repair, handyman"),
        (Building, "Building and renovation", "contractor, renovator, carpenter, painter, roofer, flooring"),
        (Outdoor, "Outdoor and property", "landscaper, snow removal, pest control, cleaning, window cleaner"),
        (Health, "Health and wellness", "chiropractor, physiotherapist, dentist, massage therapist, yoga studio"),
        (Offices, "Professional offices", "accountant, adviser, mortgage broker, lawyer, notary, consultant, engineer"),
        (Creative, "Creative and events", "photographer, wedding planner, florist, interior designer"),
    };

    private static readonly Dictionary<string, string> ByProfession = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Appliance repair"] = HomeTrades, ["Auto repair shop"] = HomeTrades, ["Electrician"] = HomeTrades, ["Handyman"] = HomeTrades,
        ["Heating and cooling"] = HomeTrades, ["Locksmith"] = HomeTrades, ["Mover"] = HomeTrades, ["Plumber"] = HomeTrades,

        ["Carpenter"] = Building, ["Contractor"] = Building, ["Flooring installer"] = Building, ["Home inspector"] = Building,
        ["Painter"] = Building, ["Renovator"] = Building, ["Roofer"] = Building,

        ["Carpet cleaner"] = Outdoor, ["Cleaning service"] = Outdoor, ["Landscaper"] = Outdoor, ["Pest control"] = Outdoor,
        ["Property manager"] = Outdoor, ["Snow removal"] = Outdoor, ["Window cleaner"] = Outdoor,

        ["Barber"] = Health, ["Chiropractor"] = Health, ["Counsellor"] = Health, ["Dentist"] = Health, ["Dietitian"] = Health,
        ["Dog groomer"] = Health, ["Fitness trainer"] = Health, ["Hair salon"] = Health, ["Massage therapist"] = Health,
        ["Optometrist"] = Health, ["Physiotherapist"] = Health, ["Psychologist"] = Health, ["Veterinarian"] = Health,
        ["Yoga studio"] = Health,

        ["Accountant"] = Offices, ["Bookkeeper"] = Offices, ["Tax preparer"] = Offices, ["Payroll service"] = Offices,
        ["Financial adviser"] = Offices, ["Financial planner"] = Offices, ["Insurance adviser"] = Offices, ["Insurance broker"] = Offices,
        ["Investment adviser"] = Offices, ["Group benefits adviser"] = Offices, ["Mortgage broker"] = Offices, ["Mortgage agent"] = Offices,
        ["Architect"] = Offices, ["Business consultant"] = Offices, ["Driving instructor"] = Offices, ["Engineer"] = Offices,
        ["Funeral home"] = Offices, ["Immigration consultant"] = Offices, ["IT support"] = Offices, ["Lawyer"] = Offices,
        ["Marketing consultant"] = Offices, ["Notary"] = Offices, ["Paralegal"] = Offices, ["Real estate agent"] = Offices,
        ["Surveyor"] = Offices, ["Translator"] = Offices, ["Travel agent"] = Offices, ["Tutor"] = Offices,

        ["Caterer"] = Creative, ["Dog trainer"] = Creative, ["Event planner"] = Creative, ["Florist"] = Creative,
        ["Graphic designer"] = Creative, ["Home stager"] = Creative, ["Interior designer"] = Creative, ["Music teacher"] = Creative,
        ["Photographer"] = Creative, ["Videographer"] = Creative, ["Web designer"] = Creative, ["Wedding planner"] = Creative,
    };

    public static bool IsKey(string? key) => All.Any(f => string.Equals(f.Key, key, StringComparison.Ordinal));

    public static string NameOf(string? key) => All.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.Ordinal)).Name ?? string.Empty;

    // The family an account belongs to, or "" when nothing says. The profession decides (what the person calls their own
    // work); a profession nobody listed falls back on the edition: the three financial editions are offices, and a
    // Generic account with an unlisted trade has no family, so nothing is recommended over anything else.
    public static string For(string? profession, string? edition)
    {
        var name = Professions.Clean(profession);
        if (name.Length > 0 && ByProfession.TryGetValue(name, out var family)) return family;
        return (edition ?? string.Empty).Trim() switch
        {
            Professions.Accountants or Professions.InsuranceFinancial or Professions.Mortgage => Offices,
            _ => string.Empty
        };
    }

    // What a design's data may hold: known keys only, each once, in the gallery's order.
    public static List<string> Clean(IEnumerable<string?>? keys)
    {
        var given = new HashSet<string>((keys ?? Array.Empty<string?>()).Where(k => k != null).Select(k => k!.Trim()), StringComparer.Ordinal);
        return All.Where(f => given.Contains(f.Key)).Select(f => f.Key).ToList();
    }
}
