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
        (Health, "Health, beauty and wellness", "chiropractor, physiotherapist, dentist, massage therapist, hair salon, yoga studio"),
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

    // 814 (staging walk 2, 2026-12-29: "Plumbing and drain cleaning", typed and not picked, had no family and was
    // shown two look-alike designs made for offices). A line of work nobody listed is read by its words. Each entry is
    // the start of a word, or a whole word when it ends in '$'; the first one found decides, so the order matters: a
    // drain cleaner is a home trade before "clean" makes it a cleaning service, and a lawn is not the law.
    private static readonly (string Start, string Family)[] ByWord =
    {
        // Two words that would otherwise be read by one of them.
        ("window clean", Outdoor), ("carpet clean", Outdoor), ("landscape architect", Outdoor), ("plant nursery", Outdoor),
        ("dent repair", HomeTrades), ("dog train", Creative), ("dog groom", Health), ("health insur", Offices),
        ("legal counsel", Offices), ("home stag", Creative), ("home inspect", Building), ("interior design", Creative),
        // Money and the law.
        ("account", Offices), ("bookkeep", Offices), ("tax$", Offices), ("taxes$", Offices), ("payroll", Offices),
        ("financ", Offices), ("insur", Offices), ("mortgage", Offices), ("invest", Offices), ("legal", Offices),
        ("lawyer", Offices), ("law$", Offices), ("attorney", Offices), ("notar", Offices), ("paralegal", Offices),
        // Home trades.
        ("plumb", HomeTrades), ("drain", HomeTrades), ("electric", HomeTrades), ("hvac$", HomeTrades), ("heating", HomeTrades),
        ("cooling", HomeTrades), ("furnace", HomeTrades), ("air condition", HomeTrades), ("locksmith", HomeTrades),
        ("appliance", HomeTrades), ("handym", HomeTrades), ("garage door", HomeTrades), ("mechanic", HomeTrades),
        ("auto repair", HomeTrades), ("auto body", HomeTrades), ("automotive", HomeTrades), ("towing", HomeTrades),
        ("mover", HomeTrades), ("moving", HomeTrades), ("septic", HomeTrades), ("gas fitt", HomeTrades), ("weld", HomeTrades),
        // Building and renovation.
        ("carpent", Building), ("contractor", Building), ("construction", Building), ("renovat", Building), ("remodel", Building),
        ("roof", Building), ("paint", Building), ("floor", Building), ("drywall", Building), ("mason", Building),
        ("concrete", Building), ("tile", Building), ("tiling", Building), ("kitchen", Building), ("bathroom", Building),
        ("deck", Building), ("fenc", Building), ("siding", Building), ("insulat", Building), ("cabinet", Building),
        ("builder", Building), ("framing", Building), ("window", Building),
        // Outdoor and property.
        ("landscap", Outdoor), ("lawn", Outdoor), ("garden", Outdoor), ("snow", Outdoor), ("pest", Outdoor),
        ("exterminat", Outdoor), ("pressure wash", Outdoor), ("power wash", Outdoor), ("tree", Outdoor), ("pool", Outdoor),
        ("property manag", Outdoor), ("junk", Outdoor), ("gutter", Outdoor), ("janitor", Outdoor), ("maid", Outdoor),
        ("clean", Outdoor), ("irrigation", Outdoor), ("paving", Outdoor),
        // Health, beauty and wellness.
        ("chiro", Health), ("physio", Health), ("dent", Health), ("massage", Health), ("yoga", Health), ("pilates", Health),
        ("fitness", Health), ("gym$", Health), ("personal train", Health), ("salon", Health), ("hair", Health),
        ("barber", Health), ("beauty", Health), ("spa$", Health), ("nail", Health), ("esthetic", Health), ("aesthetic", Health),
        ("lash", Health), ("makeup", Health), ("tattoo", Health), ("counsel", Health), ("therap", Health), ("psych", Health),
        ("clinic", Health), ("nutrition", Health), ("diet", Health), ("optom", Health), ("optic", Health), ("veterin", Health),
        ("groom", Health), ("acupunct", Health), ("naturopath", Health), ("midwi", Health), ("doula", Health),
        ("pharmac", Health), ("osteopath", Health), ("podiat", Health), ("medical", Health), ("wellness", Health),
        // Creative and events.
        ("photo", Creative), ("video", Creative), ("wedding", Creative), ("event", Creative), ("florist", Creative),
        ("flower", Creative), ("graphic", Creative), ("design", Creative), ("music", Creative), ("cater", Creative),
        ("baker", Creative), ("cake", Creative), ("artist", Creative), ("dj$", Creative), ("dance", Creative),
        // Other offices.
        ("consult", Offices), ("engineer", Offices), ("architect", Offices), ("real estate", Offices), ("realtor", Offices),
        ("survey", Offices), ("translat", Offices), ("travel", Offices), ("tutor", Offices), ("immigration", Offices),
        ("recruit", Offices), ("computer", Offices), ("software", Offices), ("funeral", Offices), ("driving", Offices),
    };

    private static string ByWords(string name)
    {
        var letters = new string(name.ToLowerInvariant().Select(c => (c is (>= 'a' and <= 'z') or (>= '0' and <= '9')) ? c : ' ').ToArray());
        var text = " " + string.Join(" ", letters.Split(' ', StringSplitOptions.RemoveEmptyEntries)) + " ";
        foreach (var (start, family) in ByWord)
        {
            var needle = start.EndsWith('$') ? " " + start[..^1] + " " : " " + start;
            if (text.Contains(needle, StringComparison.Ordinal)) return family;
        }
        return string.Empty;
    }

    // The family an account belongs to, or "" when nothing says. The profession decides (what the person calls their own
    // work): a listed one by its name, a typed one by its words (814). A profession that neither settles falls back on
    // the edition: the three financial editions are offices, and a Generic account with a trade nobody knows has no
    // family, so nothing is recommended over anything else.
    public static string For(string? profession, string? edition)
    {
        var name = Professions.Clean(profession);
        if (name.Length > 0 && ByProfession.TryGetValue(name, out var family)) return family;
        if (name.Length > 0 && ByWords(name) is { Length: > 0 } read) return read;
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
